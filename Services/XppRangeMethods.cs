using System.Text.RegularExpressions;
using D365KnowledgeBase.Metadata;

namespace D365EntitySqlGenerator.Services;

/// <summary>
/// Evaluates the X++ methods a query range calls, <c>(Class::method())</c> or <c>(method())</c> for a
/// SysQueryRangeUtil function, when the body is a single return of a static expression: strings, enum values, table
/// and field ids, <c>strFmt</c>, <c>+</c>, the SysQuery helpers and other such methods. The result is range text; ids
/// that differ per environment become script variables. Anything else (lists, sets, queries, dates) is not evaluated.
/// </summary>
public sealed class XppRangeMethods
{
    private const int MaxDepth = 4;
    private const string RangeFunctionClass = "SysQueryRangeUtil";

    // X++ query values quote a string holding one of these characters (SysQueryRangeUtil::value).
    private const string QuotedCharacters = " *\",.()\\<>!=";

    private static readonly Regex Comments = new(@"//[^\n]*|/\*.*?\*/", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex SingleReturn = new(@"^\s*return\s+(.*);\s*$", RegexOptions.Singleline | RegexOptions.Compiled);

    private readonly EntityLoader _meta;
    private readonly EnumSqlWriter _enums;

    public XppRangeMethods(EntityLoader meta, EnumSqlWriter enums)
    {
        _meta = meta;
        _enums = enums;
    }

    private enum Kind { String, Number, Symbol, Identifier, Range }

    private sealed record Value(string Text, Kind Kind);

    /// <summary>The range text the method returns; null when it can't be evaluated statically.</summary>
    /// <param name="owner">The class, or null for a SysQueryRangeUtil function called by its name alone.</param>
    public string? Evaluate(string? owner, string method, IRangeScope scope) =>
        Call(owner ?? RangeFunctionClass, method, new List<Value>(), scope, 0)?.Text;

    private Value? Call(string? owner, string name, List<Value> args, IRangeScope scope, int depth)
    {
        if (owner == null || Is(owner, "SysQuery", "SysQueryRangeUtil", "xSysQuery"))
        {
            switch (name.ToLowerInvariant())
            {
                case "value" when args.Count == 1: return new Value(QueryValue(args[0]), Kind.Range);
                case "valuenot" when args.Count == 1: return new Value("!" + QueryValue(args[0]), Kind.Range);
                case "valueemptystring" when args.Count == 0: return new Value("\"\"", Kind.Range);
                case "valuenotemptystring" when args.Count == 0: return new Value("!\"\"", Kind.Range);
                case "valueunlimited" when args.Count == 0: return new Value("", Kind.Range);
                case "range" when args.Count == 2: return new Value(QueryValue(args[0]) + ".." + QueryValue(args[1]), Kind.Range);
            }
        }

        // "Now" is the execution date the script already takes as a parameter.
        if (owner != null && Is(owner, "DateTimeUtil") && Is(name, "utcNow", "getSystemDateTime") && args.Count == 0)
            return new Value(SqlGenerator.DateParam, Kind.Range);

        if (owner == null)
            return Intrinsic(name, args, scope);

        return args.Count == 0 && depth < MaxDepth ? EvaluateBody(owner, name, scope, depth + 1) : null;
    }

    /// <summary>The compile-time functions and conversions the helper methods use.</summary>
    private Value? Intrinsic(string name, List<Value> args, IRangeScope scope)
    {
        switch (name.ToLowerInvariant())
        {
            case "strfmt" when args.Count >= 1 && args[0].Kind == Kind.String:
                var text = Regex.Replace(args[0].Text, @"%(\d)", m =>
                {
                    var index = m.Groups[1].Value[0] - '0';
                    return index < args.Count ? args[index].Text : m.Value;
                });
                return new Value(text, Kind.String);
            case "enum2int" when args.Count == 1 && args[0].Kind == Kind.Symbol:
                return EnumInt(args[0].Text);
            case "tablenum" or "tablename2id" when args.Count == 1:
                return new Value(scope.TableId(args[0].Text), Kind.Range);
            case "fieldnum" when args.Count == 2:
                return new Value(scope.FieldId(args[0].Text, args[1].Text), Kind.Range);
            case "tablestr" or "classstr" or "enumstr" or "identifierstr" or "formstr" or "querystr" or "viewstr" when args.Count == 1:
                return new Value(args[0].Text, Kind.String);
            case "fieldstr" when args.Count == 2:
                return new Value(args[1].Text, Kind.String);
            case "queryvalue" when args.Count == 1:
                return new Value(QueryValue(args[0]), Kind.Range);
            case "int2str" or "int642str" or "any2str" when args.Count == 1:
                return new Value(args[0].Text, Kind.String);
            default:
                return null;
        }
    }

    private Value? EnumInt(string symbol)
    {
        var separator = symbol.IndexOf("::", StringComparison.Ordinal);
        var enumType = _meta.GetEnum(symbol[..separator]);
        var constant = enumType == null ? null : _enums.Resolve(enumType, symbol);
        return constant == null ? null : new Value(_enums.Use(constant), Kind.Range);
    }

    /// <summary>A value as a query range writes it: a string with special characters is quoted.</summary>
    private static string QueryValue(Value value)
    {
        if (value.Kind != Kind.String || value.Text.IndexOfAny(QuotedCharacters.ToCharArray()) < 0)
            return value.Text;
        return "\"" + value.Text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private Value? EvaluateBody(string owner, string method, IRangeScope scope, int depth)
    {
        var source = _meta.FindMethodSource(owner, method);
        if (source == null)
            return null;

        var code = Comments.Replace(source, " ");
        var open = code.IndexOf('{');
        var close = code.LastIndexOf('}');
        if (open < 0 || close < open)
            return null;

        var body = SingleReturn.Match(code[(open + 1)..close]);
        var tokens = body.Success ? XppTokenizer.Tokenize(body.Groups[1].Value) : null;
        if (tokens == null)
            return null;

        var parser = new BodyParser(this, tokens, scope, depth);
        var result = parser.ParseSum();
        return parser.AtEnd ? result : null;
    }

    private static bool Is(string name, params string[] candidates) =>
        candidates.Any(c => string.Equals(name, c, StringComparison.OrdinalIgnoreCase));

    /// <summary>expression := term ('+' term)*; term := string | number | '(' expression ')' | call | Enum::Value | name.</summary>
    private sealed class BodyParser
    {
        private readonly XppRangeMethods _owner;
        private readonly List<XppToken> _tokens;
        private readonly IRangeScope _scope;
        private readonly int _depth;
        private int _pos;

        public BodyParser(XppRangeMethods owner, List<XppToken> tokens, IRangeScope scope, int depth)
        {
            _owner = owner;
            _tokens = tokens;
            _scope = scope;
            _depth = depth;
        }

        public bool AtEnd => _pos == _tokens.Count;

        public Value? ParseSum()
        {
            var left = ParseTerm();
            while (left != null && Accept("+"))
            {
                var right = ParseTerm();
                left = right == null ? null : new Value(left.Text + right.Text, Kind.String);
            }
            return left;
        }

        private Value? ParseTerm()
        {
            if (AtEnd)
                return null;

            var token = _tokens[_pos++];
            switch (token.Kind)
            {
                case XppTokenKind.String:
                    return new Value(token.Text, Kind.String);
                case XppTokenKind.Number:
                    return new Value(token.Text, Kind.Number);
                case XppTokenKind.Symbol when token.Text == "(":
                    var inner = ParseSum();
                    return inner != null && Accept(")") ? inner : null;
                case XppTokenKind.Identifier:
                    if (Accept("::"))
                    {
                        if (AtEnd || _tokens[_pos].Kind != XppTokenKind.Identifier)
                            return null;
                        var member = _tokens[_pos++].Text;
                        if (!Peek("("))
                            return new Value(token.Text + "::" + member, Kind.Symbol);
                        var args = ParseArguments();
                        return args == null ? null : _owner.Call(token.Text, member, args, _scope, _depth);
                    }
                    if (Peek("("))
                    {
                        var args = ParseArguments();
                        return args == null ? null : _owner.Call(null, token.Text, args, _scope, _depth);
                    }
                    return new Value(token.Text, Kind.Identifier);
                default:
                    return null;
            }
        }

        private List<Value>? ParseArguments()
        {
            Accept("(");
            var args = new List<Value>();
            if (Accept(")"))
                return args;
            do
            {
                var arg = ParseSum();
                if (arg == null)
                    return null;
                args.Add(arg);
            }
            while (Accept(","));
            return Accept(")") ? args : null;
        }

        private bool Peek(string symbol) =>
            !AtEnd && _tokens[_pos].Kind == XppTokenKind.Symbol && _tokens[_pos].Text == symbol;

        private bool Accept(string symbol)
        {
            if (!Peek(symbol))
                return false;
            _pos++;
            return true;
        }
    }
}
