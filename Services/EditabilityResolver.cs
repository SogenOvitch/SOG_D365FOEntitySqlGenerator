using System.IO;
using System.Text.RegularExpressions;
using D365KnowledgeBase.Metadata;

namespace D365EntitySqlGenerator.Services;

public sealed class EditabilityResult
{
    /// <summary>True → the destination alias must be prefixed with RDD_ (not importable on create).</summary>
    public bool Rdd { get; set; }

    /// <summary>Every restriction found on the field, e.g. "staging field not editable on create".</summary>
    public List<string> Reasons { get; } = new();

    /// <summary>What makes the field importable despite <see cref="Reasons"/>; null when nothing does.</summary>
    public string? AuthorizedBy { get; set; }

    /// <summary>Diagnostic notes that don't block import (e.g. "staging field not found").</summary>
    public List<string> Notes { get; } = new();
}

/// <summary>
/// Decides whether an entity field is importable on create. Only AllowEditOnCreate=No blocks (AllowEdit=No alone is
/// fine), checked on the entity field, the staging field and the target table field or its base tables. A read-only
/// entity always blocks. An explicit AllowEditOnCreate=Yes on the entity or staging field waives the levels below it.
/// A read-only datasource blocks unless its table, or its nested entity within the configured levels, authorizes the
/// field.
/// </summary>
public sealed class EditabilityResolver
{
    private readonly EntityLoader _meta;
    private readonly Dictionary<string, EntityInfo?> _nestedEntities = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _skippedFields = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex SkipValidationCall = new(
        @"skipDataSourceValidateField\s*\(\s*fieldNum\s*\(\s*(?<entity>\w+)\s*,\s*(?<field>\w+)\s*\)\s*,\s*true\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public EditabilityResolver(EntityLoader meta) => _meta = meta;

    /// <param name="nestedLevels">How many levels of nested entities to read for a read-only nested datasource.</param>
    public EditabilityResult Evaluate(
        EntityInfo entity, EntityFieldInfo field, EntityDataSourceInfo? ds, TableInfo? stagingTable, int nestedLevels)
    {
        var r = new EditabilityResult();
        var blocked = false;

        void Restrict(string reason, bool waived)
        {
            r.Reasons.Add(reason);
            blocked |= !waived;
        }

        var hasStaging = entity.DataManagementEnabled && entity.StagingTable.Length > 0;
        var stagingField = hasStaging ? stagingTable?.FindField(field.Name) : null;
        var target = FindInHierarchy(ds?.ResolvedTable, field.DataField);

        var explicitYes = field.AllowEditOnCreateSetting == true ? "entity AllowEditOnCreate=Yes"
            : stagingField?.AllowEditOnCreateSetting == true ? "staging AllowEditOnCreate=Yes"
            : null;
        var hasExplicitYes = explicitYes != null;

        // What authorizes a field of a read-only datasource, when no explicit Yes already does.
        string? dataSourceAuthorizer = null;
        NestedFieldCheck? nested = null;
        if (ds is { IsReadOnly: true } && !hasExplicitYes)
        {
            if (target is { Field.AllowEditOnCreate: true })
                dataSourceAuthorizer = $"{target.Value.Owner.Name} field";
            else if (ds.IsNestedEntity)
            {
                nested = CheckNestedField(ds.Table, field.DataField, nestedLevels);
                if (nested.Value.Allowed == true)
                    dataSourceAuthorizer = nested.Value.Source;
            }
        }

        if (entity.IsReadOnly)
            Restrict("entity read-only", waived: false);
        if (ds is { IsReadOnly: true })
            Restrict($"datasource {ds.Name} read-only", waived: hasExplicitYes || dataSourceAuthorizer != null);

        // 1) Entity field level.
        if (!field.AllowEditOnCreate)
            Restrict("entity field not editable on create", waived: false);

        // 2) Staging table level (only meaningful when the entity has a staging table).
        if (hasStaging)
        {
            if (stagingField == null)
                r.Notes.Add("staging field not found");
            else if (!stagingField.AllowEditOnCreate)
                Restrict("staging field not editable on create", waived: hasExplicitYes);
        }

        // 3) Target (backing) table level.
        if (ds is { IsNestedEntity: true })
        {
            r.Notes.Add("nested entity");
            if (nested is { Allowed: false })
                Restrict($"{nested.Value.Source} not editable on create", waived: false);
            else if (nested is { Allowed: null })
                r.Notes.Add($"not verifiable within {nestedLevels} nested level(s)");
        }
        else if (ds?.ResolvedTable != null && field.DataField.Length > 0)
        {
            if (target == null)
                r.Notes.Add("target field not found");
            else if (!target.Value.Field.AllowEditOnCreate)
                Restrict($"{target.Value.Owner.Name} field not editable on create", waived: hasExplicitYes);
        }

        // An explicit Yes passes the entity-level check, but on a writable datasource SysDataEntityPersister still
        // validates the table's own flag on insert, unless the entity's code skips that validation.
        if (!blocked && hasExplicitYes && ds is { IsReadOnly: false } && target is { Field.AllowEditOnCreate: false }
            && !EntitySkipsValidation(entity, field.Name))
            r.Notes.Add("verify: no skipDataSourceValidateField");

        r.Rdd = blocked;
        if (!blocked && r.Reasons.Count > 0)
            r.AuthorizedBy = explicitYes ?? dataSourceAuthorizer;
        return r;
    }

    /// <summary>True when the entity's own X++ calls skipDataSourceValidateField(fieldNum(Entity, Field), true).</summary>
    private bool EntitySkipsValidation(EntityInfo entity, string fieldName)
    {
        if (!_skippedFields.TryGetValue(entity.Name, out var skipped))
        {
            skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (Match call in SkipValidationCall.Matches(File.ReadAllText(entity.FilePath)))
                    if (string.Equals(call.Groups["entity"].Value, entity.Name, StringComparison.OrdinalIgnoreCase))
                        skipped.Add(call.Groups["field"].Value);
            }
            catch { /* unreadable: treated as no call, so the field is flagged for verification */ }
            _skippedFields[entity.Name] = skipped;
        }
        return skipped.Contains(fieldName);
    }

