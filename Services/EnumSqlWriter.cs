using D365KnowledgeBase.Metadata;

namespace D365EntitySqlGenerator.Services;

/// <summary>
/// Writes enum constants as SQL with an end-of-line comment naming them. A regular enum has a fixed integer. The
/// integers of an extensible enum differ per environment, so its values become variables the script header lists.
/// </summary>
public sealed class EnumSqlWriter
{
    /// <summary>An enum value as SQL: its integer, or the variable that holds it.</summary>
    public sealed record EnumConstant(string Sql, string Label, bool IsVariable);

    private readonly SortedDictionary<string, string> _variables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Variable name → "Enum::Value", for the script being generated.</summary>
    public IReadOnlyDictionary<string, string> Variables => _variables;

    /// <summary>The text of a label reference (<c>@SYS9046</c>), so a range can name a value by its label; null when unknown.</summary>
    public Func<string, string?>? LabelText { get; set; }

    public void Clear() => _variables.Clear();

    /// <summary>The "Enum::Value" a variable of this script holds; null for anything else.</summary>
    public string? LabelOf(string variable) => _variables.TryGetValue(variable, out var label) ? label : null;

    /// <summary>
    /// The condition with its comment, from one value, a comma list, or negated values (<c>!X</c>, <c>!= X</c>,
    /// <c>!X, !Y</c>). Null when the text is anything else or names a value the enum does not have.
    /// </summary>
    public string? Condition(string column, EnumInfo enumType, string value)
    {
        var parts = value.Split(',').Select(part => part.Trim()).ToList();
        var negated = parts[0].StartsWith('!');
        if (parts.Any(part => part.StartsWith('!') != negated))
            return null;

        var constants = parts.Select(part => Resolve(enumType, negated ? WithoutNot(part) : part)).ToList();
        if (constants.Contains(null))
            return null;

        var values = constants.Select(c => Use(c!)).ToList();
        var condition = values.Count > 1
            ? $"{column} {(negated ? "NOT IN" : "IN")} ({string.Join(", ", values)})"
            : $"{column} {(negated ? "<>" : "=")} {values[0]}";
        return $"{condition}  -- {string.Join(", ", constants.Select(c => c!.Label))}";
    }

    /// <summary>The SQL of a constant; a variable is recorded so the header lists it.</summary>
    public string Use(EnumConstant constant)
    {
        if (constant.IsVariable)
            _variables[constant.Sql] = constant.Label;
        return constant.Sql;
    }

    /// <summary>
    /// A value of the enum, named as X++ allows in a range: <c>Enum::Value</c>, <c>Value</c>, its integer, or its
    /// label text. Null when the enum has no such value.
    /// </summary>
    public EnumConstant? Resolve(EnumInfo enumType, string text)
    {
        var separator = text.IndexOf("::", StringComparison.Ordinal);
        var symbol = separator >= 0 ? text[(separator + 2)..].Trim() : text.Trim();
        if (symbol.Length == 0)
            return null;

        if (int.TryParse(symbol, out var number))
        {
            // An extensible enum's number can't be named from the metadata: the file's integers aren't the environment's.
            if (enumType.IsExtensible)
                return new EnumConstant(symbol, $"{enumType.Name} value {number} (as written, verify)", false);
            var named = enumType.FindValue(number);
            return new EnumConstant(symbol, named != null ? $"{enumType.Name}::{named.Name}" : $"{enumType.Name} value {number}", false);
        }

        var member = enumType.FindValue(symbol) ?? (separator < 0 ? FindByLabel(enumType, symbol) : null);
        if (member == null)
            return null;

        var label = $"{enumType.Name}::{member.Name}";
        return enumType.IsExtensible
            ? new EnumConstant($"@Enum_{enumType.Name}_{member.Name}", label, true)
            : new EnumConstant(member.Value.ToString(), label, false);
    }

    private EnumValueInfo? FindByLabel(EnumInfo enumType, string text) =>
        enumType.Values.FirstOrDefault(v => v.Label.Length > 0
            && string.Equals(v.Label.StartsWith('@') ? LabelText?.Invoke(v.Label) : v.Label, text, StringComparison.OrdinalIgnoreCase));

    private static string WithoutNot(string part) =>
        (part.StartsWith("!=", StringComparison.Ordinal) ? part[2..] : part[1..]).Trim();
}
