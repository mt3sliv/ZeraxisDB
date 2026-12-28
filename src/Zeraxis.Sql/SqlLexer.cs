using System.Text;

namespace Zeraxis.Sql;

public sealed class SqlException : Exception
{
    public int Line { get; }
    public int Column { get; }
    internal SqlException(string message, SqlToken token, Exception? inner = null)
        : base($"{message} (line {token.Line}, column {token.Column})", inner)
        => (Line, Column) = (token.Line, token.Column);
}

public record SqlToken(SqlTokenType Type, string Value, int Line, int Column)
{
    public override string ToString() => $"{Type}('{Value}') at {Line}:{Column}";
}

public sealed class SqlLexer(string input)
{
    private static readonly Dictionary<string, SqlTokenType> Keywords = Enum.GetValues<SqlTokenType>()
        .Where(t => t.ToString().StartsWith("Keyword", StringComparison.Ordinal))
        .ToDictionary(t => t.ToString()[7..], StringComparer.OrdinalIgnoreCase);
    private int _pos, _line = 1, _column = 1;
    private char Peek(int n = 0) => _pos + n < input.Length ? input[_pos + n] : '\0';
    private char Take()
    {
        char c = input[_pos++];
        if (c == '\n') { _line++; _column = 1; }
        else _column++;
        return c;
    }
    private static bool Word(char c) => char.IsLetterOrDigit(c) || c == '_';

    public List<SqlToken> Tokenize()
    {
        ArgumentNullException.ThrowIfNull(input);
        var result = new List<SqlToken>();
        _pos = 0;
        _line = _column = 1;
        if (input.Length > 1_048_576) throw new SqlException("Statement too long", new(SqlTokenType.Invalid, "", 1, 1));
        while (_pos < input.Length)
        {
            int start = _pos, line = _line, column = _column;
            SqlException Error(string message) => new(message, new(SqlTokenType.Invalid, "", line, column));
            char c = Take();
            if (char.IsWhiteSpace(c)) continue;
            if (c == '-' && Peek() == '-')
            {
                while (_pos < input.Length && Peek() != '\n') Take();
                continue;
            }
            if (c == '/' && Peek() == '*')
            {
                Take();
                while (_pos < input.Length && !(Peek() == '*' && Peek(1) == '/')) Take();
                if (_pos == input.Length) throw Error("Unclosed comment");
                Take(); Take();
                continue;
            }
            if (result.Count >= 8192) throw Error("Too many tokens");
            SqlTokenType type;
            string? text = null;
            if (c is '\'' or '"')
            {
                var value = new StringBuilder();
                while (true)
                {
                    if (_pos == input.Length) throw Error("Unclosed quote");
                    char ch = Take();
                    if (ch != c) { value.Append(ch); continue; }
                    if (Peek() != c) break;
                    value.Append(Take());
                }
                type = c == '\'' ? SqlTokenType.StringLiteral : SqlTokenType.QuotedIdentifier;
                text = value.ToString();
            }
            else if (Word(c) && !char.IsDigit(c) || c == '@')
            {
                if (c == '@' && !Word(Peek())) throw Error("Expected a parameter name after @");
                while (Word(Peek())) Take();
                text = input[start.._pos];
                type = c == '@' ? SqlTokenType.Parameter :
                    Keywords.GetValueOrDefault(text.Replace("_", ""), SqlTokenType.Identifier);
            }
            else if (char.IsAsciiDigit(c))
            {
                while (char.IsAsciiDigit(Peek())) Take();
                type = SqlTokenType.IntegerLiteral;
                if (Peek() == '.')
                {
                    Take();
                    if (!char.IsAsciiDigit(Peek())) throw Error("Expected digits after decimal point");
                    while (char.IsAsciiDigit(Peek())) Take();
                    type = SqlTokenType.DecimalLiteral;
                }
            }
            else if ((c is '<' or '>' or '!' && Peek() == '=') || (c == '=' && Peek() == '>') ||
                     (c == '<' && Peek() == '>') || (c == '|' && Peek() == '|'))
            {
                Take();
                type = SqlTokenType.Symbol;
            }
            else type = c switch
            {
                '=' => SqlTokenType.Equals, '>' => SqlTokenType.GreaterThan, '<' => SqlTokenType.LessThan,
                ',' => SqlTokenType.Comma, '(' => SqlTokenType.LeftParen, ')' => SqlTokenType.RightParen,
                '.' => SqlTokenType.Dot, ';' => SqlTokenType.Semicolon,
                '+' or '-' or '*' or '/' or '%' => SqlTokenType.Symbol,
                _ => throw Error("Unexpected character")
            };
            result.Add(new(type, text ?? input[start.._pos], line, column));
        }
        result.Add(new(SqlTokenType.EOF, "", _line, _column));
        return result;
    }
}
