using D365KnowledgeBase.Metadata;

namespace D365EntitySqlGenerator.Services;

public sealed class JoinResolution
{
    /// <summary>ON conditions, already formatted as "alias.col = alias.col" or "alias.col = value".</summary>
    public List<string> Conditions { get; } = new();

    /// <summary>True when a named relation could not be resolved (nested entity / view / missing table).</summary>
    public bool Unresolved { get; set; }

    public List<string> Notes { get; } = new();
}

/// <summary>
/// Turns a datasource's relations into SQL ON conditions.
/// Two relation forms:
///  - explicit:  JoinDataSource.Field = thisDataSource.RelatedField
///  - named:     resolved from thisDataSource's AxTable relation (Field → RelatedField on RelatedTable)
/// </summary>
public sealed class RelationResolver
{
    public JoinResolution Resolve(EntityDataSourceInfo ds)
    {
        var result = new JoinResolution();

        foreach (var rel in ds.Relations)
        {
            // A relation node often carries BOTH an explicit Field/RelatedField pair and a
            // JoinRelationName label. The explicit pair is the already-resolved join, so prefer it;
            // only fall back to resolving the named table relation when no explicit pair is present.
            if (rel.HasFieldPair)
                ResolveExplicit(ds, rel, result);
            else if (rel.IsNamed)
                ResolveNamed(ds, rel, result);
            else
                result.Notes.Add("incomplete relation");
        }

        return result;
    }

    private static void ResolveExplicit(EntityDataSourceInfo ds, DataSourceRelationInfo rel, JoinResolution result)
    {
        // JoinDataSource.Field = thisDataSource.RelatedField ; JoinDataSource omitted → parent.
        var otherAlias = rel.JoinDataSource ?? ds.Parent?.Name ?? "";
        if (rel.Field != null && rel.RelatedField != null && otherAlias.Length > 0)
            result.Conditions.Add($"{Q(otherAlias)}.{rel.Field} = {Q(ds.Name)}.{rel.RelatedField}");
        else
            result.Notes.Add("incomplete relation");
    }

    private static void ResolveNamed(EntityDataSourceInfo ds, DataSourceRelationInfo rel, JoinResolution result)
    {
        var name = rel.JoinRelationName!;
        var parent = ds.Parent;

        // The relation can be owned by the datasource's own table (FK on the child → parent) or by the
        // parent's table, and JoinRelationName matches its Name or its RelatedTableRole. TableRelationLookup
        // tries name then role, child then parent; failing both, a relation whose RelatedTable is the other
        // table — a best guess, flagged "verify".
        var match = TableRelationLookup.Find(ds, name);
        if (match == null)
        {
            result.Unresolved = true;
            result.Notes.Add($"relation '{name}' not found on {ds.Table} or {parent?.Table}");
            return;
        }

        if (match.IsGuess)
        {
            var side = match.DefinedOnChild ? "child" : "parent";
            var otherTable = match.DefinedOnChild ? parent?.Table : ds.Table;
            result.Notes.Add(match.IsAmbiguous
                ? $"ambiguous join: {match.CandidateCount} {side} relations to {otherTable}; using '{match.Relation.Name}' (verify)"
                : $"join matched by table via {side} relation '{match.Relation.Name}' (verify)");
        }

        // Child owns:  child.Field = related.RelatedField.  Parent owns:  parent.Field = child.RelatedField.
        var tableRel = match.Relation;
        var fieldSideAlias = match.DefinedOnChild ? ds.Name : parent?.Name ?? "";
        var relatedSideAlias = match.DefinedOnChild
            ? (TableRelationLookup.FindAncestorReading(ds, tableRel.RelatedTable)?.Name ?? parent?.Name ?? "")
            : ds.Name;

        foreach (var c in tableRel.Constraints)
        {
            switch (c.Kind)
            {
                case RelationConstraintKind.Field:
                    if (fieldSideAlias.Length > 0 && relatedSideAlias.Length > 0)
                        result.Conditions.Add($"{Q(fieldSideAlias)}.{c.Field} = {Q(relatedSideAlias)}.{c.RelatedField}");
                    break;
                case RelationConstraintKind.Fixed:
                    if (fieldSideAlias.Length > 0)
                        result.Conditions.Add($"{Q(fieldSideAlias)}.{c.Field} = {c.Value}");
                    break;
                case RelationConstraintKind.RelatedFixed:
                    if (relatedSideAlias.Length > 0)
                        result.Conditions.Add($"{Q(relatedSideAlias)}.{c.RelatedField} = {c.Value}");
                    break;
            }
        }
    }

    /// <summary>Datasource aliases are PascalCase identifiers in D365; emit them plain for readability.</summary>
    private static string Q(string alias) => alias;
}
