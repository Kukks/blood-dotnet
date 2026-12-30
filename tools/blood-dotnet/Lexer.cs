namespace Blood.Dotnet;

internal enum TokenKind
{
    Eof,
    Newline,
    Identifier,
    Int,
    Float,
    String,
    Char,
    At,
    Arrow,
    FatArrow,
    DotDot,
    DotDotEq,
    EqEq,
    NotEq,
    LtEq,
    GtEq,
    AndAnd,
    OrOr,
    PlusEq,
    MinusEq,
    StarEq,
    SlashEq,
    PercentEq,
    ShlEq,
    ShrEq,
    AmpEq,
    PipeEq,
    CaretEq,
    ColonColon,
    LParen,
    RParen,
    LBrace,
    RBrace,
    LBracket,
    RBracket,
    Comma,
    Dot,
    Colon,
    Semicolon,
    Question,
    Coalesce,
    Bang,
    Plus,
    Minus,
    Star,
    Slash,
    Percent,
    Eq,
    Lt,
    Gt,
    Shl,
    Shr,
    Amp,
    Pipe,
    Caret,
    Tilde,
    Dollar,
}

internal readonly record struct Token(
    TokenKind Kind,
    string Text,
    int Line,
    int Column,
    bool IsRaw = false,
    bool IsBytes = false)
{
    public bool IsKeyword(string keyword) =>
        Kind == TokenKind.Identifier && string.Equals(Text, keyword, StringComparison.Ordinal);
}

internal sealed class BloodSyntaxException : Exception
{
    public string FilePath { get; }
    public int LineNumber { get; }
    public int ColumnNumber { get; }

    public BloodSyntaxException(string filePath, int line, int column, string message)
        : base($"{filePath}:{line}:{column}: {message}")
    {
        FilePath = filePath;
        LineNumber = line;
        ColumnNumber = column;
    }
}

internal sealed class Lexer
{
    private readonly string _path;
    private readonly string _source;
    private int _position;
    private int _line = 1;
    private int _column = 1;

    public Lexer(string path, string source)
    {
        _path = path;
        _source = source;
    }

    public List<Token> Lex()
    {
        var tokens = new List<Token>();
        while (!AtEnd)
        {
            var ch = Peek();
            if (ch == ' ' || ch == '\t' || ch == '\r')
            {
                Advance();
                continue;
            }

            if (ch == '\n')
            {
                tokens.Add(new Token(TokenKind.Newline, "\n", _line, _column));
                Advance();
                continue;
            }

            if (ch == '/' && Peek(1) == '/')
            {
                while (!AtEnd && Peek() != '\n')
                {
                    Advance();
                }

                continue;
            }

            var line = _line;
            var column = _column;

            if (ch == 'r' && Peek(1) == '#' && IsIdentifierStart(Peek(2)))
            {
                Advance();
                Advance();
                tokens.Add(new Token(TokenKind.Identifier, ReadIdentifier(), line, column));
                continue;
            }

            if (ch == 'r' && Peek(1) == '#')
            {
                var hashCount = 1;
                while (Peek(1 + hashCount) == '#')
                {
                    hashCount++;
                }

                if (Peek(1 + hashCount) == '"')
                {
                    Advance();
                    for (var i = 0; i < hashCount; i++)
                    {
                        Advance();
                    }

                    tokens.Add(ReadHashRawString(line, column, hashCount));
                    continue;
                }
            }

            if (ch == 'r' && Peek(1) == '"')
            {
                Advance();
                tokens.Add(ReadString(line, column, raw: true, prefixLength: 1));
                continue;
            }

            if (ch == 'b' && Peek(1) == '"')
            {
                Advance();
                tokens.Add(ReadString(
                    line,
                    column,
                    raw: false,
                    prefixLength: 1,
                    allowInterpolation: false,
                    isBytes: true));
                continue;
            }

            if (IsIdentifierStart(ch))
            {
                tokens.Add(new Token(TokenKind.Identifier, ReadIdentifier(), line, column));
                continue;
            }

            if (char.IsDigit(ch))
            {
                tokens.Add(ReadNumber(line, column));
                continue;
            }

            if (ch == '"' && Peek(1) == '"' && Peek(2) == '"')
            {
                tokens.Add(ReadTripleString(line, column));
                continue;
            }

            if (ch == '"')
            {
                tokens.Add(ReadString(line, column, raw: false, prefixLength: 0));
                continue;
            }

            if (ch == '\'')
            {
                tokens.Add(ReadChar(line, column));
                continue;
            }

            tokens.Add(ReadSymbol(line, column));
        }

        tokens.Add(new Token(TokenKind.Eof, "", _line, _column));
        return tokens;
    }

    private bool AtEnd => _position >= _source.Length;

    private char Peek(int offset = 0)
    {
        var index = _position + offset;
        return index >= 0 && index < _source.Length ? _source[index] : '\0';
    }

