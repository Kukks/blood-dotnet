namespace Blood.Dotnet;

internal sealed record ProgramNode(string FilePath, List<TopLevel> Items);

internal abstract record TopLevel;

internal sealed record IgnoredDecl(string Kind) : TopLevel;

internal sealed record NamespaceDecl(string Name, List<TopLevel>? Items = null) : TopLevel;

internal sealed record AttributeNode(string Name, string RawArguments);

internal sealed record ParameterNode(
    string Name,
    TypeNode Type,
    bool IsMut = false,
    bool IsMove = false,
    Expr? DefaultValue = null);

internal sealed record FunctionDecl(
    string Namespace,
    string Name,
    bool IsPublic,
    List<AttributeNode> Attributes,
    List<string> TypeParameters,
    List<ParameterNode> Parameters,
    TypeNode? ReturnType,
    List<string> Fails,
    BlockStmt? Body,
    bool IsTest = false,
    string? TestName = null) : TopLevel;

internal sealed record StructDecl(
    string Namespace,
    string Name,
    bool IsPublic,
    List<AttributeNode> Attributes,
    List<string> TypeParameters,
    List<FieldNode> Fields) : TopLevel;

internal sealed record EnumDecl(
    string Namespace,
    string Name,
    bool IsPublic,
    List<AttributeNode> Attributes,
    List<string> TypeParameters,
    List<VariantNode> Variants) : TopLevel;

internal sealed record ImplDecl(
    string Namespace,
    string TraitName,
    List<string> TypeParameters,
    TypeNode TargetType,
    List<FunctionDecl> Methods) : TopLevel;

internal sealed record ConstDecl(
    string Namespace,
    string Name,
    bool IsPublic,
    List<AttributeNode> Attributes,
    TypeNode? Type,
    Expr Value) : TopLevel;

internal sealed record FieldNode(
    string Name,
    TypeNode Type,
    bool IsPublic = false,
    Expr? DefaultValue = null);

internal sealed record VariantNode(
    string Name,
    List<FieldNode> Fields);

internal sealed class TypeNode
{
    public string Name { get; init; } = "";
    public List<TypeNode> TypeArguments { get; init; } = [];
    public bool IsConstantArgument { get; init; }
    public List<TypeNode> FunctionParameters { get; init; } = [];
    public TypeNode? FunctionReturnType { get; init; }
    public bool IsFunctionType { get; init; }
    public TypeNode? ElementType { get; init; }
    public int? ArrayLength { get; init; }
    public bool IsSlice { get; init; }
    public List<TypeNode> TupleItems { get; init; } = [];
    public bool IsUnit { get; init; }

    public static TypeNode Named(string name, List<TypeNode>? args = null) =>
        new() { Name = name, TypeArguments = args ?? [] };
}

internal abstract record Stmt;

internal sealed record BlockStmt(List<Stmt> Statements) : Stmt;

internal sealed record LetStmt(
    string Name,
    TypeNode? Type,
    Expr Value,
    bool IsMutable = false) : Stmt;

internal sealed record ExprStmt(Expr Expression) : Stmt;

internal sealed record ReturnStmt(Expr? Value) : Stmt;

internal sealed record BreakStmt(Expr? Value = null) : Stmt;

internal sealed record ContinueStmt(List<Expr>? Values = null) : Stmt;

internal sealed record WhileStmt(Expr Condition, BlockStmt Body) : Stmt;

internal sealed record LoopBinding(string Name, TypeNode? Type, Expr Init);

internal sealed record LoopStmt(BlockStmt Body, List<LoopBinding>? Bindings = null) : Stmt;

internal sealed record WhilePatternStmt(Expr Value, PatternNode Pattern, BlockStmt Body) : Stmt;

internal sealed record LetPatternStmt(
    PatternNode Pattern,
    Expr Value,
    BlockStmt ElseBlock,
    TypeNode? Type = null) : Stmt;

internal sealed record ForStmt(
    string Binding,
    Expr Iterable,
    BlockStmt Body,
    TypeNode? Type = null,
    PatternNode? Pattern = null) : Stmt;

internal sealed record AssertStmt(Expr Condition) : Stmt;

internal sealed record FailStmt(Expr Value) : Stmt;

internal sealed record DeferStmt(Stmt Statement, bool ErrorOnly = false) : Stmt;

internal sealed record ProvideStmt(List<string> Services, BlockStmt Body) : Stmt;

