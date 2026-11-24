using System.Globalization;
using System.Text.RegularExpressions;
using D365KnowledgeBase.Metadata;

namespace D365EntitySqlGenerator.Services;

/// <summary>
/// Turns the value of an X++ query range into a SQL condition. A value is either a list of alternatives
/// (<c>A, B</c>, <c>!A</c>, <c>a..b</c>, <c>&gt;a</c>, <c>abc*</c>, <c>""</c>) or, in parentheses, an X++ boolean
/// expression or a call to a method that returns range text (evaluated by <see cref="XppRangeMethods"/>).
/// </summary>
public sealed class RangeTranslator
{
    /// <summary>The result for a range that filters nothing, like an empty value.</summary>
    public const string NoFilter = "";

    private const int MaxDepth = 3;
    private const string EmptyString = "\"\"";
    private const string EscapedQuote = "\\\"";

    private static readonly Regex Number = new(@"^-?\d+(\.\d+)?$", RegexOptions.Compiled);
    private static readonly string[] DateFormats = { "yyyy-MM-dd", "M/d/yyyy" };
    private static readonly string[] DateTimeFormats =
        { "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss", "M/d/yyyy h:mm:ss tt", "M/d/yyyy H:mm:ss" };

    // Platform functions that stand for a constant.
    private static readonly Dictionary<string, string> Constants = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dateNull()"] = "'1900-01-01'",
        ["maxDate()"] = "'2154-12-31'",
        ["utcDateTimeNull()"] = "'1900-01-01T00:00:00'",
        ["DateTimeUtil::minValue()"] = "'1900-01-01T00:00:00'",
        ["DateTimeUtil::maxValue()"] = "'2154-12-31T23:59:59'",
    };

    private readonly EnumSqlWriter _enums;
    private readonly XppRangeMethods _methods;

    public RangeTranslator(EnumSqlWriter enums, XppRangeMethods methods)
    {
        _enums = enums;
        _methods = methods;
    }

    /// <summary>A value as SQL; an enum value keeps its constant, recorded only once the whole range translates.</summary>
    private sealed record Operand(string Sql, string? Label, EnumSqlWriter.EnumConstant? Constant = null);

    private sealed record Alternative(string Sql, bool Negated, string? EqualsValue);

    /// <summary>
    /// The condition, with a trailing <c>  -- ...</c> naming the enum values it uses; <see cref="NoFilter"/> when the
    /// range filters nothing; null when it can't be translated.
    /// </summary>
    public string? Translate(IRangeScope scope, string dataSource, string field, string value) =>
        Translate(scope, dataSource, field, value, 0);

    private string? Translate(IRangeScope scope, string dataSource, string field, string value, int depth)
    {
        var text = value.Trim();
        if (text.Length == 0)
            return NoFilter;
        if (!IsWrapped(text))
            return ValueList(scope, dataSource, field, text);

        var inner = text[1..^1].Trim();
        if (RelativeDate(scope, dataSource, field, inner) is { } relative)
            return relative;
        if (AsCall(inner) is { } call)
        {
            var result = depth < MaxDepth ? _methods.Evaluate(call.Owner, call.Method, scope) : null;
            return result == null ? null : Translate(scope, dataSource, field, result, depth + 1);
        }
        return new RangeExpression(scope, _enums, dataSource).Translate(inner);
    }

    /// <summary>
    /// SysQueryRangeUtil <c>lessThanDate(n)</c> / <c>greaterThanDate(n)</c>: before or after today plus n days. Their
    /// bodies read the clock, so they are written against the execution date instead of being evaluated.
    /// </summary>
    private static string? RelativeDate(IRangeScope scope, string dataSource, string field, string text)
    {
        var match = Regex.Match(text, @"^(?:SysQueryRangeUtil\s*::\s*)?(lessThanDate|greaterThanDate)\s*\(\s*(-?\d+)?\s*\)$",
            RegexOptions.IgnoreCase);
        var column = match.Success ? scope.Column(dataSource, field) : null;
        if (column == null)
            return null;

        var op = match.Groups[1].Value.StartsWith("less", StringComparison.OrdinalIgnoreCase) ? "<" : ">";
        var days = match.Groups[2].Success ? match.Groups[2].Value : "0";
        return $"{column} {op} DATEADD(day, {days}, CAST({SqlGenerator.DateParam} AS date))";
    }

    // ---- Lists of alternatives -------------------------------------------------------------------------------------

    private string? ValueList(IRangeScope scope, string dataSource, string field, string text)
    {
        var column = scope.Column(dataSource, field);
        if (column == null)
            return null;

        var enumType = scope.EnumOf(dataSource, field, text);
        var type = scope.FieldType(dataSource, field);
        var labels = new List<string>();
        var constants = new List<EnumSqlWriter.EnumConstant>();
        var alternatives = new List<Alternative>();

        Operand? Read(string operandText, bool negated)
        {
            var operand = ReadOperand(operandText, enumType, type, negated);
            if (operand?.Label != null)
                labels.Add(operand.Label);
            if (operand?.Constant != null)
                constants.Add(operand.Constant);
            return operand;
        }

        foreach (var part in Split(text, ','))
        {
            var negated = part.StartsWith('!');
            var body = negated ? (part.StartsWith("!=", StringComparison.Ordinal) ? part[2..] : part[1..]).Trim() : part;
            var alternative = ReadAlternative(column, body, negated, enumType, type, Read);
            if (alternative == null)
                return null;
            alternatives.Add(alternative);
        }

        if (alternatives.Count == 0)
            return NoFilter;
        // "A, !B" has no simple meaning in a query range.
        if (alternatives.Any(a => a.Negated != alternatives[0].Negated))
            return null;

        var allNegated = alternatives[0].Negated;
        string condition;
        if (alternatives.Count == 1)
            condition = alternatives[0].Sql;
        else if (alternatives.All(a => a.EqualsValue != null))
            condition = $"{column} {(allNegated ? "NOT IN" : "IN")} ({string.Join(", ", alternatives.Select(a => a.EqualsValue))})";
        else
            condition = "(" + string.Join(allNegated ? " AND " : " OR ", alternatives.Select(a => a.Sql)) + ")";

        constants.ForEach(c => _enums.Use(c));
        return labels.Count == 0 ? condition : $"{condition}  -- {string.Join(", ", labels.Distinct())}";
    }

    private static Alternative? ReadAlternative(string column, string body, bool negated, EnumInfo? enumType, string type,
        Func<string, bool, Operand?> read)
    {
        var dots = IndexOutsideQuotes(body, "..");
        if (dots >= 0)
        {
            var from = body[..dots].Trim();
            var to = body[(dots + 2)..].Trim();
            var low = from.Length == 0 ? null : read(from, negated);
            var high = to.Length == 0 ? null : read(to, negated);
            if ((from.Length > 0 && low == null) || (to.Length > 0 && high == null) || (low == null && high == null))
                return null;

            var between = low != null && high != null ? $"{column} BETWEEN {low.Sql} AND {high.Sql}"
                : low != null ? $"{column} >= {low.Sql}"
                : $"{column} <= {high!.Sql}";
            return new Alternative(negated ? $"NOT ({between})" : between, negated, null);
        }

        var comparison = new[] { "<=", ">=", "<", ">" }.FirstOrDefault(op => body.StartsWith(op, StringComparison.Ordinal));
        if (comparison != null)
        {
            var operand = read(body[comparison.Length..].Trim(), negated);
            if (operand == null)
                return null;
            var compare = $"{column} {comparison} {operand.Sql}";
            return new Alternative(negated ? $"NOT ({compare})" : compare, negated, null);
        }

        if (enumType == null && type is "" or "String" && HasWildcard(body))
        {
            var like = $"{column} {(negated ? "NOT LIKE" : "LIKE")} {Quote(LikePattern(body))}";
            return new Alternative(like, negated, null);
        }

        var value = read(body, negated);
        return value == null ? null : new Alternative($"{column} {(negated ? "<>" : "=")} {value.Sql}", negated, value.Sql);
    }

    /// <summary>One value as SQL, typed by the field: an enum value, a number, a date or a string.</summary>
    private Operand? ReadOperand(string text, EnumInfo? enumType, string type, bool negated)
    {
        if (text.Length == 0)
            return null;
        if (text[0] == '@')   // a variable an evaluated method put there
            return new Operand(text, _enums.LabelOf(text));
        if (text == EmptyString)
            return new Operand("''", null);
        if (Constants.TryGetValue(Regex.Replace(text, @"\s+", ""), out var constant))
            return new Operand(constant, null);

        var quoted = text.Length >= 2 && text[0] == '"' && text[^1] == '"' && !text.EndsWith(EscapedQuote, StringComparison.Ordinal);
        if (quoted)
            text = text[1..^1].Replace(EscapedQuote, "\"").Replace("\\\\", "\\");
        else if (text.Contains(EscapedQuote))   // an escaped quote is a character of the value, not a delimiter
            return new Operand(Quote(text.Replace(EscapedQuote, "\"")), null);

        if (enumType != null)
        {
            var member = _enums.Resolve(enumType, text);
            return member == null ? null : new Operand(member.Sql, member.Label, member);
        }

        switch (type)
        {
            case "Enum" or "Int" or "Int64" or "Real":
                return Number.IsMatch(text) ? new Operand(text, null) : null;
            case "Date" or "UtcDateTime":
                return DateLiteral(text) is { } date ? new Operand(date, null) : null;
            case "String" or "Guid":
                return text.Contains("::") ? null : new Operand(Quote(text), null);
            default:
                // Unknown type (a system table without metadata). A word is compared as text, which fails loudly if the
                // column is an integer (an enum label); a negated word stays a comment, as it is rarely a string.
                if (Number.IsMatch(text))
                    return new Operand(text, null);
                if (DateLiteral(text) is { } guessed)
                    return new Operand(guessed, null);
                return quoted || (!negated && !text.Contains("::")) ? new Operand(Quote(text), null) : null;
        }
    }

    private static string? DateLiteral(string text)
    {
        if (DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return $"'{date:yyyy-MM-dd}'";
        return DateTime.TryParseExact(text, DateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateTime)
            ? $"'{dateTime:yyyy-MM-ddTHH:mm:ss}'"
            : null;
    }

    // ---- Text helpers ----------------------------------------------------------------------------------------------

    internal static string Quote(string text) => $"'{text.Replace("'", "''")}'";

    private static bool HasWildcard(string text) => IndexOutsideQuotes(text, "*") >= 0 || IndexOutsideQuotes(text, "?") >= 0;

    /// <summary>X++ wildcards to SQL LIKE: <c>*</c> is <c>%</c>, <c>?</c> is <c>_</c>; SQL's own wildcards are escaped.</summary>
    private static string LikePattern(string text) =>
        text.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]").Replace('*', '%').Replace('?', '_');

    /// <summary>True when the whole text is one parenthesised group.</summary>
    private static bool IsWrapped(string text)
    {
        if (text.Length < 2 || text[0] != '(' || text[^1] != ')')
            return false;
        var depth = 0;
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\') { i++; continue; }
            if (c == '"') inQuotes = !inQuotes;
            if (inQuotes) continue;
            if (c == '(') depth++;
            else if (c == ')' && --depth == 0)
                return i == text.Length - 1;
        }
        return false;
    }

    /// <summary>The method of a text that is only a call with no arguments: <c>Class::method()</c> or <c>method()</c>.</summary>
    private static (string? Owner, string Method)? AsCall(string text)
    {
        var match = Regex.Match(text, @"^(?:(\w+)\s*::\s*)?(\w+)\s*\(\s*\)$");
        if (!match.Success || Constants.ContainsKey(Regex.Replace(text, @"\s+", "")))
            return null;
        return (match.Groups[1].Success ? match.Groups[1].Value : null, match.Groups[2].Value);
    }

    /// <summary>The parts of a list, split on a separator outside quotes and parentheses, trimmed, empty ones dropped.</summary>
    private static IEnumerable<string> Split(string text, char separator)
    {
        var depth = 0;
        var inQuotes = false;
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length)
            {
                var c = text[i];
                if (c == '\\') { i++; continue; }
                if (c == '"') inQuotes = !inQuotes;
                if (inQuotes) continue;
                if (c == '(') depth++;
                else if (c == ')') depth--;
                if (c != separator || depth != 0) continue;
            }

            var part = text[start..Math.Min(i, text.Length)].Trim();
            if (part.Length > 0)
                yield return part;
            start = i + 1;
        }
    }

    private static int IndexOutsideQuotes(string text, string what)
    {
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\') { i++; continue; }
            if (text[i] == '"') inQuotes = !inQuotes;
            else if (!inQuotes && string.CompareOrdinal(text, i, what, 0, what.Length) == 0)
                return i;
        }
        return -1;
    }

    // ---- X++ boolean expressions -----------------------------------------------------------------------------------

    /// <summary>
    /// An X++ expression range: comparisons of fields (<c>DataSource.Field</c>, or a field of the range's data
    /// source), numbers, strings and enum values, joined with <c>&amp;&amp;</c>, <c>||</c> and <c>!</c>.
    /// </summary>
    private sealed class RangeExpression
    {
        private readonly IRangeScope _scope;
        private readonly EnumSqlWriter _enums;
        private readonly string _dataSource;
        private readonly List<string> _labels = new();
        private readonly List<EnumSqlWriter.EnumConstant> _constants = new();
        private List<XppToken> _tokens = new();
        private int _pos;

        public RangeExpression(IRangeScope scope, EnumSqlWriter enums, string dataSource)
        {
            _scope = scope;
            _enums = enums;
            _dataSource = dataSource;
        }

        private sealed record Node(string Sql, bool IsCondition, EnumInfo? Enum = null, string? Symbol = null, bool IsNumber = false);

        public string? Translate(string expression)
        {
            var tokens = XppTokenizer.Tokenize(expression);
            if (tokens == null)
                return null;
            _tokens = tokens;
            _pos = 0;

            var node = ParseOr();
            if (node is not { IsCondition: true } || _pos != _tokens.Count)
                return null;
            _constants.ForEach(c => _enums.Use(c));
            var condition = $"({node.Sql})";
            return _labels.Count == 0 ? condition : $"{condition}  -- {string.Join(", ", _labels.Distinct())}";
        }

        private Node? ParseOr() => ParseChain(ParseAnd, "||", "OR");

        private Node? ParseAnd() => ParseChain(ParseNot, "&&", "AND");

        private Node? ParseChain(Func<Node?> next, string symbol, string sql)
        {
            var left = next();
            while (left != null && Accept(symbol))
            {
                var right = next();
                left = left.IsCondition && right is { IsCondition: true } ? new Node($"{left.Sql} {sql} {right.Sql}", true) : null;
            }
            return left;
        }

        private Node? ParseNot()
        {
            if (!Accept("!"))
                return ParseComparison();
            var inner = ParseNot();
            return inner is { IsCondition: true } ? new Node($"NOT {(inner.Sql.StartsWith('(') ? inner.Sql : $"({inner.Sql})")}", true) : null;
        }

        private Node? ParseComparison()
        {
            var left = ParsePrimary();
            var op = new[] { "==", "!=", "<=", ">=", "<", ">" }.FirstOrDefault(Peek);
            if (left == null || op == null)
                return left;
            _pos++;

            var right = ParsePrimary();
            if (right == null)
                return null;
            left = Resolve(left, right.Enum);
            right = Resolve(right, left?.Enum);
            if (left == null || right == null || left.IsCondition || right.IsCondition || left.Symbol != null || right.Symbol != null)
                return null;

            var sqlOp = op switch { "==" => "=", "!=" => "<>", _ => op };
            return new Node($"{left.Sql} {sqlOp} {right.Sql}", true);
        }

        /// <summary>An enum value compared with an enum field becomes its integer; a bare number gets the value's name.</summary>
        private Node? Resolve(Node node, EnumInfo? otherEnum)
        {
            if (node.Symbol != null)
            {
                var enumType = otherEnum ?? _scope.EnumOf(_dataSource, "", node.Symbol);
                var member = enumType == null ? null : _enums.Resolve(enumType, node.Symbol);
                if (member == null)
                    return null;
                _labels.Add(member.Label);
                _constants.Add(member);
                return new Node(member.Sql, false);
            }
            if (node.IsNumber && otherEnum != null && _enums.Resolve(otherEnum, node.Sql) is { } named)
                _labels.Add(named.Label);
            return node;
        }

        private Node? ParsePrimary()
        {
            if (_pos >= _tokens.Count)
                return null;

            var token = _tokens[_pos++];
            switch (token.Kind)
            {
                case XppTokenKind.Number:
                    return new Node(token.Text, false, IsNumber: true);
                case XppTokenKind.String:
                    return new Node(Quote(token.Text), false);
                case XppTokenKind.Symbol when token.Text == "(":
                    var inner = ParseOr();
                    return inner != null && Accept(")") ? inner with { Sql = $"({inner.Sql})" } : null;
                case XppTokenKind.Identifier:
                    return ParseName(token.Text);
                default:
                    return null;
            }
        }

        private Node? ParseName(string name)
        {
            if (Accept("."))
                return _pos < _tokens.Count && _tokens[_pos].Kind == XppTokenKind.Identifier ? Field(name, _tokens[_pos++].Text) : null;

            if (Accept("::"))
            {
                if (_pos >= _tokens.Count || _tokens[_pos].Kind != XppTokenKind.Identifier)
                    return null;
                var member = _tokens[_pos++].Text;
                return Peek("(") ? Function($"{name}::{member}") : new Node($"{name}::{member}", false, Symbol: $"{name}::{member}");
            }

            return Peek("(") ? Function(name) : Field(_dataSource, name);
        }

        private Node? Field(string dataSource, string field)
        {
            var column = _scope.Column(dataSource, field);
            return column == null ? null : new Node(column, false, _scope.EnumOf(dataSource, field, ""));
        }

        /// <summary>Only the functions that stand for a constant; anything else would need the X++ runtime.</summary>
        private Node? Function(string name)
        {
            if (!Accept("(") || !Accept(")"))
                return null;
            return Constants.TryGetValue(name + "()", out var constant) ? new Node(constant, false) : null;
        }

        private bool Peek(string symbol) =>
            _pos < _tokens.Count && _tokens[_pos].Kind == XppTokenKind.Symbol && _tokens[_pos].Text == symbol;

        private bool Accept(string symbol)
        {
            if (!Peek(symbol))
                return false;
            _pos++;
            return true;
        }
    }
}
