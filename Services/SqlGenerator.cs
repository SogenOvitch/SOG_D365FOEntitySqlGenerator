using System.Text;
using D365KnowledgeBase.Metadata;

namespace D365EntitySqlGenerator.Services;

/// <summary>Generates the migration SELECT of a data entity. Implements <see cref="IRangeScope"/> for its range translation.</summary>
public sealed class SqlGenerator : IRangeScope
{
    private const string CompanyParam = "@DataAreaId";
    internal const string DateParam = "@DateExecution";
    private const string Ind = "    ";      // one indent level

    private readonly EntityLoader _meta;
    private readonly TableInheritanceMap _inheritance;
    private readonly RelationResolver _relations;
    private readonly EnumSqlWriter _enums = new();
    private readonly RangeTranslator _ranges;
    private readonly EditabilityResolver _editability;
    private readonly HashSet<string> _hierarchyTables;

    // Datasource names the user has switched off in the tree (their fields & joins are omitted).
    private IReadOnlySet<string> _disabled = new HashSet<string>();

    // State of the script being generated.
    private EntityInfo _entity = new();
    private readonly SortedSet<string> _usedTableIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _usedFieldIds = new(StringComparer.OrdinalIgnoreCase);

    // Data sources already in the FROM / JOINs: a range can only refer to those.
    private readonly HashSet<string> _available = new(StringComparer.OrdinalIgnoreCase);

    public SqlGenerator(EntityLoader meta, TableInheritanceMap inheritance)
    {
        _meta = meta;
        _inheritance = inheritance;
        _relations = new RelationResolver(meta);
        _ranges = new RangeTranslator(_enums, new XppRangeMethods(meta, _enums));
        _editability = new EditabilityResolver(meta);
        _hierarchyTables = new HashSet<string>(inheritance.Entries.Select(e => e.Table), StringComparer.OrdinalIgnoreCase);
    }

    /// <param name="label">The entity's label as shown (see <see cref="EntityLabels.Describe"/>); null = none.</param>
    /// <param name="nestedLevels">Levels of nested entities read to check fields of read-only nested datasources.</param>
    /// <param name="labelText">Resolves a label reference, so a range can name an enum value by its label; null = names only.</param>
    public string Generate(EntityInfo entity, IReadOnlySet<string>? disabledDataSources = null, string? label = null,
        int nestedLevels = 1, Func<string, string?>? labelText = null)
    {
        _disabled = disabledDataSources ?? new HashSet<string>();
        _entity = entity;
        _usedTableIds.Clear();
        _enums.Clear();
        _enums.LabelText = labelText;
        _usedFieldIds.Clear();
        _available.Clear();

        var root = entity.RootDataSource;
        var rootAlias = root?.Name ?? "";

        var sb = new StringBuilder();
        var staging = entity.DataManagementEnabled && entity.StagingTable.Length > 0
            ? _meta.GetTable(entity.StagingTable)
            : null;

        // ---- SELECT ----------------------------------------------------------------------------
        // Fields are grouped by their datasource and emitted in datasource tree order (root first,
        // then children pre-order) with depth-based indentation mirroring the joins. Entity field
        // order is preserved within each group; groups are separated by a blank line. Computed
        // fields have no datasource and come last.
        var byDataSource = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var computed = new List<string>();
        // Entity field name → its output column alias (with RDD_ where applicable). Used by the
        // ROW_NUMBER wrapper to reference primary-key columns; fields on disabled datasources are
        // absent, which the wrapper flags as a missing key field.
        var outputAlias = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var field in entity.Fields)
        {
            if (field.IsComputed)
            {
                computed.Add($"NULL AS RDD_{field.Name}"
                             + Comment($"computed / unmapped ({field.UnmappedType})"));
                outputAlias[field.Name] = $"RDD_{field.Name}";
                continue;
            }

            if (_disabled.Contains(field.DataSource)) continue;   // datasource switched off in the tree

            var ds = entity.FindDataSource(field.DataSource);
            var edit = _editability.Evaluate(entity, field, ds, staging, nestedLevels);
            var dest = SqlNames.OutputAlias((edit.Rdd ? "RDD_" : "") + field.Name);
            var src = field.DataSource.Length > 0
                ? Column(field.DataSource, field.DataField)
                : field.DataField;

            if (!byDataSource.TryGetValue(field.DataSource, out var bucket))
                byDataSource[field.DataSource] = bucket = new List<string>();
            bucket.Add($"{src} AS {dest}{BuildFieldComment(edit)}");
            outputAlias[field.Name] = dest;
        }

