namespace Blood.Dotnet;

internal sealed class Parser
{
    private readonly string _path;
    private readonly List<Token> _tokens;
    private readonly HashSet<string> _declaredTypeNames = new(StringComparer.Ordinal);
    private int _position;
    private int _testNameCounter;
    private int _suppressTrailingClosure;
    private int _callArgumentDepth;
    private int _suppressLeadingDotChain;
    private int _matchArmBodyDepth;
    private readonly Stack<int> _armCallDepths = new();
    private readonly Stack<int> _headerNesting = new();

    public Parser(string path, List<Token> tokens, IEnumerable<string>? knownTypeNames = null)
    {
        _path = path;
        _tokens = tokens;
        if (knownTypeNames is not null)
        {
            foreach (var name in knownTypeNames)
            {
                _declaredTypeNames.Add(name);
            }
        }

        ScanDeclaredTypeNames();
    }

    private void ScanDeclaredTypeNames()
    {
        foreach (var name in CollectDeclaredTypeNames(_tokens))
        {
            _declaredTypeNames.Add(name);
        }
    }

    public static HashSet<string> CollectDeclaredTypeNames(IReadOnlyList<Token> tokens)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            if (!(tokens[i].IsKeyword("struct") || tokens[i].IsKeyword("enum"))
                || tokens[i + 1].Kind != TokenKind.Identifier)
            {
                continue;
            }

            var name = tokens[i + 1].Text;
            var index = i + 2;
            while (index + 1 < tokens.Count
                   && tokens[index].Kind == TokenKind.Dot
                   && tokens[index + 1].Kind == TokenKind.Identifier)
            {
                name += "." + tokens[index + 1].Text;
                index += 2;
            }

