using System.Globalization;
using System.Text;

namespace ChaseDB.Engine;

public enum TokenKind { Identifier, Number, String, Symbol, End }

public readonly record struct Token(TokenKind Kind, string Text, object? Value, int Position)
{
    /// <summary>True if this is the given keyword (keywords are case-insensitive identifiers).</summary>
    public bool Is(string keyword) => Kind == TokenKind.Identifier && string.Equals(Text, keyword, StringComparison.OrdinalIgnoreCase);
    public bool IsSymbol(string symbol) => Kind == TokenKind.Symbol && Text == symbol;
    public override string ToString() => Kind == TokenKind.End ? "end of input" : $"'{Text}'";
}

/// <summary>
/// Step 1 of running a query: turn raw text like "SELECT name FROM users"
/// into a list of tokens the parser can reason about.
/// </summary>
public static class Lexer
{
    private static readonly string[] TwoCharSymbols = ["<=", ">=", "<>", "!=", "||"];
    private const string OneCharSymbols = "(),;*=<>+-/%.";

    public static List<Token> Tokenize(string sql)
    {
        var tokens = new List<Token>();
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];

            if (char.IsWhiteSpace(c)) { i++; continue; }

            // -- line comments
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                continue;
            }

            int start = i;

            if (char.IsLetter(c) || c == '_')
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                tokens.Add(new Token(TokenKind.Identifier, sql[start..i], null, start));
                continue;
            }

            if (char.IsDigit(c))
            {
                bool isDecimal = false;
                while (i < sql.Length && (char.IsDigit(sql[i]) || (sql[i] == '.' && !isDecimal)))
                {
                    if (sql[i] == '.') isDecimal = true;
                    i++;
                }
                string text = sql[start..i];
                // Cast each branch to object, otherwise C# would turn the long into a double.
                object value = isDecimal
                    ? (object)double.Parse(text, CultureInfo.InvariantCulture)
                    : (object)long.Parse(text, CultureInfo.InvariantCulture);
                tokens.Add(new Token(TokenKind.Number, text, value, start));
                continue;
            }

            if (c == '\'')
            {
                var sb = new StringBuilder();
                i++;
                while (true)
                {
                    if (i >= sql.Length) throw new SqlException($"Unterminated string starting at position {start}");
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'') { sb.Append('\''); i += 2; continue; }
                        i++;
                        break;
                    }
                    sb.Append(sql[i++]);
                }
                tokens.Add(new Token(TokenKind.String, sql[start..i], sb.ToString(), start));
                continue;
            }

            if (i + 1 < sql.Length && Array.IndexOf(TwoCharSymbols, sql.Substring(i, 2)) >= 0)
            {
                tokens.Add(new Token(TokenKind.Symbol, sql.Substring(i, 2), null, start));
                i += 2;
                continue;
            }

            if (OneCharSymbols.Contains(c))
            {
                tokens.Add(new Token(TokenKind.Symbol, c.ToString(), null, start));
                i++;
                continue;
            }

            throw new SqlException($"Unexpected character '{c}' at position {i}");
        }
        tokens.Add(new Token(TokenKind.End, "", null, sql.Length));
        return tokens;
    }
}
