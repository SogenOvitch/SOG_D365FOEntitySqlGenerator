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
    private readonly EntityLoader _meta;

    public RelationResolver(EntityLoader meta) => _meta = meta;

    /// <param name="column">Writes a datasource field as SQL, from the datasource alias and the field name.</param>
    /// <param name="fixedCondition">Writes a fixed relation constraint, from the alias, the field and the value.</param>
    public JoinResolution Resolve(EntityDataSourceInfo ds, Func<string, string, string> column,
        Func<string, string, string, string> fixedCondition)
    {
        var result = new JoinResolution();

        // UseRelations with no relation of its own: the platform still joins on a table relation.
        if (ds.Relations.Count == 0 && ds.UseRelations && ds.Parent != null)
        {
            var implicitMatch = TableRelationLookup.FindImplicit(ds, _meta);
            if (implicitMatch == null)
                result.Notes.Add($"UseRelations, but no relation between {ds.Table} and {ds.Parent.Table}");
            else
                AddConstraints(ds, implicitMatch, result, column, fixedCondition, GuessNote(ds, implicitMatch));
            return result;
        }

        foreach (var rel in ds.Relations)
        {
            // A relation node often carries BOTH an explicit Field/RelatedField pair and a
            // JoinRelationName label. The explicit pair is the already-resolved join, so prefer it;
            // only fall back to resolving the named table relation when no explicit pair is present.
            if (rel.HasFieldPair)
                ResolveExplicit(ds, rel, result, column);
            else if (rel.IsNamed)
                ResolveNamed(ds, rel, result, column, fixedCondition);
            else
                result.Notes.Add("incomplete relation");
        }

        return result;
    }

    private static void ResolveExplicit(EntityDataSourceInfo ds, DataSourceRelationInfo rel, JoinResolution result,
        Func<string, string, string> column)
    {
        // JoinDataSource.Field = thisDataSource.RelatedField ; JoinDataSource omitted → parent.
        var otherAlias = rel.JoinDataSource ?? ds.Parent?.Name ?? "";
        if (rel.Field != null && rel.RelatedField != null && otherAlias.Length > 0)
            result.Conditions.Add($"{column(otherAlias, rel.Field)} = {column(ds.Name, rel.RelatedField)}");
        else
            result.Notes.Add("incomplete relation");
    }

    private void ResolveNamed(EntityDataSourceInfo ds, DataSourceRelationInfo rel, JoinResolution result,
        Func<string, string, string> column, Func<string, string, string, string> fixedCondition)
    {
        var name = rel.JoinRelationName!;
        var parent = ds.Parent;

        // The platform's order (TableRelationLookup): the name on the parent's tables, then on the child's, then a
        // RelatedTableRole; failing all, the first relation between the two tables — a guess, flagged "verify".
        var match = TableRelationLookup.Find(ds, name, _meta);
        if (match == null)
        {
            result.Unresolved = true;
            result.Notes.Add($"relation '{name}' not found on {ds.Table} or {parent?.Table}");
            return;
        }

        AddConstraints(ds, match, result, column, fixedCondition, match.IsGuess ? GuessNote(ds, match) : null);
    }

    /// <summary>
    /// The note of a relation picked by table. With UseRelations that is how the platform relates the two tables, so
    /// only a choice among several is flagged; without it the pick replaces a name that matched nothing.
    /// </summary>
    private static string? GuessNote(EntityDataSourceInfo ds, TableRelationMatch match)
    {
        var side = match.DefinedOnChild ? "child" : "parent";
        var otherTable = match.DefinedOnChild ? ds.Parent?.Table : ds.Table;
        if (match.IsAmbiguous)
            return $"ambiguous join: {match.CandidateCount} {side} relations to {otherTable}; using '{match.Relation.Name}' (verify)";
        return ds.UseRelations ? null : $"join matched by table via {side} relation '{match.Relation.Name}' (verify)";
    }

    private void AddConstraints(EntityDataSourceInfo ds, TableRelationMatch match, JoinResolution result,
        Func<string, string, string> column, Func<string, string, string, string> fixedCondition, string? note)
    {
        if (note != null)
            result.Notes.Add(note);

        // Child owns:  child.Field = related.RelatedField.  Parent owns:  parent.Field = child.RelatedField.
        var parent = ds.Parent;
        var tableRel = match.Relation;
        var fieldSideAlias = match.DefinedOnChild ? ds.Name : parent?.Name ?? "";
        var relatedSideAlias = match.DefinedOnChild
            ? (TableRelationLookup.FindAncestorReading(ds, tableRel.RelatedTable, _meta)?.Name ?? parent?.Name ?? "")
            : ds.Name;

        foreach (var c in tableRel.Constraints)
        {
            switch (c.Kind)
            {
                case RelationConstraintKind.Field:
                    if (fieldSideAlias.Length > 0 && relatedSideAlias.Length > 0)
                        result.Conditions.Add($"{column(fieldSideAlias, c.Field)} = {column(relatedSideAlias, c.RelatedField)}");
                    break;
                case RelationConstraintKind.Fixed:
                    if (fieldSideAlias.Length > 0)
                        result.Conditions.Add(fixedCondition(fieldSideAlias, c.Field, c.Value));
                    break;
                case RelationConstraintKind.RelatedFixed:
                    if (relatedSideAlias.Length > 0)
                        result.Conditions.Add(fixedCondition(relatedSideAlias, c.RelatedField, c.Value));
                    break;
            }
        }
    }
}