        // Assemble groups in datasource tree order, each with its indentation.
        var groups = new List<(int indentLevels, string? banner, List<string> lines)>();
        if (root != null)
            foreach (var ds in root.SelfAndDescendants())
            {
                if (_disabled.Contains(ds.Name)) continue;
                if (byDataSource.TryGetValue(ds.Name, out var lines) && lines.Count > 0)
                    groups.Add((ds.Depth + 1, null, lines));
            }
        if (computed.Count > 0)
            groups.Add((1, "-- ---- computed / view-method fields (no physical source) ----", computed));

        var systemFields = RootSystemFields(root, outputAlias.Values);
        if (systemFields.Count > 0)
            groups.Add((1, "-- ---- root datasource system fields ----", systemFields));

        var totalFields = groups.Sum(g => g.lines.Count);

        sb.AppendLine("SELECT");
        var emitted = 0;
        for (int gi = 0; gi < groups.Count; gi++)
        {
            var (indentLevels, banner, lines) = groups[gi];
            if (gi > 0) sb.AppendLine();                       // blank line between groups
            if (banner != null) sb.AppendLine($"{Ind}{banner}");
            foreach (var line in lines)
            {
                emitted++;
                AppendField(sb, indentLevels, line, emitted < totalFields ? "," : "");
            }
        }

        // ---- FROM / JOINs ----------------------------------------------------------------------
        sb.AppendLine();
        if (root != null)
        {
            _available.Add(root.Name);
            sb.AppendLine($"FROM {StoredIn(root)} AS {root.Name}{FlagComment(root)}");
            foreach (var child in root.Children)
                WriteJoin(sb, child, root, level: 1);
        }

        // ---- WHERE -----------------------------------------------------------------------------
        WriteWhere(sb, entity, root, rootAlias);

        // The header comes last: it lists the table ids the script ended up using.
        var header = new StringBuilder();
        WriteHeader(header, entity, label, _usedTableIds, _usedFieldIds, _enums.Variables);

