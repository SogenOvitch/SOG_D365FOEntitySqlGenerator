using D365KnowledgeBase.Metadata;

namespace D365EntitySqlGenerator.Services;

/// <summary>What translating a query range needs from the script being generated.</summary>
public interface IRangeScope
{
    /// <summary>A data source field as SQL; null when the data source is not in the script at that point.</summary>
    string? Column(string dataSource, string field);

    /// <summary>The enum a value belongs to: the one it names (<c>NoYes::Yes</c>), else the field's; null when none.</summary>
    EnumInfo? EnumOf(string dataSource, string field, string value);

    /// <summary>The field's base type ("String", "Int", "Enum", "UtcDateTime"...); empty when unknown.</summary>
    string FieldType(string dataSource, string field);

    /// <summary>The variable holding a table's id, recorded so the script header lists it.</summary>
    string TableId(string table);

    /// <summary>The variable holding a field's id, recorded so the script header lists it.</summary>
    string FieldId(string table, string field);
}