    /// <summary>The verdict on a nested entity's field: Allowed is null when it cannot be established.</summary>
    private readonly record struct NestedFieldCheck(bool? Allowed, string Source);

    /// <summary>
    /// Follows a field into its nested entity: an explicit Yes/No decides; Auto takes the backing table field, or the
    /// next nested entity while levels remain. A computed field on Auto, a view, or the level limit gives no verdict.
    /// </summary>
    private NestedFieldCheck CheckNestedField(string entityName, string fieldName, int levels)
    {
        if (levels <= 0) return new(null, entityName);

        var nested = GetNestedEntity(entityName);
        var field = nested?.Fields.FirstOrDefault(f =>
            string.Equals(f.Name, fieldName, StringComparison.OrdinalIgnoreCase));
        if (nested == null || field == null) return new(null, entityName);

        var source = $"{nested.Name}.{field.Name}";
        if (field.AllowEditOnCreateSetting is { } setting) return new(setting, source);
        if (!field.IsMapped) return new(null, source);

        var dataSource = nested.FindDataSource(field.DataSource);
        if (dataSource is { IsNestedEntity: true })
            return CheckNestedField(dataSource.Table, field.DataField, levels - 1);

        var target = FindInHierarchy(dataSource?.ResolvedTable, field.DataField);
        return target == null
            ? new(null, source)
            : new(target.Value.Field.AllowEditOnCreate, $"{target.Value.Owner.Name}.{target.Value.Field.Name}");
    }

    private EntityInfo? GetNestedEntity(string name)
    {
        if (_nestedEntities.TryGetValue(name, out var entity)) return entity;
        try { entity = _meta.Load(name); }
        catch { entity = null; }   // unreadable: no verdict rather than a failed script
        return _nestedEntities[name] = entity;
    }

    /// <summary>The field on the table or the nearest base table that defines it, with that table.</summary>
    private (TableInfo Owner, TableFieldInfo Field)? FindInHierarchy(TableInfo? table, string fieldName)
    {
        if (table == null) return null;
        foreach (var t in _meta.SelfAndBaseTables(table))
            if (t.FindField(fieldName) is { } field)
                return (t, field);
        return null;
    }
}