internal sealed record TryStmt(
    BlockStmt Body,
    BlockStmt? CatchBlock = null,
    string? CatchName = null,
    BlockStmt? FinallyBlock = null,
    List<MatchArm>? CatchArms = null) : Stmt;

internal sealed record IgnoreStmt : Stmt;

internal abstract record Expr;

internal sealed record LiteralExpr(object? Value, string RawText, TokenKind Kind) : Expr;

internal sealed record StringExpr(string RawText, bool IsRaw = false, bool IsBytes = false) : Expr;

internal sealed record TaggedStringExpr(string Tag, StringExpr Literal) : Expr;

internal sealed record IdentifierExpr(string Name) : Expr;

internal sealed record NamedArgExpr(string Name, Expr Value) : Expr;

internal sealed record ReturnExpr(Expr? Value) : Expr;

internal sealed record UnaryExpr(string Operator, Expr Operand) : Expr;

internal sealed record BinaryExpr(string Operator, Expr Left, Expr Right) : Expr;

internal sealed record IsPatternExpr(Expr Value, PatternNode Pattern) : Expr;

internal sealed record AssertExpr(Expr Condition) : Expr;

internal sealed record AssignExpr(string Operator, Expr Target, Expr Value) : Expr;

internal sealed record CastExpr(Expr Value, TypeNode Type) : Expr;

internal sealed record CallExpr(Expr Target, List<TypeNode> TypeArguments, List<Expr> Arguments) : Expr;

internal sealed record MemberExpr(Expr Target, string MemberName) : Expr;

internal sealed record IndexExpr(Expr Target, Expr Index) : Expr;

internal sealed record RangeExpr(Expr? Start, Expr? End, bool Inclusive = false) : Expr;

internal sealed record ArrayExpr(List<Expr> Elements, Expr? RepeatCount = null) : Expr;

internal sealed record ComprehensionExpr(
    Expr Element,
    string Binding,
    Expr Iterable,
    TypeNode? BindingType = null,
    Expr? Filter = null,
    PatternNode? Pattern = null) : Expr;

internal sealed record TupleExpr(List<Expr> Elements) : Expr;

internal sealed record StructLiteralExpr(
    string TypeName,
    List<(string Name, Expr Value)> Fields,
    List<TypeNode>? TypeArguments = null) : Expr;

internal sealed record BlockExpr(BlockStmt Block) : Expr;

internal sealed record IfExpr(Expr Condition, BlockStmt Then, BlockStmt? ElseBlock = null, Expr? ElseIf = null) : Expr;

internal sealed record MatchArm(PatternNode Pattern, Expr Body, Expr? Guard = null);

internal sealed record MatchExpr(Expr Value, List<MatchArm> Arms) : Expr;

internal sealed record ProvideExpr(List<string> Services, BlockStmt Body) : Expr;

internal sealed record LoopExpr(BlockStmt Body, List<LoopBinding>? Bindings = null) : Expr;

internal sealed record ForExpr(
    string Binding,
    Expr Iterable,
    BlockStmt Body,
    BlockStmt? ElseBlock = null,
    TypeNode? BindingType = null,
    PatternNode? Pattern = null) : Expr;

internal sealed record IntrinsicExpr(string Name, string RawArguments) : Expr;

internal sealed record TryExpr(
    BlockStmt Body,
    BlockStmt? CatchBlock = null,
    string? CatchName = null,
    BlockStmt? FinallyBlock = null,
    List<MatchArm>? CatchArms = null) : Expr;

internal sealed record TryValueExpr(Expr Value) : Expr;

internal sealed record CatchExpr(Expr Value, List<MatchArm> Arms) : Expr;

internal sealed record ClosureParam(string Name, TypeNode? Type = null);

internal sealed record ClosureExpr(
    List<ClosureParam> Parameters,
    Expr Body,
    TypeNode? ReturnType = null) : Expr;

internal sealed record PostfixExpr(Expr Operand, string Operator) : Expr;

internal abstract record PatternNode;

internal sealed record WildcardPattern : PatternNode;

internal sealed record OrPattern(List<PatternNode> Alternatives) : PatternNode;

internal sealed record IdentifierPattern(string Name) : PatternNode;

internal sealed record LiteralPattern(Expr Value) : PatternNode;

internal sealed record VariantPattern(
    string? TypeName,
    string Variant,
    List<(string Name, PatternNode Pattern)> Fields) : PatternNode;