        var inner = sb.ToString().TrimEnd();
        return WrapWithRowNumber(header, inner, entity, outputAlias);
    }

    /// <summary>
    /// A datasource field as SQL: alias and physical column. TableId is not a SQL column: on a table of an inheritance
    /// hierarchy it is InstanceRelationType, on any other table a constant, the table's id.
    /// </summary>
    private string Column(string alias, string field)
    {
        var ds = _entity.FindDataSource(alias);
        if (ds?.ResolvedTable != null && string.Equals(field, "TableId", StringComparison.OrdinalIgnoreCase))
            return _hierarchyTables.Contains(ds.Table) ? $"{alias}.InstanceRelationType" : UseTableId(ds.Table);
        return $"{alias}.{SqlNames.Column(field)}";
    }

    /// <summary>A fixed relation constraint; an enum value is written as its integer or variable, with a comment.</summary>
    private string FixedCondition(string alias, string field, string value)
    {
        var column = Column(alias, field);
        var enumType = EnumOf(_entity.FindDataSource(alias), field, value);
        return (enumType == null ? null : _enums.Condition(column, enumType, value)) ?? $"{column} = {value}";
    }

    /// <summary>The enum a value belongs to: the one it names (<c>NoYes::Yes</c>), else the field's.</summary>
    private EnumInfo? EnumOf(EntityDataSourceInfo? ds, string field, string value)
    {
        var separator = value.IndexOf("::", StringComparison.Ordinal);
        var named = separator > 0 ? _meta.GetEnum(value[..separator].Trim().TrimStart('!', '=', ' ')) : null;
        return named ?? (ds == null ? null : _meta.FindFieldEnum(ds, field));
    }

    /// <summary>The variable holding a table's id, recorded so the header lists it.</summary>
    private string UseTableId(string table)
    {
        _usedTableIds.Add(table);
        return TableIdVariable(table);
    }

    // ---- IRangeScope: what range translation reads from the script being generated ----------------------------------

    string? IRangeScope.Column(string dataSource, string field)
    {
        var ds = _entity.FindDataSource(dataSource);
        return ds == null || !_available.Contains(ds.Name) ? null : Column(ds.Name, field);
    }

    EnumInfo? IRangeScope.EnumOf(string dataSource, string field, string value) =>
        EnumOf(_entity.FindDataSource(dataSource), field, value);

    string IRangeScope.FieldType(string dataSource, string field)
    {
        var ds = _entity.FindDataSource(dataSource);
        return ds == null ? "" : _meta.FindFieldType(ds, field);
    }

    string IRangeScope.TableId(string table) => UseTableId(table);

    string IRangeScope.FieldId(string table, string field)
    {
        _usedFieldIds.Add($"{table}.{field}");
        return FieldIdVariable(table, field);
    }

    /// <summary>
    /// What a joined datasource's DataAreaId equals: the root's, unless the root is a global table. Then the nearest
    /// company-specific parent's, or the company variable when there is none.
    /// </summary>
    private string CompanyAnchor(EntityDataSourceInfo ds, EntityDataSourceInfo root)
    {
        if (HasDataAreaId(root))
            return $"{root.Name}.DataAreaId";

        for (var parent = ds.Parent; parent != null; parent = parent.Parent)
            if (HasDataAreaId(parent))
                return $"{parent.Name}.DataAreaId";

        return CompanyParam;
    }

    // ---- Table inheritance: a derived table has no SQL table, its rows are in the root of the hierarchy ------------

    private bool IsDerived(EntityDataSourceInfo ds) => ds.ResolvedTable != null && _inheritance.IsDerived(ds.Table);

    private string StoredIn(EntityDataSourceInfo ds) => IsDerived(ds) ? _inheritance.PhysicalTable(ds.Table) : ds.Table;

    /// <summary>
    /// DataAreaId is a column of the physical table, so the hierarchy root decides for a derived table. A nested entity
    /// or an AxView has it when its SQL view is company-specific; a view that can't be told counts as global.
    /// </summary>
    private bool HasDataAreaId(EntityDataSourceInfo ds)
    {
        if (ds.IsNestedEntity)
            return _meta.IsCompanySpecificEntity(ds.Table);
        return ds.ResolvedTable != null
            ? (_meta.GetTable(StoredIn(ds)) ?? ds.ResolvedTable).HasDataAreaId
            : _meta.IsCompanySpecificView(ds.Table) == true;
    }

    private static string TableIdVariable(string table) => $"@TableId_{table}";

    private static string FieldIdVariable(string table, string field) => $"@FieldId_{table}_{field}";

    /// <summary>The InstanceRelationType filter of a derived table; an intermediate table covers its concrete types.</summary>
    private string? InstanceTypeFilter(EntityDataSourceInfo ds)
    {
        if (!IsDerived(ds)) return null;
        var ids = _inheritance.ConcreteTypes(ds.Table).Select(UseTableId).ToList();
        return ids.Count switch
        {
            0 => null,
            1 => $"{ds.Name}.InstanceRelationType = {ids[0]}",
            _ => $"{ds.Name}.InstanceRelationType IN ({string.Join(", ", ids)})",
        };
    }

    private string FlagComment(EntityDataSourceInfo ds)
    {
        var flags = new List<string>();
        if (ds.IsNestedEntity && ds.Parent != null) flags.Add("nested entity");
        if (ds.IsReadOnly) flags.Add("read-only");
        if (IsDerived(ds)) flags.Add($"derived table {ds.Table}");
        return flags.Count > 0 ? $"  -- {string.Join("; ", flags)}" : "";
    }

    /// <summary>
    /// The root table's system columns, all RDD_: CreatedDateTime and ModifiedDateTime when the table or a base table
    /// keeps them, then RecId last. Nothing for a view or nested entity root, whose columns are not known. An alias the
    /// entity already outputs is skipped, because the outer SELECT * rejects duplicate column names.
    /// </summary>
    private List<string> RootSystemFields(EntityDataSourceInfo? root, IEnumerable<string> usedAliases)
    {
        var lines = new List<string>();
        if (root?.ResolvedTable == null) return lines;

        var used = new HashSet<string>(usedAliases, StringComparer.OrdinalIgnoreCase);
        var hierarchy = _meta.SelfAndBaseTables(root.ResolvedTable).ToList();

        void Add(string column, TableInfo? owner = null)
        {
            var alias = $"RDD_{column}";
            if (!used.Add(alias)) return;
            var inherited = owner != null && !ReferenceEquals(owner, root.ResolvedTable);
            lines.Add($"{root.Name}.{column} AS {alias}" + (inherited ? Comment($"from base table {owner!.Name}") : ""));
        }

        var created = hierarchy.FirstOrDefault(t => t.CreatedDateTime);
        if (created != null) Add("CreatedDateTime", created);

        var modified = hierarchy.FirstOrDefault(t => t.ModifiedDateTime);
        if (modified != null) Add("ModifiedDateTime", modified);

        Add("RecId");
        return lines;
    }

    /// <summary>
    /// Wrap the generated query in an outer SELECT that adds a RDD_INDEX_DISTINCT ROW_NUMBER over
    /// the entity's primary-key fields. With no usable key it falls back to PARTITION BY 1 /
    /// ORDER BY (SELECT NULL) and flags "Missing primary key index".
    /// </summary>
    private static string WrapWithRowNumber(
        StringBuilder header, string inner, EntityInfo entity, Dictionary<string, string> outputAlias)
    {
        string partition, order, endComment = "";

        if (entity.PrimaryKeyFields.Count == 0)
        {
            partition = "1";
            order = "(SELECT NULL)";   // SQL Server rejects a constant (ORDER BY 1) inside OVER()
            endComment = " -- Missing primary key index";
        }
        else
        {
            var cols = new List<string>();
            var missing = false;
            foreach (var kf in entity.PrimaryKeyFields)
            {
                if (outputAlias.TryGetValue(kf, out var alias)) cols.Add(alias);
                else { cols.Add(SqlNames.OutputAlias(kf)); missing = true; }   // key field not emitted (datasource off / not found)
            }
            partition = string.Join(", ", cols);
            order = partition;
            if (missing) endComment = " -- Missing field in primary key index";
        }

        var sb = new StringBuilder();
        sb.Append(header);
        sb.AppendLine("SELECT");
        sb.AppendLine($"{Ind}ROW_NUMBER() OVER(");
        sb.AppendLine($"{Ind}{Ind}PARTITION BY {partition} -- Insert key fields here --");
        sb.AppendLine($"{Ind}{Ind}ORDER BY {order} -- Insert order fields here --");
        sb.AppendLine($"{Ind}) AS RDD_INDEX_DISTINCT,{endComment}");
        sb.AppendLine($"{Ind}*");
        sb.AppendLine("FROM (");
        foreach (var raw in inner.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            sb.AppendLine(line.Length == 0 ? "" : Ind + line);
        }
        sb.AppendLine(") AS RDD_SOURCE");

        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    // -------------------------------------------------------------------------------------------

    private static void WriteHeader(StringBuilder sb, EntityInfo entity, string? label, IReadOnlyCollection<string> tableIds,
        IReadOnlyCollection<string> fieldIds, IReadOnlyDictionary<string, string> enumVariables)
    {
        sb.AppendLine("-- ============================================================================");
        sb.AppendLine($"-- Entity  : {entity.Name}");
        sb.AppendLine($"-- Label   : {label ?? "<none>"}");
        sb.AppendLine($"-- Root DS : {entity.RootDataSource?.Table} (alias {entity.RootDataSource?.Name})");
        sb.AppendLine(entity.DataManagementEnabled
            ? $"-- Staging : {entity.StagingTable}"
            : "-- Staging : <none>  ***  ENTITY IS NOT DATA-MANAGEMENT ENABLED  ***");
        if (tableIds.Count > 0)
        {
            // Left commented on purpose: an unset id fails loudly instead of silently returning no rows.
            sb.AppendLine("-- TableId : table ids to set for your environment (InstanceRelationType / TableId):");
            foreach (var table in tableIds)
                sb.AppendLine($"--     DECLARE {TableIdVariable(table)} INT = ?;");
        }
        if (fieldIds.Count > 0)
        {
            sb.AppendLine("-- FieldId : field ids to set for your environment (SQLDICTIONARY):");
            foreach (var field in fieldIds)
            {
                var dot = field.IndexOf('.');
                sb.AppendLine($"--     DECLARE {FieldIdVariable(field[..dot], field[(dot + 1)..])} INT = ?;  -- {field}");
            }
        }
        if (enumVariables.Count > 0)
        {
            // Commented like the table ids: an unset value fails loudly instead of filtering on the wrong integer.
            sb.AppendLine("-- Enums   : extensible enum values, they differ per environment (ENUMVALUETABLE):");
            foreach (var (variable, enumValue) in enumVariables)
                sb.AppendLine($"--     DECLARE {variable} INT = ?;  -- {enumValue}");
        }
        if (entity.IsReadOnly)
            sb.AppendLine("-- WARNING : entity is READ-ONLY — no field is importable (all prefixed RDD_).");
        sb.AppendLine("-- RDD_ prefix = not importable on create.");
        sb.AppendLine("-- ============================================================================");
    }

    private static void AppendField(StringBuilder sb, int indentLevels, string line, string comma)
    {
        var indent = string.Concat(Enumerable.Repeat(Ind, indentLevels));
        // Keep the trailing comment after the comma: "expr AS alias,   -- note"
        var commentIdx = line.IndexOf("  --", StringComparison.Ordinal);
        if (commentIdx >= 0)
        {
            var code = line[..commentIdx];
            var comment = line[commentIdx..];
            sb.AppendLine($"{indent}{code}{comma}{comment}");
        }
        else
        {
            sb.AppendLine($"{indent}{line}{comma}");
        }
    }

    private void WriteJoin(StringBuilder sb, EntityDataSourceInfo ds, EntityDataSourceInfo root, int level)
    {
        if (_disabled.Contains(ds.Name)) return;   // skip this datasource and its whole subtree
        _available.Add(ds.Name);

        var indent = string.Concat(Enumerable.Repeat(Ind, level));
        var onIndent = indent + Ind;

        sb.AppendLine(); // blank line between joins for readability
        sb.AppendLine($"{indent}{JoinKeyword(ds.JoinMode)} {StoredIn(ds)} AS {ds.Name}{FlagComment(ds)}");

        var res = _relations.Resolve(ds, Column, FixedCondition);
        var conditions = new List<string>(res.Conditions);

        // DataAreaId linkage for company-specific backing tables.
        if (HasDataAreaId(ds))
        {
            // A nested entity or view under global datasources only is read across companies, as the entity view does.
            var anchor = CompanyAnchor(ds, root);
            if (ds.ResolvedTable != null || anchor != CompanyParam)
                conditions.Add($"{ds.Name}.DataAreaId = {anchor}");
        }

        // Datasource ranges (EmploymentType = 'Employee', …) and date-effectivity filter.
        var (extra, extraNotes) = ExtraFilters(ds);
        conditions.AddRange(extra);
        var notes = res.Notes.Concat(extraNotes).ToList();

        // No key link: filters alone would still multiply rows, so the TODO stays visible whatever else is in the ON.
        if (res.Conditions.Count == 0)
        {
            var why = notes.Count > 0
                ? $"  -- TODO: unresolved join ({string.Join("; ", notes)})"
                : "  -- TODO: no relation found";
            sb.AppendLine($"{onIndent}ON 1 = 1{why}");
            foreach (var condition in conditions)
                sb.AppendLine($"{onIndent}AND {condition}");
        }
        else
        {
            for (int i = 0; i < conditions.Count; i++)
                sb.AppendLine($"{onIndent}{(i == 0 ? "ON " : "AND ")}{conditions[i]}");
            if (notes.Count > 0)
                sb.AppendLine($"{onIndent}-- note: {string.Join("; ", notes)}");
        }

        foreach (var child in ds.Children)
            WriteJoin(sb, child, root, level + 1);
    }

    private void WriteWhere(StringBuilder sb, EntityInfo entity, EntityDataSourceInfo? root, string rootAlias)
    {
        var conditions = new List<string>();
        if (root != null && HasDataAreaId(root) && (root.ResolvedTable != null || entity.HasDataAreaId) && rootAlias.Length > 0)
            conditions.Add($"{rootAlias}.DataAreaId = {CompanyParam}");

        var notes = new List<string>();
        if (root != null)
        {
            var (extra, extraNotes) = ExtraFilters(root);   // root ranges + date-effectivity
            conditions.AddRange(extra);
            notes = extraNotes;
        }

        if (conditions.Count == 0 && notes.Count == 0)
            return;

        sb.AppendLine();
        if (conditions.Count > 0)
        {
            sb.AppendLine("WHERE");
            for (int i = 0; i < conditions.Count; i++)
                sb.AppendLine($"{Ind}{(i == 0 ? "" : "AND ")}{conditions[i]}");
        }
        foreach (var n in notes)
            sb.AppendLine($"{Ind}-- range (expression): {n}");
    }

    /// <summary>
    /// Extra ON/WHERE conditions for a datasource: the concrete types of a derived table, its query
    /// Ranges (see <see cref="RangeTranslator"/>) and, when ApplyDateFilter is set, a date-effectivity filter
    /// (@DateExecution BETWEEN ValidFrom/ValidTo). DataAreaId ranges are skipped (handled by the
    /// company logic); a range that can't be translated is returned as a note.
    /// </summary>
    private (List<string> conditions, List<string> notes) ExtraFilters(EntityDataSourceInfo ds)
    {
        var conditions = new List<string>();
        var notes = new List<string>();

        if (InstanceTypeFilter(ds) is { } instanceType)
            conditions.Add(instanceType);

        foreach (var rg in ds.Ranges)
        {
            if (string.Equals(rg.Field, "DataAreaId", StringComparison.OrdinalIgnoreCase))
                continue;

            // Plain ranges on one field are alternatives in a query, so their values merge into the first one.
            var value = rg.Value;
            if (IsPlainRange(rg))
            {
                var alternatives = ds.Ranges.Where(r => IsPlainRange(r) && string.Equals(r.Field, rg.Field, StringComparison.OrdinalIgnoreCase)).ToList();
                if (!ReferenceEquals(alternatives[0], rg))
                    continue;
                value = string.Join(", ", alternatives.Select(r => r.Value));
            }

            var condition = _ranges.Translate(this, ds.Name, rg.Field, value);
            if (condition == null)
                notes.Add($"{rg.Field} {value}");
            else if (condition.Length > 0)
                conditions.Add(condition);
        }

        if (ds.ApplyDateFilter)
            conditions.Add($"{DateParam} BETWEEN {ds.Name}.ValidFrom AND {ds.Name}.ValidTo");

        return (conditions, notes);
    }

    /// <summary>A range of plain values: not negated and not an expression in parentheses.</summary>
    private static bool IsPlainRange(DataSourceRangeInfo range)
    {
        var value = range.Value.Trim();
        return value.Length > 0 && value[0] != '!' && value[0] != '(';
    }

    private static string JoinKeyword(string joinMode) => joinMode switch
    {
        "InnerJoin" => "INNER JOIN",
        "OuterJoin" => "LEFT JOIN",
        "ExistsJoin" => "INNER JOIN /* ExistsJoin */",
        "NoExistsJoin" => "LEFT OUTER JOIN /* NotExistsJoin → filter IS NULL */",
        "" => "INNER JOIN",
        _ => $"INNER JOIN /* {joinMode} */",
    };

    private static string BuildFieldComment(EditabilityResult edit)
    {
        var parts = new List<string>();
        if (edit.Rdd)
            parts.Add($"({string.Join(", ", edit.Reasons)})");
        else if (edit.AuthorizedBy != null)
            parts.Add($"({string.Join(", ", edit.Reasons)}; import authorized by {edit.AuthorizedBy})");
        parts.AddRange(edit.Notes);
        return parts.Count > 0 ? Comment(string.Join("; ", parts)) : "";
    }

    private static string Comment(string text) => $"  -- {text}";
}