    private char Advance()
    {
        if (AtEnd)
        {
            return '\0';
        }

        var ch = _source[_position++];
        if (ch == '\n')
        {
            _line++;
            _column = 1;
        }
        else
        {
            _column++;
        }

        return ch;
    }

    private static bool IsIdentifierStart(char ch) =>
        ch == '_' || char.IsLetter(ch);

    private static bool IsIdentifierPart(char ch) =>
        ch == '_' || char.IsLetterOrDigit(ch);

    private string ReadIdentifier()
    {
        var start = _position;
        while (IsIdentifierPart(Peek()))
        {
            Advance();
        }

        return _source[start.._position];
    }

    private Token ReadNumber(int line, int column)
    {
        var start = _position;
        var isFloat = false;

        if (Peek() == '0' && (Peek(1) == 'x' || Peek(1) == 'X' || Peek(1) == 'b' || Peek(1) == 'B'))
        {
            Advance();
            Advance();
            while (char.IsLetterOrDigit(Peek()) || Peek() == '_')
            {
                Advance();
            }

            return new Token(TokenKind.Int, _source[start.._position], line, column);
        }

        while (char.IsDigit(Peek()) || Peek() == '_')
        {
            Advance();
        }

        if (Peek() == '.' && Peek(1) != '.' && char.IsDigit(Peek(1)))
        {
            isFloat = true;
            Advance();
            while (char.IsDigit(Peek()) || Peek() == '_')
            {
                Advance();
            }
        }

        if ((Peek() == 'e' || Peek() == 'E') &&
            (char.IsDigit(Peek(1)) || Peek(1) == '+' || Peek(1) == '-'))
        {
            isFloat = true;
            Advance();
            if (Peek() == '+' || Peek() == '-')
            {
                Advance();
            }

            while (char.IsDigit(Peek()) || Peek() == '_')
            {
                Advance();
            }
        }

        var suffixStart = _position;
        while (char.IsLetterOrDigit(Peek()))
        {
            Advance();
        }

        var suffix = _source[suffixStart.._position];
        if (suffix is "f32" or "f64" or "f16")
        {
            isFloat = true;
        }

        return new Token(isFloat ? TokenKind.Float : TokenKind.Int, _source[start.._position], line, column);
    }

    private Token ReadString(
        int line,
        int column,
        bool raw,
        int prefixLength,
        bool allowInterpolation = true,
        bool isBytes = false)
    {
        // Opening quote.
        Advance();
        var start = _position;

        if (raw)
        {
            while (!AtEnd && Peek() != '"')
            {
                Advance();
            }
        }
        else
        {
            var escaped = false;
            while (!AtEnd)
            {
                var ch = Peek();
                if (allowInterpolation && !escaped && ch == '$' && Peek(1) == '$')
                {
                    Advance();
                    Advance();
                    continue;
                }

                if (allowInterpolation && !escaped && ch == '$' && Peek(1) == '{')
                {
                    SkipInterpolation();
                    continue;
                }

                if (!escaped && ch == '"')
                {
                    break;
                }

                Advance();
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
            }
        }

        var content = _source[start.._position];
        if (Peek() == '"')
        {
            Advance();
        }

        return new Token(TokenKind.String, content, line, column, raw, isBytes);
    }

    private Token ReadTripleString(int line, int column)
    {
        Advance();
        Advance();
        Advance();
        var start = _position;
        while (!AtEnd && !(Peek() == '"' && Peek(1) == '"' && Peek(2) == '"'))
        {
            Advance();
        }

        var content = _source[start.._position];
        if (!AtEnd)
        {
            Advance();
            Advance();
            Advance();
        }

        return new Token(TokenKind.String, content, line, column, true);
    }