            names.Add(name);
            names.Add(name.Split('.').Last());
        }

        return names;
    }

    private Token Current => _tokens[Math.Min(_position, _tokens.Count - 1)];

    private Token Peek(int offset = 1) =>
        _tokens[Math.Min(_position + offset, _tokens.Count - 1)];

    private bool AtEnd => Current.Kind == TokenKind.Eof;

    private Token Advance()
    {
        var token = Current;
        if (!AtEnd)
        {
            _position++;
        }

        return token;
    }

    private bool Match(TokenKind kind)
    {
        if (Current.Kind != kind)
        {
            return false;
        }

        _position++;
        return true;
    }

    private bool MatchKeyword(string keyword)
    {
        if (!Current.IsKeyword(keyword))
        {
            return false;
        }

        _position++;
        return true;
    }

    private bool IsGenericClose() => Current.Kind is TokenKind.Gt or TokenKind.Shr;

    private bool MatchGenericClose()
    {
        if (Current.Kind == TokenKind.Shr)
        {
            _tokens[_position] = Current with { Kind = TokenKind.Gt, Text = ">" };
            return true;
        }

        return Match(TokenKind.Gt);
    }

    private void ExpectGenericClose()
    {
        if (!MatchGenericClose())
        {
            throw Error($"expected `>`, found `{Current.Text}`");
        }
    }

    private Token Expect(TokenKind kind, string what)
    {
        if (Current.Kind != kind)
        {
            throw Error($"expected {what}, found `{Current.Text}`");
        }

        return Advance();
    }

    private Token ExpectIdentifier(string what = "identifier")
    {
        if (Current.Kind != TokenKind.Identifier)
        {
            throw Error($"expected {what}, found `{Current.Text}`");
        }

        return Advance();
    }

    private Token ExpectMemberName(string what = "member name")
    {
        if (Current.Kind is TokenKind.Identifier or TokenKind.Int or TokenKind.Float)
        {
            return Advance();
        }

        throw Error($"expected {what}, found `{Current.Text}`");
    }

    private void ExpectKeyword(string keyword)
    {
        if (!MatchKeyword(keyword))
        {
            throw Error($"expected `{keyword}`");
        }
    }

    private BloodSyntaxException Error(string message) =>
        new(_path, Current.Line, Current.Column, message);

    private void SkipNewlines()
    {
        while (Current.Kind == TokenKind.Newline)
        {
            Advance();
        }
    }

    private void SkipSeparators()
    {
        while (Current.Kind is TokenKind.Newline or TokenKind.Semicolon or TokenKind.Comma)
        {
            Advance();
        }
    }

    public ProgramNode ParseProgram()
    {
        var items = new List<TopLevel>();
        var ns = "";
        SkipSeparators();

        while (!AtEnd)
        {
            if (MatchKeyword("namespace"))
            {
                var name = ParseDottedName();
                Match(TokenKind.Semicolon);
                if (Current.Kind == TokenKind.LBrace)
                {
                    Advance();
                    ParseNamespaceItems(name, items);
                    Expect(TokenKind.RBrace, "`}`");
                }
                else
                {
                    ns = name;
                }

                SkipSeparators();
                continue;
            }

            items.Add(ParseTopLevel(ns));
            SkipSeparators();
        }

        return new ProgramNode(_path, items);
    }

    private void ParseNamespaceItems(string ns, List<TopLevel> sink)
    {
        SkipSeparators();
        while (!AtEnd && Current.Kind != TokenKind.RBrace)
        {
            if (MatchKeyword("namespace"))
            {
                var nested = ns + "." + ParseDottedName();
                Match(TokenKind.Semicolon);
                ParseNamespaceItems(nested, sink);
                SkipSeparators();
                continue;
            }

            sink.Add(ParseTopLevel(ns));
            SkipSeparators();
        }
    }

    private TopLevel ParseTopLevel(string ns)
    {
        var attrs = ParseAttributes();
        var isPublic = true;
        while (Current.IsKeyword("pub") || Current.IsKeyword("priv"))
        {
            isPublic = MatchKeyword("pub");
            if (!isPublic)
            {
                ExpectKeyword("priv");
            }
        }

        if (Current.IsKeyword("linear") || Current.IsKeyword("shareable"))
        {
            Advance();
        }
        SkipNewlines();

        if (Current.IsKeyword("fn"))
        {
            Advance();
            return ParseFunction(ns, isPublic, attrs, isTest: false, testName: null);
        }

        if (Current.IsKeyword("test") || Current.IsKeyword("prop"))
        {
            Advance();
            var rawName = Current.Kind == TokenKind.String ? Advance().Text : "test";
            var testName = DecodeString(rawName, false);
            var testParameters = new List<ParameterNode>();
            if (Current.Kind == TokenKind.LParen)
            {
                testParameters = ParseParameters();
            }

            SkipNewlines();
            if (Current.Kind == TokenKind.LBrace)
            {
                var body = ParseBlock();
                return new FunctionDecl(
                    ns,
                    NextTestFunctionName(testName),
                    IsPublic: true,
                    attrs,
                    [],
                    testParameters,
                    null,
                    [],
                    body,
                    IsTest: true,
                    TestName: testName);
            }

            return ParseFunction(ns, isPublic: true, attrs, isTest: true, testName);
        }

        if (MatchKeyword("struct"))
        {
            return ParseStruct(ns, isPublic, attrs);
        }

        if (MatchKeyword("enum"))
        {
            return ParseEnum(ns, isPublic, attrs);
        }

        if (Current.IsKeyword("impl") && attrs.Any(a => a.Name == "derive"))
        {
            return SkipUnsupportedTopLevel();
        }

        if (Current.IsKeyword("impl"))
        {
            return ParseImpl(ns);
        }

        if (MatchKeyword("const"))
        {
            var name = ParseDottedName();
            TypeNode? type = null;
            if (Match(TokenKind.Colon))
            {
                type = ParseType();
            }

            Expect(TokenKind.Eq, "`=`");
            var value = ParseExpression();
            return new ConstDecl(ns, name, isPublic, attrs, type, value);
        }

        if (Current.IsKeyword("extern") || Current.IsKeyword("service") || Current.IsKeyword("layer")
            || Current.IsKeyword("trait") || Current.IsKeyword("type")
            || Current.IsKeyword("bundle"))
        {
            return SkipUnsupportedTopLevel();
        }

        throw Error($"unexpected top-level token `{Current.Text}`");
    }

    private ImplDecl ParseImpl(string ns)
    {
        ExpectKeyword("impl");
        var typeParameters = ParseGenericParameterNames();

        var traitName = ParseDottedName();
        if (Current.Kind == TokenKind.Lt)
        {
            SkipAngleBrackets();
        }

        ExpectKeyword("for");
        var targetType = ParseType();
        SkipNewlines();
        Expect(TokenKind.LBrace, "`{`");
        var methods = new List<FunctionDecl>();
        SkipSeparators();
        while (!AtEnd && Current.Kind != TokenKind.RBrace)
        {
            var attrs = ParseAttributes();
            while (Current.IsKeyword("pub") || Current.IsKeyword("priv"))
            {
                Advance();
            }

            SkipNewlines();
            if (!Current.IsKeyword("fn"))
            {
                throw Error($"expected `fn` in impl block, found `{Current.Text}`");
            }

            Advance();
            methods.Add(ParseFunction(ns, isPublic: true, attrs, isTest: false, testName: null));
            SkipSeparators();
        }

        Expect(TokenKind.RBrace, "`}`");
        return new ImplDecl(ns, traitName, typeParameters, targetType, methods);
    }

    private void SkipAngleBrackets()
    {
        var depth = 0;
        while (!AtEnd)
        {
            if (Current.Kind == TokenKind.Lt)
            {
                depth++;
            }
            else if (Current.Kind == TokenKind.Gt)
            {
                depth--;
            }
            else if (Current.Kind == TokenKind.Shr)
            {
                depth -= 2;
            }

            Advance();
            if (depth <= 0)
            {
                return;
            }
        }
    }

    private string NextTestFunctionName(string testName)
    {
        var fileStem = Path.GetFileNameWithoutExtension(_path);
        var filePart = new string(fileStem.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        var namePart = new string(testName.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        if (namePart.Length > 24)
        {
            namePart = namePart[..24];
        }

        return $"__test_{filePart}_{_testNameCounter++}_{namePart}";
    }

    private TopLevel SkipUnsupportedTopLevel()
    {
        var kind = Current.Text;
        var depth = 0;
        while (!AtEnd)
        {
            if (Current.Kind == TokenKind.LBrace)
            {
                SkipBalanced(TokenKind.LBrace, TokenKind.RBrace);
                var afterBlock = _position;
                SkipNewlines();
                var continues = Current.Kind == TokenKind.LBrace
                    || Current.IsKeyword("needs")
                    || Current.IsKeyword("from")
                    || Current.IsKeyword("fails")
                    || Current.IsKeyword("requires")
                    || Current.IsKeyword("ensures");
                _position = afterBlock;
                if (continues)
                {
                    continue;
                }

                break;
            }

            if (depth == 0 && Current.Kind == TokenKind.Newline)
            {
                var beforeNewline = _position;
                SkipNewlines();
                var continues = Current.Kind == TokenKind.LBrace
                    || Current.IsKeyword("needs")
                    || Current.IsKeyword("from")
                    || Current.IsKeyword("fails")
                    || Current.IsKeyword("requires")
                    || Current.IsKeyword("ensures");
                if (!continues)
                {
                    _position = beforeNewline;
                    break;
                }

                continue;
            }

            if (depth == 0 && Current.Kind == TokenKind.Semicolon)
            {
                break;
            }

            if (Current.Kind is TokenKind.LParen or TokenKind.LBracket or TokenKind.Lt)
            {
                depth++;
            }
            else if (Current.Kind is TokenKind.RParen or TokenKind.RBracket or TokenKind.Gt)
            {
                depth = Math.Max(0, depth - 1);
            }

            Advance();
        }

        return new IgnoredDecl(kind);
    }

    private List<AttributeNode> ParseAttributes()
    {
        var attrs = new List<AttributeNode>();
        while (true)
        {
            SkipNewlines();
            if (Current.Kind != TokenKind.At)
            {
                break;
            }

            Advance();
            var name = ParseDottedName();
            var raw = "";
            if (Match(TokenKind.LParen))
            {
                var depth = 1;
                var parts = new List<string>();
                while (!AtEnd && depth > 0)
                {
                    var token = Advance();
                    if (token.Kind == TokenKind.LParen)
                    {
                        depth++;
                    }
                    else if (token.Kind == TokenKind.RParen)
                    {
                        depth--;
                        if (depth == 0)
                        {
                            break;
                        }
                    }

                    parts.Add(token.Text);
                }

                raw = string.Join(" ", parts);
            }

            attrs.Add(new AttributeNode(name, raw));
        }

        return attrs;
    }

    private FunctionDecl ParseFunction(
        string ns,
        bool isPublic,
        List<AttributeNode> attrs,
        bool isTest,
        string? testName)
    {
        var name = ParseDottedName();

        var typeParameters = ParseGenericParameterNames();
        var parameters = ParseParameters();
        SkipNewlines();
        TypeNode? returnType = null;
        if (Match(TokenKind.Arrow))
        {
            returnType = ParseType();
        }

        var fails = new List<string>();
        while (true)
        {
            var clauseStart = _position;
            SkipNewlines();
            if (Current.IsKeyword("needs"))
            {
                Advance();
                SkipClauseBraces();
                continue;
            }

            if (Current.IsKeyword("fails"))
            {
                Advance();
                ParseFailsClause(fails);
                continue;
            }

            if (Current.IsKeyword("requires") || Current.IsKeyword("ensures"))
            {
                Advance();
                if (Current.Kind == TokenKind.LBrace)
                {
                    SkipBalanced(TokenKind.LBrace, TokenKind.RBrace);
                }
                else
                {
                    SkipContractClause();
                }

                continue;
            }

            if (Current.IsKeyword("from"))
            {
                Advance();
                if (Current.Kind == TokenKind.LBrace)
                {
                    SkipBalanced(TokenKind.LBrace, TokenKind.RBrace);
                }
                else
                {
                    ParseDottedName();
                }

                continue;
            }

            _position = clauseStart;
            break;
        }

        SkipNewlines();
        BlockStmt? body = null;
        if (Match(TokenKind.Eq))
        {
            SkipNewlines();
            var expression = ParseExpression();
            body = new BlockStmt([new ExprStmt(expression)]);
        }
        else if (Current.Kind == TokenKind.LBrace)
        {
            body = ParseBlock();
        }
        else if (Current.Kind is TokenKind.Semicolon or TokenKind.Newline or TokenKind.Eof)
        {
            Match(TokenKind.Semicolon);
        }
        else
        {
            throw Error($"expected function body, found `{Current.Text}`");
        }

        return new FunctionDecl(ns, name, isPublic, attrs, typeParameters, parameters, returnType, fails, body, isTest, testName);
    }

    private List<string> ParseGenericParameterNames()
    {
        var names = new List<string>();
        if (!Match(TokenKind.Lt))
        {
            return names;
        }

        while (!AtEnd && !IsGenericClose())
        {
            SkipNewlines();
            if (IsGenericClose())
            {
                break;
            }

            names.Add(ExpectIdentifier("type parameter").Text);
            if (Match(TokenKind.Colon))
            {
                do
                {
                    Match(TokenKind.Question);
                    ParseType();
                } while (Match(TokenKind.Plus));
            }

            if (!Match(TokenKind.Comma))
            {
                break;
            }

            SkipNewlines();
        }

        ExpectGenericClose();
        return names;
    }

    private List<ParameterNode> ParseParameters()
    {
        var parameters = new List<ParameterNode>();
        Expect(TokenKind.LParen, "`(`");
        SkipNewlines();
        while (!AtEnd && Current.Kind != TokenKind.RParen)
        {
            ParseAttributes();
            var isMut = MatchKeyword("mut");
            var isMove = !isMut && MatchKeyword("move");
            var name = ExpectIdentifier("parameter name").Text;
            TypeNode type;
            if (Match(TokenKind.Colon))
            {
                type = ParseType();
            }
            else
            {
                type = TypeNode.Named("i64");
            }

            Expr? defaultValue = null;
            if (Match(TokenKind.Eq))
            {
                defaultValue = ParseExpression();
            }

            parameters.Add(new ParameterNode(name, type, isMut, isMove, defaultValue));
            SkipNewlines();
            if (!Match(TokenKind.Comma))
            {
                break;
            }

            SkipNewlines();
        }

        Expect(TokenKind.RParen, "`)`");
        return parameters;
    }

    private void ParseFailsClause(List<string> fails)
    {
        if (Current.Kind != TokenKind.LBrace)
        {
            if (Current.Kind == TokenKind.Identifier)
            {
                fails.Add(ParseDottedName());
            }

            return;
        }

        Advance();
        while (!AtEnd && Current.Kind != TokenKind.RBrace)
        {
            if (Current.Kind == TokenKind.Identifier)
            {
                fails.Add(ParseDottedName());
            }
            else
            {
                Advance();
            }

            Match(TokenKind.Comma);
        }

        Expect(TokenKind.RBrace, "`}`");
    }

    private void SkipClauseBraces()
    {
        if (Current.Kind != TokenKind.LBrace)
        {
            return;
        }

        SkipBalanced(TokenKind.LBrace, TokenKind.RBrace);
    }

    private void SkipContractClause()
    {
        var depth = 0;
        while (!AtEnd)
        {
            if (depth == 0
                && (Current.Kind == TokenKind.LBrace
                    || Current.IsKeyword("ensures")
                    || Current.IsKeyword("fails")
                    || Current.IsKeyword("needs")))
            {
                return;
            }

            if (depth == 0 && Current.Kind == TokenKind.Semicolon)
            {
                return;
            }

            if (depth == 0 && Current.Kind == TokenKind.Newline)
            {
                var previous = _tokens[Math.Max(0, _position - 1)].Kind;
                var next = _position;
                while (next < _tokens.Count && _tokens[next].Kind == TokenKind.Newline)
                {
                    next++;
                }

                var nextKind = next < _tokens.Count ? _tokens[next].Kind : TokenKind.Eof;
                var continues = previous is TokenKind.AndAnd or TokenKind.OrOr or TokenKind.Plus or TokenKind.Minus
                        or TokenKind.Star or TokenKind.Slash or TokenKind.Percent or TokenKind.Pipe
                        or TokenKind.Amp or TokenKind.Caret or TokenKind.EqEq or TokenKind.NotEq
                        or TokenKind.Lt or TokenKind.Gt or TokenKind.LtEq or TokenKind.GtEq
                    || nextKind is TokenKind.AndAnd or TokenKind.OrOr;
                if (!continues)
                {
                    return;
                }

                _position = next;
                continue;
            }

            if (Current.Kind == TokenKind.LParen)
            {
                depth++;
            }
            else if (Current.Kind == TokenKind.RParen && depth > 0)
            {
                depth--;
            }

            Advance();
        }
    }

    private StructDecl ParseStruct(string ns, bool isPublic, List<AttributeNode> attrs)
    {
        var name = ParseDottedName();
        var typeParameters = ParseGenericParameterNames();
        var fields = ParseFields("}");
        Expect(TokenKind.RBrace, "`}`");
        return new StructDecl(ns, name, isPublic, attrs, typeParameters, fields);
    }

    private EnumDecl ParseEnum(string ns, bool isPublic, List<AttributeNode> attrs)
    {
        var name = ParseDottedName();
        var typeParameters = ParseGenericParameterNames();
        Expect(TokenKind.LBrace, "`{`");
        SkipSeparators();
        var variants = new List<VariantNode>();
        while (!AtEnd && Current.Kind != TokenKind.RBrace)
        {
            ParseAttributes();
            Match(TokenKind.Dot);
            var variantName = ExpectIdentifier("variant name").Text;
            var fields = new List<FieldNode>();
            if (Current.Kind == TokenKind.LBrace)
            {
                fields = ParseFields("}");
                Expect(TokenKind.RBrace, "`}`");
            }
            else if (Match(TokenKind.LParen))
            {
                var index = 0;
                while (!AtEnd && Current.Kind != TokenKind.RParen)
                {
                    fields.Add(new FieldNode($"_{index++}", ParseType()));
                    if (!Match(TokenKind.Comma))
                    {
                        break;
                    }
                }

                Expect(TokenKind.RParen, "`)`");
            }

            variants.Add(new VariantNode(variantName, fields));
            SkipSeparators();
        }

        Expect(TokenKind.RBrace, "`}`");
        return new EnumDecl(ns, name, isPublic, attrs, typeParameters, variants);
    }

    private List<FieldNode> ParseFields(string closing)
    {
        Expect(TokenKind.LBrace, "`{`");
        SkipSeparators();
        var fields = new List<FieldNode>();
        while (!AtEnd && Current.Kind != TokenKind.RBrace)
        {
            ParseAttributes();
            var isPublic = false;
            if ((Current.IsKeyword("pub") || Current.IsKeyword("priv"))
                && Peek(1).Kind == TokenKind.Identifier)
            {
                isPublic = MatchKeyword("pub");
                if (!isPublic)
                {
                    ExpectKeyword("priv");
                }
            }

            var name = ExpectIdentifier("field name").Text;
            Expect(TokenKind.Colon, "`:`");
            var type = ParseType();
            Expr? defaultValue = null;
            if (Match(TokenKind.Eq))
            {
                defaultValue = ParseExpression();
            }

            fields.Add(new FieldNode(name, type, isPublic, defaultValue));
            SkipSeparators();
        }

        return fields;
    }

    private TypeNode ParseType()
    {
        while (Current.IsKeyword("view") || Current.IsKeyword("own") || Current.Kind is TokenKind.Question)
        {
            Advance();
        }

        if (Current.IsKeyword("mut") || Current.IsKeyword("move"))
        {
            Advance();
        }

        if (Current.Kind is TokenKind.Int or TokenKind.String or TokenKind.Char)
        {
            var constant = Advance();
            return new TypeNode { Name = constant.Text, IsConstantArgument = true };
        }

        if (Current.IsKeyword("fn") && Peek(1).Kind == TokenKind.LParen)
        {
            Advance();
            var parameters = ParseFunctionTypeParameters();
            TypeNode? returnType = null;
            if (Match(TokenKind.Arrow))
            {
                returnType = ParseType();
            }

            SkipTypeClauses();
            return BuildFunctionType(parameters, returnType);
        }

        if (Match(TokenKind.OrOr))
        {
            TypeNode? returnType = null;
            if (Match(TokenKind.Arrow))
            {
                returnType = ParseType();
            }

            SkipTypeClauses();
            return BuildFunctionType([], returnType);
        }

        if (Match(TokenKind.Pipe))
        {
            var parameters = new List<TypeNode>();
            while (!AtEnd && Current.Kind != TokenKind.Pipe)
            {
                parameters.Add(ParseType());
                if (!Match(TokenKind.Comma))
                {
                    break;
                }
            }

            Expect(TokenKind.Pipe, "`|`");
            TypeNode? returnType = null;
            if (Match(TokenKind.Arrow))
            {
                returnType = ParseType();
            }

            SkipTypeClauses();
            return BuildFunctionType(parameters, returnType);
        }

        if (Match(TokenKind.LParen))
        {
            SkipNewlines();
            if (Match(TokenKind.RParen))
            {
                if (Match(TokenKind.Arrow))
                {
                    var returnType = ParseType();
                    SkipTypeClauses();
                    return BuildFunctionType([], returnType);
                }

                return new TypeNode { IsUnit = true };
            }

            var items = new List<TypeNode>();
            while (!AtEnd)
            {
                SkipNewlines();
                if (Current.Kind == TokenKind.RParen)
                {
                    break;
                }

                items.Add(ParseType());
                if (!Match(TokenKind.Comma))
                {
                    break;
                }
            }

            SkipNewlines();
            Expect(TokenKind.RParen, "`)`");
            if (Match(TokenKind.Arrow))
            {
                var returnType = ParseType();
                SkipTypeClauses();
                return BuildFunctionType(items, returnType);
            }

            if (items.Count == 1)
            {
                return items[0];
            }

            return new TypeNode { TupleItems = items };
        }

        if (Match(TokenKind.LBracket))
        {
            var element = ParseType();
            int? length = null;
            if (Match(TokenKind.Semicolon))
            {
                var countToken = Expect(TokenKind.Int, "array length");
                var digits = new string(countToken.Text.Where(ch => ch != '_').ToArray());
                if (!int.TryParse(digits, out var len))
                {
                    throw Error($"invalid array length `{countToken.Text}`");
                }

                length = len;
            }

            Expect(TokenKind.RBracket, "`]`");
            var arrayType = new TypeNode
            {
                IsSlice = length is null,
                ElementType = element,
                ArrayLength = length,
            };
            if (Match(TokenKind.Arrow))
            {
                var returnType = ParseType();
                SkipTypeClauses();
                return BuildFunctionType([arrayType], returnType);
            }

            return arrayType;
        }

        var name = ExpectIdentifier("type name").Text;
        while (Match(TokenKind.Dot))
        {
            name += "." + ExpectIdentifier("type name segment").Text;
        }

        var args = new List<TypeNode>();
        if (Match(TokenKind.Lt))
        {
            while (!AtEnd)
            {
                SkipNewlines();
                if (IsGenericClose())
                {
                    break;
                }

                args.Add(ParseType());
                SkipNewlines();
                if (!Match(TokenKind.Comma))
                {
                    break;
                }
            }

            SkipNewlines();
            ExpectGenericClose();
        }

        var named = TypeNode.Named(name, args);
        if (Match(TokenKind.Arrow))
        {
            var returnType = ParseType();
            SkipTypeClauses();
            return BuildFunctionType([named], returnType);
        }

        return named;
    }

    private List<TypeNode> ParseFunctionTypeParameters()
    {
        var parameters = new List<TypeNode>();
        Expect(TokenKind.LParen, "`(`");
        SkipNewlines();
        while (!AtEnd && Current.Kind != TokenKind.RParen)
        {
            parameters.Add(ParseType());
            SkipNewlines();
            if (!Match(TokenKind.Comma))
            {
                break;
            }

            SkipNewlines();
        }

        Expect(TokenKind.RParen, "`)`");
        return parameters;
    }

    private void SkipTypeClauses()
    {
        while (true)
        {
            if (Current.IsKeyword("fails"))
            {
                Advance();
                if (Current.Kind == TokenKind.LBrace)
                {
                    SkipBalanced(TokenKind.LBrace, TokenKind.RBrace);
                }
                else
                {
                    ParseType();
                }

                continue;
            }

            if (Current.IsKeyword("from"))
            {
                Advance();
                if (Current.Kind == TokenKind.LBrace)
                {
                    SkipBalanced(TokenKind.LBrace, TokenKind.RBrace);
                }
                else
                {
                    while (!AtEnd && Current.Kind is TokenKind.Identifier or TokenKind.Dot)
                    {
                        Advance();
                    }
                }

                continue;
            }

            break;
        }
    }

    private static TypeNode BuildFunctionType(List<TypeNode> parameters, TypeNode? returnType) =>
        new()
        {
            IsFunctionType = true,
            FunctionParameters = parameters,
            FunctionReturnType = returnType ?? new TypeNode { IsUnit = true },
        };

    private BlockStmt ParseBlock()
    {
        Expect(TokenKind.LBrace, "`{`");
        var statements = new List<Stmt>();
        SkipSeparators();
        while (!AtEnd && Current.Kind != TokenKind.RBrace)
        {
            statements.Add(ParseStmt());
            SkipSeparators();
        }

        Expect(TokenKind.RBrace, "`}`");
        return new BlockStmt(statements);
    }

    private Stmt ParseStmt()
    {
        ParseAttributes();
        SkipNewlines();

        if (MatchKeyword("let"))
        {
            var isMut = MatchKeyword("mut");
            if (!isMut && MatchKeyword("assert"))
            {
                var assertPattern = ParsePattern();
                if (Match(TokenKind.Colon))
                {
                    ParseType();
                }

                Expect(TokenKind.Eq, "`=`");
                var assertValue = ParseExpression();
                var failed = new BlockStmt([
                    new AssertStmt(new LiteralExpr(false, "false", TokenKind.Identifier)),
                ]);
                return new LetPatternStmt(assertPattern, assertValue, failed);
            }

            if (!isMut && IsLetPatternStart())
            {
                var pattern = ParsePattern();
                TypeNode? patternType = null;
                if (Match(TokenKind.Colon))
                {
                    SkipNewlines();
                    patternType = ParseType();
                }

                Expect(TokenKind.Eq, "`=`");
                var patternValue = ParseExpression();
                SkipNewlines();
                BlockStmt? elseBlock = null;
                if (MatchKeyword("else"))
                {
                    SkipNewlines();
                    elseBlock = ParseBlock();
                }

                return new LetPatternStmt(pattern, patternValue, elseBlock ?? new BlockStmt([]), patternType);
            }

            var name = ExpectIdentifier("binding name").Text;
            TypeNode? type = null;
            if (Match(TokenKind.Colon))
            {
                SkipNewlines();
                type = ParseType();
            }

            Expect(TokenKind.Eq, "`=`");
            var value = ParseExpression();
            return new LetStmt(name, type, value, isMut);
        }

        if (MatchKeyword("return"))
        {
            if (AtStatementBoundary())
            {
                return new ReturnStmt(null);
            }

            return new ReturnStmt(ParseExpression());
        }

        if (MatchKeyword("break"))
        {
            if (AtStatementBoundary())
            {
                return new BreakStmt();
            }

            return new BreakStmt(ParseExpression());
        }

        if (MatchKeyword("continue"))
        {
            if (!Match(TokenKind.LParen))
            {
                return new ContinueStmt();
            }

            var values = new List<Expr>();
            SkipNewlines();
            while (!AtEnd && Current.Kind != TokenKind.RParen)
            {
                values.Add(ParseExpression());
                SkipNewlines();
                if (!Match(TokenKind.Comma))
                {
                    break;
                }

                SkipNewlines();
            }

            Expect(TokenKind.RParen, "`)`");
            return new ContinueStmt(values);
        }

        if (MatchKeyword("while"))
        {
            _suppressTrailingClosure++;
            _headerNesting.Push(_callArgumentDepth);
            Expr condition;
            try
            {
                condition = ParseExpression();
            }
            finally
            {
                _suppressTrailingClosure--;
                _headerNesting.Pop();
            }
            SkipNewlines();
            return new WhileStmt(condition, ParseBlock());
        }

        if (MatchKeyword("loop"))
        {
            var bindings = ParseLoopBindings();
            SkipNewlines();
            return new ExprStmt(new LoopExpr(ParseBlock(), bindings));
        }

        if (MatchKeyword("for"))
        {
            MatchKeyword("mut");
            string binding;
            PatternNode? pattern = null;
            if (Current.Kind == TokenKind.LParen || Current.Kind == TokenKind.Dot)
            {
                pattern = ParsePattern();
                binding = "";
            }
            else
            {
                binding = ExpectIdentifier("loop binding").Text;
            }

            TypeNode? bindingType = null;
            if (Match(TokenKind.Colon))
            {
                bindingType = ParseType();
            }

            ExpectKeyword("in");
            _suppressTrailingClosure++;
            _headerNesting.Push(_callArgumentDepth);
            Expr iterable;
            try
            {
                iterable = ParseExpression();
            }
            finally
            {
                _suppressTrailingClosure--;
                _headerNesting.Pop();
            }
            SkipNewlines();
            return new ForStmt(binding, iterable, ParseBlock(), bindingType, pattern);
        }

        if (MatchKeyword("assert"))
        {
            return new AssertStmt(ParseExpression());
        }

        if (MatchKeyword("fail"))
        {
            return new FailStmt(ParseExpression());
        }

        if (MatchKeyword("defer"))
        {
            if (Current.Kind == TokenKind.LBrace)
            {
                return new DeferStmt(ParseBlock());
            }

            return new DeferStmt(ParseStmt());
        }

        if (MatchKeyword("errdefer"))
        {
            if (Current.Kind == TokenKind.LBrace)
            {
                return new DeferStmt(ParseBlock(), ErrorOnly: true);
            }

            return new DeferStmt(ParseStmt(), ErrorOnly: true);
        }

        if (Current.IsKeyword("try"))
        {
            return new ExprStmt(ParseTry());
        }

        if (Current.Kind == TokenKind.LBrace)
        {
            return ParseBlock();
        }

        var valueExpr = ParseExpression();
        return new ExprStmt(valueExpr);
    }

    private bool IsLetPatternStart()
    {
        if (Current.Kind is TokenKind.Dot or TokenKind.LParen)
        {
            return true;
        }

        if (Current.Kind != TokenKind.Identifier)
        {
            return false;
        }

        return Peek(1).Kind is TokenKind.LParen or TokenKind.LBrace or TokenKind.Dot;
    }

    private List<LoopBinding>? ParseLoopBindings()
    {
        if (!Match(TokenKind.LParen))
        {
            return null;
        }

        var bindings = new List<LoopBinding>();
        SkipNewlines();
        while (!AtEnd && Current.Kind != TokenKind.RParen)
        {
            var name = ExpectIdentifier("loop binding").Text;
            TypeNode? type = null;
            if (Match(TokenKind.Colon))
            {
                type = ParseType();
            }

            Expect(TokenKind.Eq, "`=`");
            var init = ParseExpression();
            bindings.Add(new LoopBinding(name, type, init));
            SkipNewlines();
            if (!Match(TokenKind.Comma))
            {
                break;
            }

            SkipNewlines();
        }

        Expect(TokenKind.RParen, "`)`");
        return bindings;
    }

    private bool AtStatementBoundary() =>
        Current.Kind is TokenKind.Newline or TokenKind.Semicolon or TokenKind.Comma
            or TokenKind.RBrace or TokenKind.Eof;

    private ProvideExpr ParseProvide()
    {
        ExpectKeyword("provide");
        Expect(TokenKind.LBrace, "`{`");
        var services = new List<string>();
        SkipNewlines();
        while (!AtEnd && Current.Kind != TokenKind.RBrace)
        {
            if (Current.Kind == TokenKind.Identifier)
            {
                services.Add(ParseDottedName());
                if (Current.Kind == TokenKind.LParen)
                {
                    SkipBalanced(TokenKind.LParen, TokenKind.RParen);
                }
            }
            else
            {
                Advance();
            }

            SkipSeparators();
        }

        Expect(TokenKind.RBrace, "`}`");
        SkipNewlines();
        var body = ParseBlock();
        return new ProvideExpr(services, body);
    }

    private Expr ParseTry()
    {
        ExpectKeyword("try");
        if (Current.Kind != TokenKind.LBrace)
        {
            return new TryValueExpr(ParseExpression());
        }

        var body = ParseBlock();
        BlockStmt? catchBlock = null;
        string? catchName = null;
        BlockStmt? finallyBlock = null;
        List<MatchArm>? catchArms = null;
        SkipNewlines();
        if (MatchKeyword("catch"))
        {
            SkipNewlines();
            if (Current.Kind == TokenKind.LBrace && LooksLikeClosureBrace())
            {
                catchArms = ParseCatchArms();
            }
            else
            {
                if (Current.Kind == TokenKind.Identifier)
                {
                    catchName = ParseDottedName();
                }

                SkipNewlines();
                catchBlock = ParseCatchBody();
            }
        }

        var beforeFinally = _position;
        SkipNewlines();
        if (MatchKeyword("finally"))
        {
            SkipNewlines();
            finallyBlock = ParseBlock();
        }
        else
        {
            _position = beforeFinally;
        }

        if (catchBlock is null && catchName is null && catchArms is null && finallyBlock is null)
        {
            return new TryValueExpr(new BlockExpr(body));
        }

        return new TryExpr(body, catchBlock, catchName, finallyBlock, catchArms);
    }

    private List<MatchArm> ParseCatchArms()
    {
        Expect(TokenKind.LBrace, "`{`");
        var arms = new List<MatchArm>();
        SkipSeparators();
        while (!AtEnd && Current.Kind != TokenKind.RBrace)
        {
            var pattern = ParsePattern();
            SkipNewlines();
            Expr? guard = null;
            if (MatchKeyword("if"))
            {
                guard = ParseExpression();
            }

            Expect(TokenKind.FatArrow, "`=>`");
            _matchArmBodyDepth++;
            _armCallDepths.Push(_callArgumentDepth);
            Expr body;
            try
            {
                body = ParseArmBody();
            }
            finally
            {
                _matchArmBodyDepth--;
                _armCallDepths.Pop();
            }

            arms.Add(new MatchArm(pattern, body, guard));
            SkipSeparators();
        }

        Expect(TokenKind.RBrace, "`}`");
        return arms;
    }

    private BlockStmt ParseCatchBody()
    {
        if (Current.Kind != TokenKind.LBrace)
        {
            return new BlockStmt([]);
        }

        return ParseBlock();
    }

    private Expr ParseExpression(int minPrecedence = 0, bool stopAtIs = false)
    {
        var left = ParsePrefix();

        while (true)
        {
            if (Current.Kind == TokenKind.Newline)
            {
                var beforeNewline = _position;
                SkipNewlines();
                var dottedChain = DotStartsMethodChain();
                var chainedMember = Current.Kind == TokenKind.Dot
                    && dottedChain
                    && !DotStartsStructLiteral();

                if (Current.Kind == TokenKind.Dot && !chainedMember)
                {
                    _position = beforeNewline;
                    break;
                }

                if (GetBinaryPrecedence(Current) < minPrecedence && !chainedMember)
                {
                    _position = beforeNewline;
                    break;
                }
            }

            if (stopAtIs && Current.IsKeyword("is"))
            {
                break;
            }

            if (Current.IsKeyword("catch"))
            {
                Advance();
                SkipNewlines();
                left = new CatchExpr(left, ParseCatchArms());
                continue;
            }

            if (TryParsePostfix(ref left))
            {
                continue;
            }

            var precedence = GetBinaryPrecedence(Current);
            if (precedence < minPrecedence)
            {
                break;
            }

            if (Current.IsKeyword("as"))
            {
                Advance();
                var type = ParseType();
                left = new CastExpr(left, type);
                continue;
            }

            if (Current.IsKeyword("is"))
            {
                Advance();
                left = new IsPatternExpr(left, ParsePattern(conditionContext: _suppressTrailingClosure > 0));
                continue;
            }

            var op = Advance().Text;
            var rightAssociative = precedence is 1 or 2;
            Expr? right = op is ".." or "..=" && AtRangeEnd()
                ? null
                : ParseExpression(rightAssociative ? precedence : precedence + 1);
            if (op is "=" or "+=" or "-=" or "*=" or "/=" or "%=" or "<<=" or ">>=" or "&=" or "|=" or "^=")
            {
                left = new AssignExpr(op, left, right!);
            }
            else if (op is ".." or "..=")
            {
                left = new RangeExpr(left, right, op == "..=");
            }
            else
            {
                left = new BinaryExpr(op, left, right!);
            }
        }

        return left;
    }

    private Expr ParsePrefix()
    {
        SkipNewlines();
        var token = Current;

        if (token.Kind is TokenKind.DotDot or TokenKind.DotDotEq)
        {
            Advance();
            var end = AtRangeEnd() ? null : ParseExpression(RangePrecedence + 1);
            return new RangeExpr(null, end, token.Kind == TokenKind.DotDotEq);
        }

        if (token.Kind == TokenKind.At)
        {
            Advance();
            var intrinsicName = ParseDottedName();
            var rawArguments = "";
            if (Match(TokenKind.LParen))
            {
                var depth = 1;
                var parts = new List<string>();
                while (!AtEnd && depth > 0)
                {
                    var part = Advance();
                    if (part.Kind == TokenKind.LParen)
                    {
                        depth++;
                    }
                    else if (part.Kind == TokenKind.RParen)
                    {
                        depth--;
                        if (depth == 0)
                        {
                            break;
                        }
                    }

                    parts.Add(part.Text);
                }

                rawArguments = string.Join(" ", parts);
            }

            return new IntrinsicExpr(intrinsicName, rawArguments);
        }

        if (token.Kind == TokenKind.Int)
        {
            Advance();
            return new LiteralExpr(null, token.Text, TokenKind.Int);
        }

        if (token.Kind == TokenKind.Float)
        {
            Advance();
            return new LiteralExpr(null, token.Text, TokenKind.Float);
        }

        if (token.Kind == TokenKind.String)
        {
            Advance();
            return new StringExpr(token.Text, token.IsRaw, token.IsBytes);
        }

        if (token.Kind == TokenKind.Char)
        {
            Advance();
            return new LiteralExpr(DecodeString(token.Text, false), token.Text, TokenKind.Char);
        }

        if (token.IsKeyword("true") || token.IsKeyword("false"))
        {
            Advance();
            return new LiteralExpr(token.IsKeyword("true"), token.Text, TokenKind.Identifier);
        }

        if (MatchKeyword("if"))
        {
            return ParseIf();
        }

        if (MatchKeyword("loop"))
        {
            var bindings = ParseLoopBindings();
            SkipNewlines();
            return new LoopExpr(ParseBlock(), bindings);
        }

        if (MatchKeyword("match"))
        {
            return ParseMatch();
        }

        if (MatchKeyword("for"))
        {
            return ParseForExpr();
        }

        if (Current.IsKeyword("provide"))
        {
            return ParseProvide();
        }

        if (Current.IsKeyword("try"))
        {
            var expr = ParseTry();
            return expr;
        }

        if (Current.IsKeyword("fail") && CanStartExpression(Peek(1)))
        {
            Advance();
            return new CallExpr(new IdentifierExpr("__fail"), [], [ParseExpression()]);
        }

        if (MatchKeyword("return"))
        {
            var hasValue = CanStartExpression(Current)
                || Current.IsKeyword("true")
                || Current.IsKeyword("false");
            return new ReturnExpr(hasValue ? ParseExpression() : null);
        }

        if (MatchKeyword("assert"))
        {
            return new AssertExpr(ParseExpression());
        }

        if (_suppressTrailingClosure == 0
            && (Current.IsKeyword("quote") || Current.IsKeyword("scope") || Current.IsKeyword("fork"))
            && Peek(1).Kind == TokenKind.LBrace)
        {
            var kind = Advance().Text;
            SkipBalanced(TokenKind.LBrace, TokenKind.RBrace);
            return new IntrinsicExpr(kind, "");
        }

        if (Match(TokenKind.LParen))
        {
            _callArgumentDepth++;
            SkipNewlines();
            if (Match(TokenKind.RParen))
            {
                _callArgumentDepth--;
                return new TupleExpr([]);
            }

            var first = ParseExpression();
            if (Match(TokenKind.Comma))
            {
                var items = new List<Expr> { first };
                SkipNewlines();
                while (!AtEnd && Current.Kind != TokenKind.RParen)
                {
                    items.Add(ParseExpression());
                    SkipNewlines();
                    if (!Match(TokenKind.Comma))
                    {
                        break;
                    }

                    SkipNewlines();
                }

                Expect(TokenKind.RParen, "`)`");
                _callArgumentDepth--;
                return new TupleExpr(items);
            }

            SkipNewlines();
            Expect(TokenKind.RParen, "`)`");
            _callArgumentDepth--;
            return first;
        }

        if (Match(TokenKind.LBracket))
        {
            _callArgumentDepth++;
            SkipNewlines();
            var elements = new List<Expr>();
            if (!Match(TokenKind.RBracket))
            {
                var first = ParseArrayElementExpression();
                var afterFirst = _position;
                SkipNewlines();
                var hasComprehension = Current.IsKeyword("for");
                var hasRepeatCount = Current.Kind == TokenKind.Semicolon;
                _position = afterFirst;

                if (hasComprehension)
                {
                    SkipNewlines();
                    ExpectKeyword("for");
                    string binding;
                    PatternNode? pattern = null;
                    if (Current.Kind is TokenKind.LParen or TokenKind.Dot)
                    {
                        pattern = ParsePattern();
                        binding = "";
                    }
                    else
                    {
                        binding = ExpectIdentifier("comprehension binding").Text;
                    }

                    TypeNode? bindingType = null;
                    if (Match(TokenKind.Colon))
                    {
                        bindingType = ParseType();
                    }

                    ExpectKeyword("in");
                    var iterable = ParseExpression();
                    SkipNewlines();
                    Expr? filter = null;
                    if (MatchKeyword("if"))
                    {
                        filter = ParseExpression();
                        SkipNewlines();
                    }

                    Expect(TokenKind.RBracket, "`]`");
                    _callArgumentDepth--;
                    return new ComprehensionExpr(first, binding, iterable, bindingType, filter, pattern);
                }

                if (hasRepeatCount)
                {
                    SkipNewlines();
                    Expect(TokenKind.Semicolon, "`;`");
                    var count = ParseExpression();
                    SkipNewlines();
                    Expect(TokenKind.RBracket, "`]`");
                    _callArgumentDepth--;
                    return new ArrayExpr([first], count);
                }

                elements.Add(first);
                while (true)
                {
                    var separated = false;
                    if (Match(TokenKind.Comma))
                    {
                        separated = true;
                    }
                    else if (Current.Kind == TokenKind.Newline)
                    {
                        separated = true;
                    }

                    if (!separated)
                    {
                        break;
                    }

                    SkipNewlines();
                    if (Current.Kind == TokenKind.RBracket)
                    {
                        break;
                    }

                    elements.Add(ParseArrayElementExpression());
                }

                Expect(TokenKind.RBracket, "`]`");
            }

            _callArgumentDepth--;
            return new ArrayExpr(elements);
        }

        if (Match(TokenKind.LBrace))
        {
            _position--;
            if (LooksLikeClosureBrace())
            {
                return ParseBraceClosure();
            }

            return new BlockExpr(ParseBlock());
        }

        if (Match(TokenKind.OrOr))
        {
            TypeNode? returnType = null;
            if (Match(TokenKind.Arrow))
            {
                returnType = ParseType();
            }

            return ParsePipeClosure([], returnType);
        }

        if (Match(TokenKind.Pipe))
        {
            return ParsePipeClosureAfterPipe();
        }

        if (Match(TokenKind.Dot))
        {
            if (Current.Kind == TokenKind.LBrace)
            {
                return TryParseStructLiteral(new IdentifierExpr(""))
                    ?? throw Error("expected anonymous record fields");
            }

            var variant = "." + ExpectIdentifier("variant name").Text;
            while (Match(TokenKind.Dot))
            {
                variant += "." + ExpectIdentifier("name").Text;
            }

            return TryParseStructLiteral(new IdentifierExpr(variant)) ?? new IdentifierExpr(variant);
        }

        if ((Current.IsKeyword("mut") || Current.IsKeyword("move") || Current.IsKeyword("own")
                || (Current.IsKeyword("view")
                    && Peek(1).Kind is not (TokenKind.LBracket or TokenKind.LParen or TokenKind.Dot)))
            && Peek(1).Kind != TokenKind.Dot
            && CanStartExpression(Peek(1)))
        {
            Advance();
            return ParseExpression(MultiplicativePrecedence);
        }

        if (Current.Kind == TokenKind.Identifier)
        {
            var name = ParseDottedName();
            if (Current.Kind == TokenKind.String)
            {
                var literal = Advance();
                return new TaggedStringExpr(
                    name,
                    new StringExpr(literal.Text, literal.IsRaw, literal.IsBytes));
            }

            var expr = new IdentifierExpr(name);
            if (Current.Kind == TokenKind.LBrace && LooksLikeClosureBrace())
            {
                return expr;
            }

            return TryParseStructLiteral(expr) ?? expr;
        }

        if (Current.Kind is TokenKind.Minus or TokenKind.Plus or TokenKind.Bang or TokenKind.Tilde)
        {
            var op = Advance().Text;
            return new UnaryExpr(op, ParseExpression(MultiplicativePrecedence));
        }

        if (Current.Kind is TokenKind.Star or TokenKind.Amp)
        {
            Advance();
            return ParseExpression(MultiplicativePrecedence);
        }

        throw Error($"unexpected token `{Current.Text}` in expression");
    }

    private bool LooksLikeClosureBrace()
    {
        if (Current.Kind != TokenKind.LBrace)
        {
            return false;
        }

        var depth = 0;
        for (var index = _position; index < _tokens.Count; index++)
        {
            var kind = _tokens[index].Kind;
            if (kind == TokenKind.LBrace)
            {
                depth++;
            }
            else if (kind == TokenKind.RBrace)
            {
                depth--;
                if (depth == 0)
                {
                    return false;
                }
            }
            else if (kind == TokenKind.FatArrow && depth == 1)
            {
                return true;
            }
        }

        return false;
    }

    private ClosureExpr ParseBraceClosure()
    {
        Expect(TokenKind.LBrace, "`{`");
        SkipNewlines();
        var parameters = new List<ClosureParam>();
        TypeNode? returnType = null;
        if (!Match(TokenKind.FatArrow))
        {
            if (Match(TokenKind.LParen))
            {
                SkipNewlines();
                while (!AtEnd && Current.Kind != TokenKind.RParen)
                {
                    parameters.Add(ParseClosureParameter());
                    SkipNewlines();
                    if (!Match(TokenKind.Comma))
                    {
                        break;
                    }

                    SkipNewlines();
                }

                Expect(TokenKind.RParen, "`)`");
                if (Match(TokenKind.Arrow))
                {
                    returnType = ParseType();
                }
            }
            else
            {
                while (!AtEnd && Current.Kind != TokenKind.FatArrow)
                {
                    parameters.Add(ParseClosureParameter());
                    if (!Match(TokenKind.Comma))
                    {
                        break;
                    }

                    SkipNewlines();
                }
            }

            Expect(TokenKind.FatArrow, "`=>`");
        }

        var hadBodyNewline = Current.Kind == TokenKind.Newline;
        SkipNewlines();
        if (Current.Kind == TokenKind.RBrace)
        {
            Advance();
            return new ClosureExpr(parameters, new BlockExpr(new BlockStmt([])), returnType);
        }

        Expr body;
        if (Current.Kind == TokenKind.LBrace)
        {
            body = new BlockExpr(ParseBlock());
            SkipNewlines();
            Expect(TokenKind.RBrace, "`}`");
        }
        else if (hadBodyNewline || parameters.Count == 0 || IsStatementKeyword(Current.Text)
                 || ClosureBodyHasStatementSeparator())
        {
            var statements = new List<Stmt>();
            while (!AtEnd && Current.Kind != TokenKind.RBrace)
            {
                statements.Add(ParseStmt());
                SkipSeparators();
            }

            Expect(TokenKind.RBrace, "`}`");
            body = new BlockExpr(new BlockStmt(statements));
        }
        else
        {
            body = ParseExpression();
            SkipNewlines();
            Expect(TokenKind.RBrace, "`}`");
        }

        return new ClosureExpr(parameters, body, returnType);
    }

    private ClosureExpr ParsePipeClosure(List<ClosureParam> parameters, TypeNode? returnType)
    {
        SkipNewlines();
        var body = Current.Kind == TokenKind.LBrace
            ? new BlockExpr(ParseBlock())
            : ParseExpression();
        return new ClosureExpr(parameters, body, returnType);
    }

    private ClosureExpr ParsePipeClosureAfterPipe()
    {
        var parameters = new List<ClosureParam>();
        SkipNewlines();
        while (!AtEnd && Current.Kind != TokenKind.Pipe)
        {
            parameters.Add(ParseClosureParameter());
            if (!Match(TokenKind.Comma))
            {
                break;
            }

            SkipNewlines();
        }

        Expect(TokenKind.Pipe, "`|`");
        TypeNode? returnType = null;
        if (Match(TokenKind.Arrow))
        {
            returnType = ParseType();
        }

        return ParsePipeClosure(parameters, returnType);
    }

    private bool LooksLikePipeClosure()
    {
        var depth = 0;
        var sawParameter = false;
        for (var index = _position + 1; index < _tokens.Count; index++)
        {
            var kind = _tokens[index].Kind;
            if (depth == 0 && kind == TokenKind.Pipe)
            {
                if (!sawParameter)
                {
                    return false;
                }

                var next = index + 1;
                while (next < _tokens.Count && _tokens[next].Kind == TokenKind.Newline)
                {
                    next++;
                }

                return next < _tokens.Count
                    && _tokens[next].Kind is TokenKind.Arrow or TokenKind.FatArrow or TokenKind.LBrace;
            }

            if (depth == 0 && kind is TokenKind.Newline or TokenKind.Semicolon
                or TokenKind.FatArrow or TokenKind.Eof)
            {
                return false;
            }

            if (kind is TokenKind.LParen or TokenKind.LBracket or TokenKind.LBrace or TokenKind.Lt)
            {
                depth++;
            }
            else if (kind is TokenKind.RParen or TokenKind.RBracket or TokenKind.RBrace or TokenKind.Gt)
            {
                depth = Math.Max(0, depth - 1);
            }
            else
            {
                sawParameter = true;
            }
        }

        return false;
    }

    private ClosureExpr ParseTrailingBlockClosure()
    {
        Expect(TokenKind.LBrace, "`{`");
        var statements = new List<Stmt>();
        SkipSeparators();
        while (!AtEnd && Current.Kind != TokenKind.RBrace)
        {
            statements.Add(ParseStmt());
            SkipSeparators();
        }

        Expect(TokenKind.RBrace, "`}`");
        return new ClosureExpr([], new BlockExpr(new BlockStmt(statements)));
    }

    private ClosureParam ParseClosureParameter()
    {
        while ((Current.IsKeyword("mut") || Current.IsKeyword("move")
                || Current.IsKeyword("view") || Current.IsKeyword("own"))
               && Peek(1).Kind == TokenKind.Identifier)
        {
            Advance();
        }

        var name = ExpectIdentifier("closure parameter").Text;
        TypeNode? type = null;
        if (Match(TokenKind.Colon))
        {
            type = ParseType();
        }

        return new ClosureParam(name, type);
    }

    private bool TryParsePostfix(ref Expr left)
    {
        if ((_suppressTrailingClosure == 0 || IsInsideNestedExpression())
            && Current.Kind == TokenKind.LBrace
            && (LooksLikeClosureBrace() || left is CallExpr))
        {
            var closure = LooksLikeClosureBrace() ? ParseBraceClosure() : ParseTrailingBlockClosure();
            left = left is CallExpr call
                ? call with { Arguments = [.. call.Arguments, closure] }
                : new CallExpr(left, [], [closure]);
            return true;
        }

        if (left is CallExpr callExpr && Current.Kind == TokenKind.Pipe && LooksLikePipeClosure())
        {
            Expect(TokenKind.Pipe, "`|`");
            var closure = ParsePipeClosureAfterPipe();
            left = callExpr with { Arguments = [.. callExpr.Arguments, closure] };
            return true;
        }

        var typeArgs = new List<TypeNode>();
        if (Current.Kind == TokenKind.Lt && TryParseCallTypeArguments(out var parsedTypeArgs))
        {
            typeArgs = parsedTypeArgs;
        }

        if (Current.Kind == TokenKind.LParen)
        {
            var args = ParseCallArguments();
            left = new CallExpr(left, typeArgs, args);
            return true;
        }

        if (typeArgs.Count > 0)
        {
            if (Current.Kind == TokenKind.LBrace && left is IdentifierExpr genericStruct)
            {
                if (LooksLikeClosureBrace())
                {
                    left = new CallExpr(left, typeArgs, [ParseBraceClosure()]);
                    return true;
                }

                var parsed = TryParseStructLiteral(genericStruct, typeArgs);
                if (parsed is null)
                {
                    throw Error("expected struct literal after generic type arguments");
                }

                left = parsed;
                return true;
            }

            if (Match(TokenKind.Dot))
            {
                var genericMember = ExpectMemberName().Text;
                Expr memberExpr = left is IdentifierExpr genericPath
                    ? new IdentifierExpr(genericPath.Name + "." + genericMember)
                    : new MemberExpr(left, genericMember);
                left = TryParseStructLiteral(memberExpr, typeArgs) ?? memberExpr;
                return true;
            }

            left = new CallExpr(left, typeArgs, []);
            return true;
        }

        if (Match(TokenKind.Dot))
        {
            var member = ExpectMemberName().Text;
            foreach (var segment in member.Split('.'))
            {
                left = new MemberExpr(left, segment);
            }

            return true;
        }

        if (Match(TokenKind.LBracket))
        {
            _callArgumentDepth++;
            var index = ParseExpression();
            Expect(TokenKind.RBracket, "`]`");
            _callArgumentDepth--;
            left = new IndexExpr(left, index);
            return true;
        }

        if (Match(TokenKind.Question))
        {
            left = new PostfixExpr(left, "?");
            return true;
        }

        return false;
    }

    private bool TryParseCallTypeArguments(out List<TypeNode> args)
    {
        args = [];
        var saved = _position;
        if (!Match(TokenKind.Lt))
        {
            return false;
        }

        try
        {
            while (!AtEnd)
            {
                SkipNewlines();
                if (IsGenericClose())
                {
                    break;
                }

                args.Add(ParseType());
                SkipNewlines();
                if (!Match(TokenKind.Comma))
                {
                    break;
                }
            }

            SkipNewlines();
            if (!MatchGenericClose())
            {
                _position = saved;
                args.Clear();
                return false;
            }

            if (Current.Kind is not (TokenKind.LParen or TokenKind.LBrace or TokenKind.Dot
                or TokenKind.Comma or TokenKind.RParen or TokenKind.RBracket or TokenKind.RBrace
                or TokenKind.Newline or TokenKind.Semicolon or TokenKind.Eof or TokenKind.FatArrow
                or TokenKind.Question))
            {
                _position = saved;
                args.Clear();
                return false;
            }

            return true;
        }
        catch (BloodSyntaxException)
        {
            _position = saved;
            args.Clear();
            return false;
        }
    }

    private Expr ParseArrayElementExpression()
    {
        _suppressLeadingDotChain++;
        try
        {
            return ParseExpression();
        }
        finally
        {
            _suppressLeadingDotChain--;
        }
    }

    private List<Expr> ParseCallArguments()
    {
        Expect(TokenKind.LParen, "`(`");
        var args = new List<Expr>();
        SkipNewlines();
        while (!AtEnd && Current.Kind != TokenKind.RParen)
        {
            _callArgumentDepth++;
            try
            {
                if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Colon)
                {
                    var name = Advance().Text;
                    Advance();
                    args.Add(new NamedArgExpr(name, ParseExpression()));
                }
                else
                {
                    args.Add(ParseExpression());
                }
            }
            finally
            {
                _callArgumentDepth--;
            }
            var hadNewline = Current.Kind == TokenKind.Newline;
            SkipNewlines();
            if (Match(TokenKind.Comma))
            {
                SkipNewlines();
                continue;
            }

            if (hadNewline && Current.Kind != TokenKind.RParen)
            {
                continue;
            }

            if (Current.Kind != TokenKind.RParen)
            {
                break;
            }
        }

        Expect(TokenKind.RParen, "`)`");
        return args;
    }

    private Expr ParseIf()
    {
        _suppressTrailingClosure++;
        _headerNesting.Push(_callArgumentDepth);
        Expr condition;
        try
        {
            condition = ParseExpression();
        }
        finally
        {
            _suppressTrailingClosure--;
            _headerNesting.Pop();
        }
        SkipNewlines();
        var thenBlock = ParseBlock();
        var beforeElse = _position;
        SkipNewlines();
        BlockStmt? elseBlock = null;
        Expr? elseIf = null;
        if (MatchKeyword("else"))
        {
            SkipNewlines();
            if (MatchKeyword("if"))
            {
                elseIf = ParseIf();
            }
            else
            {
                elseBlock = ParseBlock();
            }
        }
        else
        {
            _position = beforeElse;
        }

        return new IfExpr(condition, thenBlock, elseBlock, elseIf);
    }

    private Expr ParseMatch()
    {
        _suppressTrailingClosure++;
        _headerNesting.Push(_callArgumentDepth);
        Expr value;
        try
        {
            value = ParseExpression();
        }
        finally
        {
            _suppressTrailingClosure--;
            _headerNesting.Pop();
        }
        SkipNewlines();
        Expect(TokenKind.LBrace, "`{`");
        var arms = new List<MatchArm>();
        SkipSeparators();
        while (!AtEnd && Current.Kind != TokenKind.RBrace)
        {
            var pattern = ParsePattern();
            SkipNewlines();
            Expr? guard = null;
            if (MatchKeyword("if"))
            {
                guard = ParseExpression();
            }

            SkipNewlines();
            Expect(TokenKind.FatArrow, "`=>`");
            _matchArmBodyDepth++;
            _armCallDepths.Push(_callArgumentDepth);
            Expr body;
            try
            {
                body = ParseArmBody();
            }
            finally
            {
                _matchArmBodyDepth--;
                _armCallDepths.Pop();
            }
            arms.Add(new MatchArm(pattern, body, guard));
            SkipSeparators();
        }

        Expect(TokenKind.RBrace, "`}`");
        return new MatchExpr(value, arms);
    }

    private Expr ParseForExpr()
    {
        MatchKeyword("mut");
        string binding;
        PatternNode? pattern = null;
        if (Current.Kind == TokenKind.LParen || Current.Kind == TokenKind.Dot)
        {
            pattern = ParsePattern();
            binding = "";
        }
        else
        {
            binding = ExpectIdentifier("loop binding").Text;
        }

        TypeNode? bindingType = null;
        if (Match(TokenKind.Colon))
        {
            bindingType = ParseType();
        }

        ExpectKeyword("in");
        _suppressTrailingClosure++;
        _headerNesting.Push(_callArgumentDepth);
        Expr iterable;
        try
        {
            iterable = ParseExpression();
        }
        finally
        {
            _suppressTrailingClosure--;
            _headerNesting.Pop();
        }

        SkipNewlines();
        var body = ParseBlock();
        var beforeElse = _position;
        SkipNewlines();
        BlockStmt? elseBlock = null;
        if (MatchKeyword("else"))
        {
            SkipNewlines();
            elseBlock = ParseBlock();
        }
        else
        {
            _position = beforeElse;
        }

        return new ForExpr(binding, iterable, body, elseBlock, bindingType, pattern);
    }

    private Expr ParseArmBody()
    {
        SkipNewlines();
        if (Match(TokenKind.Question))
        {
            return new IdentifierExpr("__propagate");
        }

        if (Current.Kind == TokenKind.LBrace)
        {
            return new BlockExpr(ParseBlock());
        }

        if (Current.IsKeyword("return") || Current.IsKeyword("break") || Current.IsKeyword("continue")
            || Current.IsKeyword("while"))
        {
            return new BlockExpr(new BlockStmt([ParseStmt()]));
        }

        return ParseExpression();
    }

    private PatternNode ParsePattern(bool conditionContext = false)
    {
        var first = ParsePatternAtom(conditionContext);
        List<PatternNode>? alternatives = null;
        while (true)
        {
            var beforePipe = _position;
            SkipNewlines();
            if (!Match(TokenKind.Pipe))
            {
                _position = beforePipe;
                break;
            }

            SkipNewlines();
            alternatives ??= [first];
            alternatives.Add(ParsePatternAtom(conditionContext));
        }

        return alternatives is null ? first : new OrPattern(alternatives);
    }

    private PatternNode ParsePatternAtom(bool conditionContext)
    {
        SkipNewlines();
        if (Current.Kind == TokenKind.Identifier && Current.Text == "_")
        {
            Advance();
            return new WildcardPattern();
        }

        if (Current.Kind is TokenKind.Int or TokenKind.Float or TokenKind.String or TokenKind.Char
            || (Current.Kind is TokenKind.Minus or TokenKind.Plus && Peek(1).Kind is TokenKind.Int or TokenKind.Float))
        {
            var literal = ParsePrefix();
            return new LiteralPattern(literal);
        }

        if (Match(TokenKind.Dot))
        {
            var name = ExpectIdentifier("variant name").Text;
            return ParseVariantPattern(name, null, conditionContext);
        }

        if (Current.Kind == TokenKind.Identifier)
        {
            var path = ParseDottedName();
            if (Current.Kind == TokenKind.LBrace)
            {
                var dot = path.LastIndexOf('.');
                var typeName = dot > 0 ? path[..dot] : null;
                var variant = dot > 0 ? path[(dot + 1)..] : path;
                return ParseVariantPattern(variant, typeName, conditionContext);
            }

            if (Current.Kind == TokenKind.LParen)
            {
                return ParseVariantPattern(path, null, conditionContext);
            }

            if (path.Contains('.', StringComparison.Ordinal))
            {
                return ParseVariantPattern(path, null, conditionContext);
            }

            if (path == "None")
            {
                return ParseVariantPattern(path, null, conditionContext);
            }

            return new IdentifierPattern(path);
        }

        if (Match(TokenKind.LParen))
        {
            var items = new List<PatternNode>();
            while (!AtEnd)
            {
                SkipNewlines();
                if (Current.Kind == TokenKind.RParen)
                {
                    break;
                }

                items.Add(ParsePattern());
                SkipNewlines();
                if (!Match(TokenKind.Comma))
                {
                    break;
                }
            }

            SkipNewlines();
            Expect(TokenKind.RParen, "`)`");
            return new VariantPattern(null, "tuple", items.Select((p, i) => (i.ToString(), p)).ToList());
        }

        throw Error($"unexpected pattern token `{Current.Text}`");
    }

    internal Expr ParseStandaloneExpression()
    {
        SkipNewlines();
        var expression = ParseExpression();
        SkipNewlines();
        if (!AtEnd)
        {
            throw Error($"unexpected trailing token `{Current.Text}` in expression");
        }

        return expression;
    }

    private VariantPattern ParseVariantPattern(string variant, string? typeName, bool conditionContext = false)
    {
        if (typeName is null)
        {
            var lastDot = variant.LastIndexOf('.');
            if (lastDot > 0)
            {
                typeName = variant[..lastDot];
                variant = variant[(lastDot + 1)..];
            }
        }

        var fields = new List<(string Name, PatternNode Pattern)>();
        if ((!conditionContext || ConditionBraceIsPattern()) && Match(TokenKind.LBrace))
        {
            SkipNewlines();
            while (!AtEnd && Current.Kind != TokenKind.RBrace)
            {
                if (Match(TokenKind.DotDot))
                {
                    fields.Add(("..", new WildcardPattern()));
                    SkipSeparators();
                    continue;
                }

                var name = ExpectIdentifier("field pattern").Text;
                PatternNode inner = new IdentifierPattern(name);
                if (Match(TokenKind.Colon))
                {
                    inner = ParsePattern();
                }

                fields.Add((name, inner));
                SkipSeparators();
            }

            Expect(TokenKind.RBrace, "`}`");
        }
        else if (Match(TokenKind.LParen))
        {
            var index = 0;
            while (!AtEnd)
            {
                SkipNewlines();
                if (Current.Kind == TokenKind.RParen)
                {
                    break;
                }

                fields.Add(($"_{index++}", ParsePattern()));
                SkipNewlines();
                if (!Match(TokenKind.Comma))
                {
                    break;
                }
            }

            SkipNewlines();
            Expect(TokenKind.RParen, "`)`");
        }

        return new VariantPattern(typeName, variant, fields);
    }

    private bool ConditionBraceIsPattern()
    {
        if (Current.Kind != TokenKind.LBrace)
        {
            return false;
        }

        var depth = 0;
        var index = _position;
        var checkedFirst = false;
        while (index < _tokens.Count)
        {
            var kind = _tokens[index].Kind;
            if (depth == 1 && kind != TokenKind.Newline && !checkedFirst)
            {
                checkedFirst = true;
                if (kind == TokenKind.DotDot)
                {
                    return true;
                }

                if (kind == TokenKind.Identifier)
                {
                    var nextIndex = index + 1;
                    while (nextIndex < _tokens.Count && _tokens[nextIndex].Kind == TokenKind.Newline)
                    {
                        nextIndex++;
                    }

                    if (nextIndex < _tokens.Count && _tokens[nextIndex].Kind == TokenKind.Colon)
                    {
                        return true;
                    }

                    if (nextIndex < _tokens.Count
                        && _tokens[nextIndex].Kind is not (TokenKind.Comma or TokenKind.RBrace))
                    {
                        return false;
                    }
                }
            }

            if (kind == TokenKind.LBrace)
            {
                depth++;
            }
            else if (kind == TokenKind.RBrace)
            {
                depth--;
                if (depth == 0)
                {
                    index++;
                    break;
                }
            }

            index++;
        }

        while (index < _tokens.Count && _tokens[index].Kind is TokenKind.Newline or TokenKind.Semicolon)
        {
            index++;
        }

        return index < _tokens.Count
            && _tokens[index].Kind is TokenKind.LBrace or TokenKind.AndAnd or TokenKind.OrOr
                or TokenKind.Pipe or TokenKind.RParen;
    }

    private Expr? TryParseStructLiteral(Expr target, List<TypeNode>? typeArguments = null)
    {
        if (Current.Kind != TokenKind.LBrace)
        {
            return null;
        }

        if (target is not IdentifierExpr identifier)
        {
            return null;
        }

        var leaf = identifier.Name.Split('.').Last();
        var lastDot = identifier.Name.LastIndexOf('.');
        var parent = lastDot > 0 ? identifier.Name[..lastDot] : "";
        var parentLeaf = parent.Length > 0 ? parent.Split('.').Last() : "";
        var likelyType = typeArguments is not null
            || identifier.Name.Length == 0
            || identifier.Name.StartsWith(".", StringComparison.Ordinal)
            || _declaredTypeNames.Contains(identifier.Name)
            || _declaredTypeNames.Contains(leaf)
            || (parent.Length > 0 && _declaredTypeNames.Contains(parent))
            || (parentLeaf.Length > 0 && _declaredTypeNames.Contains(parentLeaf))
            || (leaf.Length > 0 && char.IsUpper(leaf[0]));
        var firstIndex = _position + 1;
        while (firstIndex < _tokens.Count && _tokens[firstIndex].Kind == TokenKind.Newline)
        {
            firstIndex++;
        }

        var first = _tokens[Math.Min(firstIndex, _tokens.Count - 1)];
        var secondIndex = firstIndex + 1;
        var newlineAfterFirst = secondIndex < _tokens.Count
            && _tokens[secondIndex].Kind == TokenKind.Newline;
        while (secondIndex < _tokens.Count && _tokens[secondIndex].Kind == TokenKind.Newline)
        {
            secondIndex++;
        }

        var second = _tokens[Math.Min(secondIndex, _tokens.Count - 1)];
        var emptyLiteral = first.Kind == TokenKind.RBrace;
        var namedField = first.Kind == TokenKind.Identifier && second.Kind == TokenKind.Colon;
        var shorthandField = likelyType && first.Kind == TokenKind.Identifier
            && !IsStatementKeyword(first.Text)
            && (second.Kind is TokenKind.Comma or TokenKind.RBrace || newlineAfterFirst);
        if (_suppressTrailingClosure > 0
            && !IsInsideNestedExpression()
            && (emptyLiteral || shorthandField))
        {
            return null;
        }
        if (!emptyLiteral && !namedField && !shorthandField)
        {
            return null;
        }

        Advance();
        var fields = new List<(string Name, Expr Value)>();
        SkipSeparators();
        while (!AtEnd && Current.Kind != TokenKind.RBrace)
        {
            if (Match(TokenKind.DotDot))
            {
                var restValue = ParseExpression();
                fields.Add(("..", restValue));
                SkipSeparators();
                continue;
            }

            var name = ExpectIdentifier("field name").Text;
            Expr value;
            if (Match(TokenKind.Colon))
            {
                value = ParseExpression();
            }
            else
            {
                value = new IdentifierExpr(name);
            }

            fields.Add((name, value));
            SkipSeparators();
        }

        Expect(TokenKind.RBrace, "`}`");
        return new StructLiteralExpr(identifier.Name, fields, typeArguments);
    }

    private static bool IsStatementKeyword(string text) =>
        text is "let" or "return" or "break" or "continue" or "if" or "else" or "while" or "loop"
            or "for" or "match" or "defer" or "errdefer" or "assert" or "fail" or "try" or "provide";

    private static bool CanStartExpression(Token token) =>
        token.Kind is TokenKind.Identifier or TokenKind.Int or TokenKind.Float
            or TokenKind.String or TokenKind.Char or TokenKind.LParen or TokenKind.LBracket
            or TokenKind.Dot
        && !token.IsKeyword("is")
        && !token.IsKeyword("in")
        && !token.IsKeyword("as")
        && !token.IsKeyword("else")
        && !token.IsKeyword("catch")
        && !token.IsKeyword("true")
        && !token.IsKeyword("false");

    private bool IsInsideNestedExpression()
        => _headerNesting.Count > 0 && _callArgumentDepth > _headerNesting.Peek();

    private bool DotStartsNextArm()
    {
        var parens = 0;
        var brackets = 0;
        var braces = 0;
        for (var index = _position; index < _tokens.Count; index++)
        {
            var kind = _tokens[index].Kind;
            if (parens == 0 && brackets == 0 && braces == 0 && kind == TokenKind.FatArrow)
            {
                return true;
            }

            if (parens == 0 && brackets == 0 && braces == 0
                && _tokens[index].IsKeyword("if"))
            {
                return true;
            }

            if (parens == 0 && brackets == 0 && braces == 0 && kind == TokenKind.Pipe)
            {
                return true;
            }

            if (parens == 0 && brackets == 0 && braces == 0 && kind == TokenKind.Newline)
            {
                var lookahead = index + 1;
                while (lookahead < _tokens.Count && _tokens[lookahead].Kind == TokenKind.Newline)
                {
                    lookahead++;
                }

                if (lookahead < _tokens.Count
                    && (_tokens[lookahead].IsKeyword("if")
                        || _tokens[lookahead].Kind == TokenKind.Pipe))
                {
                    return true;
                }

                continue;
            }

            if (parens == 0 && brackets == 0 && braces == 0
                && kind is TokenKind.Semicolon or TokenKind.Eof)
            {
                return false;
            }

            if (parens == 0 && brackets == 0 && braces == 0
                && kind is TokenKind.RParen or TokenKind.RBracket or TokenKind.RBrace)
            {
                return false;
            }

            if (kind == TokenKind.LParen) parens++;
            else if (kind == TokenKind.RParen) parens = Math.Max(0, parens - 1);
            else if (kind == TokenKind.LBracket) brackets++;
            else if (kind == TokenKind.RBracket) brackets = Math.Max(0, brackets - 1);
            else if (kind == TokenKind.LBrace) braces++;
            else if (kind == TokenKind.RBrace) braces = Math.Max(0, braces - 1);
        }

        return false;
    }

    private bool DotStartsStructLiteral()
    {
        var index = _position;
        if (index >= _tokens.Count || _tokens[index].Kind != TokenKind.Dot)
        {
            return false;
        }

        index++;
        if (index >= _tokens.Count || _tokens[index].Kind != TokenKind.Identifier)
        {
            return false;
        }

        index++;
        while (index + 1 < _tokens.Count
            && _tokens[index].Kind == TokenKind.Dot
            && _tokens[index + 1].Kind == TokenKind.Identifier)
        {
            index += 2;
        }

        while (index < _tokens.Count && _tokens[index].Kind == TokenKind.Newline)
        {
            index++;
        }

        if (index >= _tokens.Count || _tokens[index].Kind != TokenKind.LBrace)
        {
            return false;
        }

        index++;
        while (index < _tokens.Count && _tokens[index].Kind == TokenKind.Newline)
        {
            index++;
        }

        if (index >= _tokens.Count || _tokens[index].Kind != TokenKind.Identifier
            || IsStatementKeyword(_tokens[index].Text))
        {
            return false;
        }

        index++;
        while (index < _tokens.Count && _tokens[index].Kind == TokenKind.Newline)
        {
            index++;
        }

        return index < _tokens.Count
            && _tokens[index].Kind is TokenKind.Colon or TokenKind.Comma or TokenKind.RBrace;
    }

    private bool DotStartsMethodChain()
    {
        if (_position + 1 >= _tokens.Count || _tokens[_position].Kind != TokenKind.Dot)
        {
            return false;
        }

        var name = _tokens[_position + 1];
        return name.Kind == TokenKind.Identifier
            && name.Text.Length > 0
            && char.IsLower(name.Text[0]);
    }

    private bool ClosureBodyHasStatementSeparator()
    {
        var depth = 0;
        for (var index = _position; index < _tokens.Count; index++)
        {
            var kind = _tokens[index].Kind;
            if (kind is TokenKind.LParen or TokenKind.LBracket or TokenKind.LBrace)
            {
                depth++;
            }
            else if (kind is TokenKind.RParen or TokenKind.RBracket or TokenKind.RBrace)
            {
                if (kind == TokenKind.RBrace && depth == 0)
                {
                    return false;
                }

                depth = Math.Max(0, depth - 1);
            }
            else if (kind == TokenKind.Semicolon && depth == 0)
            {
                return true;
            }
        }

        return false;
    }

    private string ParseDottedName()
    {
        var name = ExpectIdentifier("name").Text;
        while (Current.Kind == TokenKind.ColonColon || Current.Kind == TokenKind.Dot)
        {
            Advance();
            name += "." + ExpectMemberName("name segment").Text;
        }

        return name;
    }

    private bool AtRangeEnd() =>
        Current.Kind is TokenKind.RBracket or TokenKind.RParen or TokenKind.RBrace
            or TokenKind.Comma or TokenKind.Newline or TokenKind.Semicolon or TokenKind.Eof;

    private const int RangePrecedence = 10;
    private const int MultiplicativePrecedence = 13;

    private static int GetBinaryPrecedence(Token token) => token.Kind switch
    {
        TokenKind.Eq or TokenKind.PlusEq or TokenKind.MinusEq or TokenKind.StarEq
            or TokenKind.SlashEq or TokenKind.PercentEq
            or TokenKind.ShlEq or TokenKind.ShrEq or TokenKind.AmpEq or TokenKind.PipeEq or TokenKind.CaretEq => 1,
        TokenKind.Coalesce => 2,
        TokenKind.OrOr => 3,
        TokenKind.AndAnd => 4,
        TokenKind.EqEq or TokenKind.NotEq => 5,
        TokenKind.Lt or TokenKind.LtEq or TokenKind.Gt or TokenKind.GtEq => 6,
        TokenKind.Pipe => 7,
        TokenKind.Caret => 8,
        TokenKind.Amp => 9,
        TokenKind.DotDot or TokenKind.DotDotEq => RangePrecedence,
        TokenKind.Shl or TokenKind.Shr => 11,
        TokenKind.Plus or TokenKind.Minus => 12,
        TokenKind.Star or TokenKind.Slash or TokenKind.Percent => MultiplicativePrecedence,
        _ when token.IsKeyword("as") || token.IsKeyword("is") => 14,
        _ => -1,
    };

    private void SkipBalanced(TokenKind open, TokenKind close)
    {
        if (Current.Kind != open)
        {
            return;
        }

        var depth = 0;
        while (!AtEnd)
        {
            var token = Advance();
            if (token.Kind == open)
            {
                depth++;
            }
            else if (token.Kind == close)
            {
                depth--;
                if (depth == 0)
                {
                    return;
                }
            }
        }
    }

    internal static string DecodeString(string raw, bool isRaw)
    {
        if (isRaw)
        {
            return raw;
        }

        var builder = new System.Text.StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch != '\\' || i + 1 >= raw.Length)
            {
                builder.Append(ch);
                continue;
            }

            var esc = raw[++i];
            switch (esc)
            {
                case 'n':
                    builder.Append('\n');
                    break;
                case 'r':
                    builder.Append('\r');
                    break;
                case 't':
                    builder.Append('\t');
                    break;
                case '0':
                    builder.Append('\0');
                    break;
                case '\\':
                    builder.Append('\\');
                    break;
                case '"':
                    builder.Append('"');
                    break;
                case '\'':
                    builder.Append('\'');
                    break;
                case 'x':
                    builder.Append(DecodeHex(raw, ref i, 2));
                    break;
                case 'u':
                    builder.Append(DecodeUnicode(raw, ref i));
                    break;
                default:
                    builder.Append(esc);
                    break;
            }
        }

        return builder.ToString();
    }

    private static char DecodeHex(string raw, ref int index, int digits)
    {
        if (index + digits >= raw.Length)
        {
            return '\0';
        }

        var text = raw.Substring(index + 1, digits);
        if (!int.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            return '\uFFFD';
        }

        index += digits;
        return (char)value;
    }

    private static string DecodeUnicode(string raw, ref int index)
    {
        if (index + 1 < raw.Length && raw[index + 1] == '{')
        {
            var end = raw.IndexOf('}', index + 2);
            if (end < 0)
            {
                return "\uFFFD";
            }

            var digits = raw[(index + 2)..end];
            index = end;
            if (digits.Length is < 1 or > 6
                || !int.TryParse(digits, System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out var scalar)
                || scalar > 0x10FFFF
                || scalar is >= 0xD800 and <= 0xDFFF)
            {
                return "\uFFFD";
            }

            return char.ConvertFromUtf32(scalar);
        }

        var value = DecodeHex(raw, ref index, 4);
        return value == '\0' ? "\uFFFD" : value.ToString();
    }
}
