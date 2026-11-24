namespace D365EntitySqlGenerator.Services;

internal enum XppTokenKind { Identifier, Number, String, Symbol }

internal readonly record struct XppToken(XppTokenKind Kind, string Text);

/// <summary>Splits the small X++ subset used in query ranges and their helper methods into tokens.</summary>
internal static class XppTokenizer
{
    // Longest first, so "::" wins over ":" and "==" over "=".
    private static readonly string[] Symbols =
        { "::", "==", "!=", "<=", ">=", "&&", "||", "(", ")", ",", ".", "!", "<", ">", "+", ";" };

    /// <summary>The tokens, or null on anything outside the subset (an unknown character, an unterminated string).</summary>
    public static List<XppToken>? Tokenize(string text)
    {
        var tokens = new List<XppToken>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                    i++;
                tokens.Add(new XppToken(XppTokenKind.Identifier, text[start..i]));
            }
            else if (char.IsDigit(c))
            {
                var start = i;
                while (i < text.Length && char.IsDigit(text[i]))
                    i++;
                if (i + 1 < text.Length && text[i] == '.' && char.IsDigit(text[i + 1]))
                {
                    i++;
                    while (i < text.Length && char.IsDigit(text[i]))
                        i++;
                }
                tokens.Add(new XppToken(XppTokenKind.Number, text[start..i]));
            }
            else if (c == '"' || c == '\'')
            {
                var value = ReadString(text, ref i);
                if (value == null)
                    return null;
                tokens.Add(new XppToken(XppTokenKind.String, value));
            }
            else
            {
                var symbol = Symbols.FirstOrDefault(s => string.CompareOrdinal(text, i, s, 0, s.Length) == 0);
                if (symbol == null)
                    return null;
                tokens.Add(new XppToken(XppTokenKind.Symbol, symbol));
                i += symbol.Length;
            }
        }
        return tokens;
    }

    /// <summary>A quoted string from <paramref name="i"/>, unescaped; null when it never closes.</summary>
    private static string? ReadString(string text, ref int i)
    {
        var quote = text[i++];
        var value = new System.Text.StringBuilder();
        while (i < text.Length)
        {
            var c = text[i++];
            if (c == quote)
                return value.ToString();
            if (c == '\\' && i < text.Length)
                c = text[i++] switch { 'n' => '\n', 't' => '\t', var escaped => escaped };
            value.Append(c);
        }
        return null;
    }
}