    private void SkipInterpolation()
    {
        Advance();
        Advance();
        var depth = 1;
        while (!AtEnd && depth > 0)
        {
            var ch = Peek();
            if (ch == '"' || ch == '\'')
            {
                SkipQuotedLiteral(ch);
                continue;
            }

            if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
            }

            Advance();
        }
    }

    private void SkipQuotedLiteral(char quote)
    {
        Advance();
        var escaped = false;
        while (!AtEnd)
        {
            var ch = Peek();
            Advance();
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (ch == '\\')
            {
                escaped = true;
                continue;
            }

            if (ch == quote)
            {
                return;
            }
        }
    }

    private Token ReadChar(int line, int column)
    {
        Advance();
        var start = _position;
        var escaped = false;
        while (!AtEnd)
        {
            var ch = Peek();
            Advance();
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (ch == '\\')
            {
                escaped = true;
                continue;
            }

            if (ch == '\'')
            {
                break;
            }
        }

        var end = _position > start && _source[_position - 1] == '\''
            ? _position - 1
            : _position;
        return new Token(TokenKind.Char, _source[start..end], line, column);
    }

    private Token ReadHashRawString(int line, int column, int hashCount)
    {
        Advance();
        var start = _position;
        while (!AtEnd)
        {
            if (Peek() == '"')
            {
                var matches = true;
                for (var i = 1; i <= hashCount; i++)
                {
                    if (Peek(i) != '#')
                    {
                        matches = false;
                        break;
                    }
                }

                if (matches)
                {
                    var content = _source[start.._position];
                    for (var i = 0; i <= hashCount; i++)
                    {
                        Advance();
                    }

                    return new Token(TokenKind.String, content, line, column, true);
                }
            }

            Advance();
        }

        return new Token(TokenKind.String, _source[start.._position], line, column, true);
    }

    private Token ReadSymbol(int line, int column)
    {
        var ch = Advance();
        switch (ch)
        {
            case '@':
                return new Token(TokenKind.At, "@", line, column);
            case '$':
                return new Token(TokenKind.Dollar, "$", line, column);
            case '(':
                return new Token(TokenKind.LParen, "(", line, column);
            case ')':
                return new Token(TokenKind.RParen, ")", line, column);
            case '{':
                return new Token(TokenKind.LBrace, "{", line, column);
            case '}':
                return new Token(TokenKind.RBrace, "}", line, column);
            case '[':
                return new Token(TokenKind.LBracket, "[", line, column);
            case ']':
                return new Token(TokenKind.RBracket, "]", line, column);
            case ',':
                return new Token(TokenKind.Comma, ",", line, column);
            case ';':
                return new Token(TokenKind.Semicolon, ";", line, column);
            case ':':
                if (Peek() == ':')
                {
                    Advance();
                    return new Token(TokenKind.ColonColon, "::", line, column);
                }

                return new Token(TokenKind.Colon, ":", line, column);
            case '.':
                if (Peek() == '.')
                {
                    Advance();
                    if (Peek() == '=')
                    {
                        Advance();
                        return new Token(TokenKind.DotDotEq, "..=", line, column);
                    }

                    return new Token(TokenKind.DotDot, "..", line, column);
                }

                return new Token(TokenKind.Dot, ".", line, column);
            case '?':
                if (Peek() == '?')
                {
                    Advance();
                    return new Token(TokenKind.Coalesce, "??", line, column);
                }

                return new Token(TokenKind.Question, "?", line, column);
            case '!':
                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.NotEq, "!=", line, column);
                }

                return new Token(TokenKind.Bang, "!", line, column);
            case '=':
                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.EqEq, "==", line, column);
                }

                if (Peek() == '>')
                {
                    Advance();
                    return new Token(TokenKind.FatArrow, "=>", line, column);
                }

                return new Token(TokenKind.Eq, "=", line, column);
            case '<':
                if (Peek() == '<' && Peek(1) == '=')
                {
                    Advance();
                    Advance();
                    return new Token(TokenKind.ShlEq, "<<=", line, column);
                }

                if (Peek() == '<')
                {
                    Advance();
                    return new Token(TokenKind.Shl, "<<", line, column);
                }

                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.LtEq, "<=", line, column);
                }

                return new Token(TokenKind.Lt, "<", line, column);
            case '>':
                if (Peek() == '>' && Peek(1) == '=')
                {
                    Advance();
                    Advance();
                    return new Token(TokenKind.ShrEq, ">>=", line, column);
                }

                if (Peek() == '>')
                {
                    Advance();
                    return new Token(TokenKind.Shr, ">>", line, column);
                }

                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.GtEq, ">=", line, column);
                }

                return new Token(TokenKind.Gt, ">", line, column);
            case '+':
                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.PlusEq, "+=", line, column);
                }

                return new Token(TokenKind.Plus, "+", line, column);
            case '-':
                if (Peek() == '>')
                {
                    Advance();
                    return new Token(TokenKind.Arrow, "->", line, column);
                }

                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.MinusEq, "-=", line, column);
                }

                return new Token(TokenKind.Minus, "-", line, column);
            case '*':
                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.StarEq, "*=", line, column);
                }

                return new Token(TokenKind.Star, "*", line, column);
            case '/':
                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.SlashEq, "/=", line, column);
                }

                return new Token(TokenKind.Slash, "/", line, column);
            case '%':
                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.PercentEq, "%=", line, column);
                }

                return new Token(TokenKind.Percent, "%", line, column);
            case '&':
                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.AmpEq, "&=", line, column);
                }

                if (Peek() == '&')
                {
                    Advance();
                    return new Token(TokenKind.AndAnd, "&&", line, column);
                }

                return new Token(TokenKind.Amp, "&", line, column);
            case '|':
                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.PipeEq, "|=", line, column);
                }

                if (Peek() == '|')
                {
                    Advance();
                    return new Token(TokenKind.OrOr, "||", line, column);
                }

                return new Token(TokenKind.Pipe, "|", line, column);
            case '^':
                if (Peek() == '=')
                {
                    Advance();
                    return new Token(TokenKind.CaretEq, "^=", line, column);
                }

                return new Token(TokenKind.Caret, "^", line, column);
            case '~':
                return new Token(TokenKind.Tilde, "~", line, column);
            default:
                throw new BloodSyntaxException(_path, line, column, $"unexpected character '{ch}'");
        }
    }
}
