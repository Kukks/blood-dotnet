using System.Globalization;
using System.Reflection;
using System.Text;
using Blood.Runtime;
using Mono.Cecil;
using Mono.Cecil.Cil;
using FieldAttributes = Mono.Cecil.FieldAttributes;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using MethodBody = Mono.Cecil.Cil.MethodBody;
using ParameterAttributes = Mono.Cecil.ParameterAttributes;
using TypeAttributes = Mono.Cecil.TypeAttributes;

namespace Blood.Dotnet;

internal sealed partial class ManagedCompiler
{
    private BloodType InferExpr(Expr expr, MethodContext context, BloodType? expected = null)
    {
        switch (expr)
        {
            case LiteralExpr literal:
                return InferLiteral(literal, expected);

            case StringExpr stringExpr:
                return stringExpr.IsBytes ? BloodType.Array(BloodType.U8) : BloodType.Str;

            case TaggedStringExpr tagged:
                return InferTaggedString(tagged, context, expected);

            case IdentifierExpr identifier:
                return InferIdentifier(identifier.Name, context, expected);

            case NamedArgExpr named:
                return InferExpr(named.Value, context, expected);

            case ReturnExpr:
                return expected ?? context.Function.ReturnType;

            case UnaryExpr unary:
                return unary.Operator == "!"
                    ? InferExpr(unary.Operand, context, BloodType.Bool)
                    : InferExpr(unary.Operand, context, expected is { IsNumeric: true } ? expected : null);

            case BinaryExpr binary:
                return InferBinary(binary, context, expected);

            case IsPatternExpr isPattern:
            {
                var valueType = InferExpr(isPattern.Value, context);
                foreach (var (name, type) in CollectPatternBindings(
                    isPattern.Pattern, valueType, context.Namespace, PatternRole.Test))
                {
                    context.Variables[name] = type;
                }

                return BloodType.Bool;
            }

            case AssertExpr assert:
                InferExpr(assert.Condition, context, BloodType.Bool);
                return BloodType.Unit;

            case AssignExpr assign:
                return InferExpr(assign.Target, context);

            case CastExpr cast:
                return ResolveType(cast.Type, context.Namespace, context.Function.TypeBindings);

            case CallExpr call:
                return InferCall(call, context, expected);

            case MemberExpr member:
                return InferMember(member, context, expected);

            case IndexExpr index:
                return InferIndex(index, context);

            case RangeExpr:
                return BloodType.Unit;

            case ArrayExpr array:
                return InferArray(array, context, expected);

            case ComprehensionExpr comprehension:
                return InferComprehension(comprehension, context, expected);

            case TupleExpr tuple:
                return InferTuple(tuple, context);

            case StructLiteralExpr structLiteral:
                return InferStructLiteral(structLiteral, context, expected);

            case BlockExpr block:
                return InferBlock(block.Block, context, expected);

            case IfExpr ifExpr:
                return InferIf(ifExpr, context, expected);

            case MatchExpr match:
                return InferMatch(match, context, expected);

            case ProvideExpr provide:
                return InferBlock(provide.Body, context, expected);

            case TryExpr tryExpr:
                return InferBlock(tryExpr.Body, context, expected);

            case TryValueExpr tryValue:
                return InferTryValueExpr(tryValue, context);

            case CatchExpr catchExpr:
                return InferExpr(catchExpr.Value, context, expected);

            case ClosureExpr closure:
                return InferClosure(closure, context, expected);

            case LoopExpr loopExpr:
                return InferLoopExpr(loopExpr, context, expected);

            case ForExpr forExpr:
                return InferForExpr(forExpr, context, expected);

            case IntrinsicExpr intrinsic:
                throw new InvalidOperationException(
                    $"@intrinsic(\"{intrinsic.Name}\") is not supported by the managed backend");

            case PostfixExpr postfix when postfix.Operator == "?":
            {
                var type = InferExpr(postfix.Operand, context);
                if (IsFallibleCall(postfix.Operand, context))
                {
                    return type;
                }

                if (type.Kind is BloodTypeKind.Option or BloodTypeKind.Result)
                {
                    return type.Args[0];
                }

                return type;
            }

            default:
                throw new InvalidOperationException($"cannot infer expression `{expr.GetType().Name}`");
        }
    }

    private BloodType InferLiteral(LiteralExpr literal, BloodType? expected)
    {
        if (literal.Kind == TokenKind.Char)
        {
            if (expected is { IsNumeric: true })
            {
                return expected;
            }

            return CharCodePoint(literal) <= 0x7f ? BloodType.U8 : BloodType.U32;
        }

        if (literal.Kind == TokenKind.Int)
        {
            var suffix = LiteralSuffix(literal.RawText);
            if (suffix is not null && TypeSystem.TryPrimitive(suffix, out var suffixType) && suffixType.IsNumeric)
            {
                return suffixType;
            }

            if (expected is not null && expected.IsNumeric)
            {
                return expected;
            }

            return BloodType.I64;
        }

        if (literal.Kind == TokenKind.Float)
        {
            var suffix = LiteralSuffix(literal.RawText);
            if (suffix is not null && TypeSystem.TryPrimitive(suffix, out var suffixType) && suffixType.IsFloat)
            {
                return suffixType;
            }

            if (expected is not null && expected.IsFloat)
            {
                return expected;
            }

            return BloodType.F64;
        }

        if (literal.Value is bool)
        {
            return BloodType.Bool;
        }

        return BloodType.Str;
    }

    private BloodType InferBinary(BinaryExpr binary, MethodContext context, BloodType? expected = null)
    {
        if (binary.Operator == "??")
        {
            var coalesceLeft = InferExpr(binary.Left, context);
            if (coalesceLeft.Kind is BloodTypeKind.Option or BloodTypeKind.Result)
            {
                return coalesceLeft.Args[0];
            }

            return InferExpr(binary.Right, context);
        }

        if (binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=")
        {
            var (compareLeft, compareRight, comparisonCommon) = InferBinaryOperands(
                binary.Left,
                binary.Right,
                context,
                expected);
            if (TryGetSimdVector(compareLeft.ClrType, out _, out _)
                && TryGetSimdVector(compareRight.ClrType, out _, out _))
            {
                return comparisonCommon;
            }

            return BloodType.Bool;
        }

        if (binary.Operator is "&&" or "||")
        {
            return BloodType.Bool;
        }

        var (left, right, common) = InferBinaryOperands(binary.Left, binary.Right, context, expected);
        return left.IsNumeric && right.IsNumeric ? common : left;
    }

    private (BloodType Left, BloodType Right, BloodType Common) InferBinaryOperands(
        Expr leftExpr,
        Expr rightExpr,
        MethodContext context,
        BloodType? expected)
    {
        var leftFlexible = IsUntypedNumericLiteral(leftExpr);
        var rightFlexible = IsUntypedNumericLiteral(rightExpr);
        var leftContextual = IsContextualValueLiteral(leftExpr);
        var rightContextual = IsContextualValueLiteral(rightExpr);
        BloodType left;
        BloodType right;
        if (expected is { IsNumeric: true })
        {
            left = InferExpr(leftExpr, context, expected);
            right = InferExpr(rightExpr, context, expected);
        }
        else if (leftFlexible && rightFlexible)
        {
            var fallback = IsUntypedFloatLiteral(leftExpr) || IsUntypedFloatLiteral(rightExpr)
                ? BloodType.F32
                : BloodType.I64;
            left = InferExpr(leftExpr, context, fallback);
            right = InferExpr(rightExpr, context, fallback);
        }
        else if (leftContextual && !rightContextual)
        {
            right = InferExpr(rightExpr, context);
            left = InferExpr(leftExpr, context, right);
        }
        else if (rightContextual && !leftContextual)
        {
            left = InferExpr(leftExpr, context);
            right = InferExpr(rightExpr, context, left);
        }
        else if (leftFlexible)
        {
            right = InferExpr(rightExpr, context);
            left = InferExpr(leftExpr, context, right.IsNumeric ? right : null);
        }
        else
        {
            left = InferExpr(leftExpr, context);
            right = InferExpr(rightExpr, context, left.IsNumeric ? left : null);
        }

        var common = left.IsNumeric && right.IsNumeric
            ? TypeSystem.CommonNumeric(left, right)
            : left;
        return (left, right, common);
    }

    private static bool IsContextualValueLiteral(Expr expr) => expr switch
    {
        IdentifierExpr identifier when identifier.Name.StartsWith(".", StringComparison.Ordinal) => true,
        StructLiteralExpr literal when literal.TypeName.StartsWith(".", StringComparison.Ordinal) => true,
        CallExpr call when call.Target is IdentifierExpr identifier
            && identifier.Name.StartsWith(".", StringComparison.Ordinal) => true,
        ArrayExpr or ComprehensionExpr => true,
        _ => false,
    };

    private static bool IsUntypedNumericLiteral(Expr expr) => expr switch
    {
        LiteralExpr literal when literal.Kind is TokenKind.Int or TokenKind.Float =>
            LiteralSuffix(literal.RawText) is null,
        UnaryExpr { Operator: "-" or "+" } unary => IsUntypedNumericLiteral(unary.Operand),
        _ => false,
    };

    private static bool IsUntypedFloatLiteral(Expr expr) => expr switch
    {
        LiteralExpr { Kind: TokenKind.Float } literal => LiteralSuffix(literal.RawText) is null,
        UnaryExpr { Operator: "-" or "+" } unary => IsUntypedFloatLiteral(unary.Operand),
        _ => false,
    };

    private BloodType InferArray(ArrayExpr array, MethodContext context, BloodType? expected)
    {
        if (expected?.ClrType == typeof(ByteSlice))
        {
            return BloodType.Array(BloodType.U8);
        }
        if (expected is not null && expected.Kind == BloodTypeKind.Array)
        {
            return expected;
        }

        BloodType? element = expected is { Kind: BloodTypeKind.Vec } || IsSetType(expected)
            ? expected!.Args[0]
            : null;
        foreach (var item in array.Elements)
        {
            var itemType = InferExpr(item, context, element);
            element ??= itemType;
        }

        element ??= BloodType.I64;
        if (expected is not null && (expected.Kind == BloodTypeKind.Vec || IsSetType(expected)))
        {
            return expected;
        }

        return array.RepeatCount is null ? BloodType.Vec(element) : BloodType.Array(element);
    }

    private BloodType InferTuple(TupleExpr tuple, MethodContext context)
    {
        if (tuple.Elements.Count == 0)
        {
            return BloodType.Unit;
        }

        var elementTypes = tuple.Elements.Select(e => InferExpr(e, context)).ToList();
        return MakeTupleType(elementTypes);
    }

    private BloodType InferStructLiteral(StructLiteralExpr literal, MethodContext context, BloodType? expected)
    {
        if (literal.TypeName.StartsWith(".", StringComparison.Ordinal))
        {
            var variantName = literal.TypeName[1..];
            if (variantName == "Some" && expected is { Kind: BloodTypeKind.Option })
            {
                return expected;
            }

            if (variantName is "Ok" or "Err" && expected is { Kind: BloodTypeKind.Result })
            {
                return expected;
            }

            if (expected is { Kind: BloodTypeKind.User }
                && _types.TryGetValue(expected.Name, out var enumInfo)
                && enumInfo.Enum is not null)
            {
                return expected;
            }

            throw new InvalidOperationException($"cannot infer enum type for `{literal.TypeName}`");
        }

        if (TryResolveStructOrEnum(literal.TypeName, context.Namespace, out var user))
        {
            return new BloodType(BloodTypeKind.User, user.FullName);
        }

        if (expected is { Kind: BloodTypeKind.User }
            && _types.TryGetValue(expected.Name, out var expectedUser)
            && literal.TypeName.Split('.').Last() == (expectedUser.TemplateFullName ?? expectedUser.FullName).Split('.').Last())
        {
            return expected;
        }

        throw new InvalidOperationException($"unknown Blood struct or enum `{literal.TypeName}`");
    }

    private BloodType InferBlock(BlockStmt block, MethodContext context, BloodType? expected)
    {
        if (block.Statements.Count == 0)
        {
            return expected ?? BloodType.Unit;
        }

        var scope = SnapshotScope(context);
        try
        {
            for (var i = 0; i < block.Statements.Count - 1; i++)
            {
                if (block.Statements[i] is LetStmt let)
                {
                    var declared = let.Type is null
                        ? null
                        : ResolveType(let.Type, context.Namespace, context.Function.TypeBindings);
                    context.Variables[let.Name] = declared ?? InferExpr(let.Value, context, declared);
                }
                else if (block.Statements[i] is LetPatternStmt patternLet)
                {
                    var declared = patternLet.Type is null
                        ? null
                        : ResolveType(patternLet.Type, context.Namespace, context.Function.TypeBindings);
                    var valueType = InferExpr(patternLet.Value, context, declared);
                    foreach (var (name, type) in CollectPatternBindings(
                        patternLet.Pattern, valueType, context.Namespace, PatternRole.Bind))
                    {
                        context.Variables[name] = type;
                    }
                }
            }

            var last = block.Statements[^1];
            if (last is ExprStmt exprStmt)
            {
                return InferExpr(exprStmt.Expression, context, expected);
            }

            return expected ?? BloodType.Unit;
        }
        finally
        {
            RestoreScope(context, scope);
        }
    }

    private BloodType InferIf(IfExpr ifExpr, MethodContext context, BloodType? expected)
    {
        var scope = SnapshotScope(context);
        InferExpr(ifExpr.Condition, context, BloodType.Bool);
        var thenDiverges = BlockAlwaysDiverges(ifExpr.Then);
        var thenType = InferBlock(ifExpr.Then, context, expected);
        RestoreScope(context, scope);
        var elseDiverges = ifExpr.ElseBlock is not null
            ? BlockAlwaysDiverges(ifExpr.ElseBlock)
            : ifExpr.ElseIf is not null && ExprAlwaysDiverges(ifExpr.ElseIf);
        var elseType = ifExpr.ElseBlock is not null
            ? InferBlock(ifExpr.ElseBlock, context, expected)
            : ifExpr.ElseIf is not null
                ? InferExpr(ifExpr.ElseIf, context, expected)
                : BloodType.Unit;
        RestoreScope(context, scope);

        if (expected is not null && expected.Kind != BloodTypeKind.Unit)
        {
            return expected;
        }

        if (thenDiverges && elseDiverges)
        {
            return BloodType.Unit;
        }

        if (thenDiverges)
        {
            return elseType;
        }

        if (elseDiverges)
        {
            return thenType;
        }

        if (thenType.Kind == BloodTypeKind.Unit || elseType.Kind == BloodTypeKind.Unit)
        {
            return BloodType.Unit;
        }

        if (thenType.IsNumeric && elseType.IsNumeric)
        {
            var flexibleThen = IsNumericTail(ifExpr.Then);
            var flexibleElse = IsNumericTail(ifExpr.ElseBlock);
            if (flexibleThen != flexibleElse && thenType.IsFloat == elseType.IsFloat)
            {
                return flexibleThen ? elseType : thenType;
            }

            return TypeSystem.CommonNumeric(thenType, elseType);
        }

        return thenType;
    }

    private static bool IsNumericTail(BlockStmt? block) =>
        block?.Statements.LastOrDefault() is ExprStmt tail && IsUntypedNumericLiteral(tail.Expression);

    private static bool BlockAlwaysDiverges(BlockStmt block) =>
        block.Statements.Any(StatementAlwaysDiverges);

    private static bool StatementAlwaysDiverges(Stmt statement) =>
        statement switch
        {
            ReturnStmt or BreakStmt or ContinueStmt or FailStmt => true,
            BlockStmt block => BlockAlwaysDiverges(block),
            ProvideStmt provide => BlockAlwaysDiverges(provide.Body),
            ExprStmt exprStmt => ExprAlwaysDiverges(exprStmt.Expression),
            _ => false,
        };

    private static bool ExprAlwaysDiverges(Expr expr) =>
        expr switch
        {
            ReturnExpr => true,
            CallExpr { Target: IdentifierExpr { Name: "__fail" } } => true,
            BlockExpr block => BlockAlwaysDiverges(block.Block),
            ProvideExpr provide => BlockAlwaysDiverges(provide.Body),
            IfExpr ifExpr => BlockAlwaysDiverges(ifExpr.Then)
                && (ifExpr.ElseBlock is not null
                    ? BlockAlwaysDiverges(ifExpr.ElseBlock)
                    : ifExpr.ElseIf is not null && ExprAlwaysDiverges(ifExpr.ElseIf)),
            _ => false,
        };

    private static (
        Dictionary<string, VariableDefinition?> Locals,
        Dictionary<string, BloodType?> Variables,
        HashSet<string> MutableStringLocals) SnapshotScope(
        MethodContext context)
    {
        var locals = new Dictionary<string, VariableDefinition?>(StringComparer.Ordinal);
        foreach (var (name, local) in context.Locals)
        {
            locals[name] = local;
        }

        var variables = new Dictionary<string, BloodType?>(StringComparer.Ordinal);
        foreach (var (name, type) in context.Variables)
        {
            variables[name] = type;
        }

        return (locals, variables, new HashSet<string>(context.MutableStringLocals, StringComparer.Ordinal));
    }

    private static void RestoreScope(
        MethodContext context,
        (
            Dictionary<string, VariableDefinition?> Locals,
            Dictionary<string, BloodType?> Variables,
            HashSet<string> MutableStringLocals) scope)
    {
        context.Locals.Clear();
        foreach (var (name, local) in scope.Locals)
        {
            if (local is not null)
            {
                context.Locals[name] = local;
            }
        }

        context.Variables.Clear();
        foreach (var (name, type) in scope.Variables)
        {
            if (type is not null)
            {
                context.Variables[name] = type;
            }
        }

        context.MutableStringLocals.Clear();
        context.MutableStringLocals.UnionWith(scope.MutableStringLocals);
    }

    private BloodType InferMatch(MatchExpr match, MethodContext context, BloodType? expected)
    {
        var valueType = InferExpr(match.Value, context);
        BloodType? first = null;
        foreach (var arm in match.Arms)
        {
            var bindings = CollectPatternBindings(arm.Pattern, valueType, context.Namespace, PatternRole.Test);
            var saved = new Dictionary<string, BloodType?>(StringComparer.Ordinal);
            foreach (var (name, type) in bindings)
            {
                saved[name] = context.Variables.TryGetValue(name, out var previous) ? previous : null;
                context.Variables[name] = type;
            }

            try
            {
                if (arm.Guard is not null)
                {
                    InferExpr(arm.Guard, context, BloodType.Bool);
                }

                var armDiverges = arm.Body is BlockExpr armBlock
                    ? BlockAlwaysDiverges(armBlock.Block)
                    : ExprAlwaysDiverges(arm.Body);
                var armType = arm.Body is BlockExpr block
                    ? InferBlock(block.Block, context, expected)
                    : InferExpr(arm.Body, context, expected);
                if (armDiverges)
                {
                    continue;
                }
                first ??= armType;
                if (first.Kind == BloodTypeKind.Unit || armType.Kind == BloodTypeKind.Unit)
                {
                    return BloodType.Unit;
                }
            }
            finally
            {
                foreach (var (name, previous) in saved)
                {
                    if (previous is null)
                    {
                        context.Variables.Remove(name);
                    }
                    else
                    {
                        context.Variables[name] = previous;
                    }
                }
            }
        }

        return expected ?? first ?? BloodType.Unit;
    }

    private enum PatternRole
    {
        Bind,
        Test,
    }

    private Dictionary<string, BloodType> CollectPatternBindings(
        PatternNode pattern,
        BloodType valueType,
        string ns,
        PatternRole role)
    {
        var bindings = new Dictionary<string, BloodType>(StringComparer.Ordinal);
        CollectPatternBindings(pattern, valueType, ns, role, bindings);
        return bindings;
    }

    private void CollectPatternBindings(
        PatternNode pattern,
        BloodType valueType,
        string ns,
        PatternRole role,
        Dictionary<string, BloodType> bindings)
    {
        switch (pattern)
        {
            case IdentifierPattern { Name: not "_" } id:
                if (role == PatternRole.Test
                    && (IsBareEnumVariantPattern(valueType, id.Name)
                        || IsBareConstantPatternName(id.Name) && TryResolveConst(id.Name, ns, out _)))
                {
                    break;
                }

                bindings[id.Name] = valueType;
                break;
            case VariantPattern variant:
                if (variant.Variant == "tuple"
                    && valueType.ClrType is { IsGenericType: true }
                    && valueType.ClrType.FullName?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) == true)
                {
                    var index = 0;
                    foreach (var (_, subPattern) in variant.Fields)
                    {
                        var itemType = TupleElementType(valueType, index);
                        CollectPatternBindings(subPattern, itemType, ns, role, bindings);
                        index++;
                    }

                    break;
                }

                if (TryResolvePatternStruct(PatternTypeName(variant), valueType, ns, out var patternStruct))
                {
                    foreach (var (name, subPattern) in variant.Fields)
                    {
                        if (patternStruct.Fields.TryGetValue(name, out var field))
                        {
                            CollectPatternBindings(subPattern, field.Type, ns, role, bindings);
                        }
                    }
                }
                else if (valueType.Kind == BloodTypeKind.User
                    && _types.TryGetValue(valueType.Name, out var info)
                    && info.Enum is not null
                    && info.Variants.TryGetValue(variant.Variant, out var variantInfo))
                {
                    foreach (var (name, subPattern) in variant.Fields)
                    {
                        if (variantInfo.Fields.TryGetValue(name, out var field))
                        {
                            CollectPatternBindings(subPattern, field.Type, ns, role, bindings);
                        }
                    }
                }
                else if (valueType.Kind == BloodTypeKind.Option && variant.Variant == "Some")
                {
                    foreach (var (_, subPattern) in variant.Fields)
                    {
                        CollectPatternBindings(subPattern, valueType.Args[0], ns, role, bindings);
                    }
                }
                else if (valueType.Kind == BloodTypeKind.Result && variant.Variant is "Ok" or "Err")
                {
                    var payloadType = valueType.Args[variant.Variant == "Ok" ? 0 : 1];
                    foreach (var (_, subPattern) in variant.Fields)
                    {
                        CollectPatternBindings(subPattern, payloadType, ns, role, bindings);
                    }
                }

                break;
            case OrPattern orPattern:
                Dictionary<string, BloodType>? merged = null;
                foreach (var alternative in orPattern.Alternatives)
                {
                    var alternativeBindings = new Dictionary<string, BloodType>(StringComparer.Ordinal);
                    CollectPatternBindings(alternative, valueType, ns, role, alternativeBindings);
                    if (merged is null)
                    {
                        merged = alternativeBindings;
                    }
                    else
                    {
                        foreach (var name in merged.Keys.ToList())
                        {
                            if (!alternativeBindings.ContainsKey(name))
                            {
                                merged.Remove(name);
                            }
                            else
                            {
                                merged[name] = alternativeBindings[name];
                            }
                        }
                    }
                }

                if (merged is not null)
                {
                    foreach (var pair in merged)
                    {
                        bindings[pair.Key] = pair.Value;
                    }
                }

                break;
        }
    }

    private BloodType InferLoopExpr(LoopExpr loop, MethodContext context, BloodType? expected)
    {
        if (expected is not null && expected.Kind != BloodTypeKind.Unit)
        {
            return expected;
        }

        var saved = new Dictionary<string, BloodType?>(StringComparer.Ordinal);
        if (loop.Bindings is not null)
        {
            foreach (var binding in loop.Bindings)
            {
                saved[binding.Name] = context.Variables.TryGetValue(binding.Name, out var previous) ? previous : null;
                var type = binding.Type is null
                    ? InferExpr(binding.Init, context)
                    : ResolveType(binding.Type, context.Namespace, context.Function.TypeBindings);
                context.Variables[binding.Name] = type;
            }
        }

        try
        {
            return FindBreakType(loop.Body, context) ?? BloodType.Unit;
        }
        finally
        {
            foreach (var (name, previous) in saved)
            {
                if (previous is null)
                {
                    context.Variables.Remove(name);
                }
                else
                {
                    context.Variables[name] = previous;
                }
            }
        }
    }

    private BloodType? FindBreakType(BlockStmt block, MethodContext context)
    {
        foreach (var statement in block.Statements)
        {
            var type = FindBreakType(statement, context);
            if (type is not null)
            {
                return type;
            }
        }

        return null;
    }

    private BloodType? FindBreakType(Stmt statement, MethodContext context) =>
        statement switch
        {
            BreakStmt { Value: not null } brk => InferExpr(brk.Value, context),
            BlockStmt block => FindBreakType(block, context),
            ExprStmt exprStmt => FindBreakType(exprStmt.Expression, context),
            LetStmt letStmt => FindBreakType(letStmt.Value, context),
            ReturnStmt { Value: not null } ret => FindBreakType(ret.Value, context),
            WhilePatternStmt patternLoop => FindBreakType(patternLoop.Value, context),
            _ => null,
        };

    private BloodType? FindBreakType(Expr expr, MethodContext context) =>
        expr switch
        {
            IfExpr ifExpr => FindBreakType(ifExpr.Then, context)
                ?? (ifExpr.ElseBlock is not null ? FindBreakType(ifExpr.ElseBlock, context) : null)
                ?? (ifExpr.ElseIf is not null ? FindBreakType(ifExpr.ElseIf, context) : null),
            MatchExpr matchExpr => FindBreakInArms(matchExpr.Arms, context),
            BlockExpr blockExpr => FindBreakType(blockExpr.Block, context),
            TryExpr tryExpr => FindBreakType(tryExpr.Body, context)
                ?? (tryExpr.CatchBlock is not null ? FindBreakType(tryExpr.CatchBlock, context) : null)
                ?? (tryExpr.FinallyBlock is not null ? FindBreakType(tryExpr.FinallyBlock, context) : null),
            ProvideExpr provideExpr => FindBreakType(provideExpr.Body, context),
            ForExpr forExpr => FindBreakType(forExpr.Body, context),
            AssignExpr assignExpr => FindBreakType(assignExpr.Value, context),
            BinaryExpr binaryExpr => FindBreakType(binaryExpr.Left, context) ?? FindBreakType(binaryExpr.Right, context),
            UnaryExpr unaryExpr => FindBreakType(unaryExpr.Operand, context),
            CallExpr callExpr => FindBreakType(callExpr.Target, context)
                ?? callExpr.Arguments.Select(a => FindBreakType(a, context)).FirstOrDefault(t => t is not null),
            _ => null,
        };

    private BloodType? FindBreakInArms(List<MatchArm> arms, MethodContext context)
    {
        foreach (var arm in arms)
        {
            var type = arm.Body is BlockExpr blockExpr
                ? FindBreakType(blockExpr.Block, context)
                : FindBreakType(arm.Body, context);
            if (type is not null)
            {
                return type;
            }
        }

        return null;
    }

    private BloodType EmitLoopExpr(LoopExpr loop, BloodType? expected, MethodContext context)
    {
        var resultType = expected ?? InferLoopExpr(loop, context, null);
        if (resultType.Kind == BloodTypeKind.Unit)
        {
            EmitLoopCore(loop.Body, loop.Bindings, null, null, context);
            return BloodType.Unit;
        }

        var resultLocal = NewTemp(resultType, context);
        EmitLoopCore(loop.Body, loop.Bindings, resultType, resultLocal, context);
        context.IL.Emit(OpCodes.Ldloc, resultLocal);
        return resultType;
    }

    private BloodType EmitForExpr(ForExpr loop, BloodType? expected, MethodContext context)
    {
        var resultType = InferForExpr(loop, context, expected);
        if (resultType.Kind == BloodTypeKind.Unit)
        {
            EmitForCore(
                loop.Binding,
                loop.Iterable,
                loop.Body,
                loop.ElseBlock,
                loop.BindingType,
                loop.Pattern,
                null,
                null,
                context);
            return BloodType.Unit;
        }

        var resultLocal = NewTemp(resultType, context);
        EmitForCore(
            loop.Binding,
            loop.Iterable,
            loop.Body,
            loop.ElseBlock,
            loop.BindingType,
            loop.Pattern,
            resultType,
            resultLocal,
            context);
        context.IL.Emit(OpCodes.Ldloc, resultLocal);
        return resultType;
    }

    private BloodType InferForExpr(ForExpr loop, MethodContext context, BloodType? expected)
    {
        if (expected is not null && expected.Kind != BloodTypeKind.Unit)
        {
            return expected;
        }

        var breakType = FindBreakType(loop.Body, context);
        if (breakType is not null)
        {
            return breakType;
        }

        return loop.ElseBlock is null
            ? BloodType.Unit
            : InferBlock(loop.ElseBlock, context, expected);
    }

    private BloodType InferTaggedString(TaggedStringExpr tagged, MethodContext context, BloodType? expected)
    {
        var segments = ParseStringSegments(
            tagged.Literal.RawText,
            context,
            tagged.Literal.IsRaw,
            preserveEmptyLiterals: true);
        var holes = segments.Count - segments.OfType<string>().Count();
        var staticBytes = segments.OfType<string>().Sum(Encoding.UTF8.GetByteCount);
        var beginCall = new CallExpr(
            new IdentifierExpr(tagged.Tag + ".begin"),
            [],
            [U64Literal(holes), U64Literal(staticBytes)]);
        var builderType = InferExpr(beginCall, context, expected);
        if (TryResolveFunction(builderType.Name + ".finish", context.Namespace, out var finish))
        {
            return finish.ReturnType;
        }

        throw new InvalidOperationException(
            $"tagged string `{tagged.Tag}` does not resolve `{builderType.Name}.finish`");
    }

    private BloodType EmitTaggedString(TaggedStringExpr tagged, BloodType? expected, MethodContext context)
    {
        var segments = ParseStringSegments(
            tagged.Literal.RawText,
            context,
            tagged.Literal.IsRaw,
            preserveEmptyLiterals: true);
        var holes = segments.Count - segments.OfType<string>().Count();
        var staticBytes = segments.OfType<string>().Sum(Encoding.UTF8.GetByteCount);
        var beginCall = new CallExpr(
            new IdentifierExpr(tagged.Tag + ".begin"),
            [],
            [U64Literal(holes), U64Literal(staticBytes)]);
        var builderType = EmitExpr(beginCall, null, context);
        var builderLocal = NewTemp(builderType, context);
        context.IL.Emit(OpCodes.Stloc, builderLocal);
        var tempName = "__tagged_builder_" + context.TempCounter++;
        var previousLocal = context.Locals.TryGetValue(tempName, out var existingLocal) ? existingLocal : null;
        var previousType = context.Variables.TryGetValue(tempName, out var existingType) ? existingType : null;
        context.Locals[tempName] = builderLocal;
        context.Variables[tempName] = builderType;
        try
        {
            foreach (var segment in segments)
            {
                if (segment is string text)
                {
                    var litCall = new CallExpr(
                        new IdentifierExpr(builderType.Name + ".lit"),
                        [],
                        [
                            new IdentifierExpr(tempName),
                            new LiteralExpr(text, "", TokenKind.String),
                        ]);
                    EmitCallAndDiscardValue(litCall, context);
                }
                else
                {
                    var valCall = new CallExpr(
                        new IdentifierExpr(builderType.Name + ".val"),
                        [],
                        [new IdentifierExpr(tempName), (Expr)segment]);
                    EmitCallAndDiscardValue(valCall, context);
                }
            }

            var finishCall = new CallExpr(
                new IdentifierExpr(builderType.Name + ".finish"),
                [],
                [new IdentifierExpr(tempName)]);
            return EmitExpr(finishCall, expected, context);
        }
        finally
        {
            if (previousLocal is null)
            {
                context.Locals.Remove(tempName);
            }
            else
            {
                context.Locals[tempName] = previousLocal;
            }

            if (previousType is null)
            {
                context.Variables.Remove(tempName);
            }
            else
            {
                context.Variables[tempName] = previousType;
            }
        }
    }

    private void EmitCallAndDiscardValue(CallExpr call, MethodContext context)
    {
        var type = EmitExpr(call, null, context);
        if (type.Kind != BloodTypeKind.Unit)
        {
            context.IL.Emit(OpCodes.Pop);
        }
    }

    private static LiteralExpr U64Literal(int value) =>
        new(null, value.ToString(CultureInfo.InvariantCulture) + "u64", TokenKind.Int);

    private BloodType EmitIntrinsicStub(IntrinsicExpr intrinsic, MethodContext context)
    {
        context.IL.Emit(OpCodes.Ldstr, $"@intrinsic(\"{intrinsic.Name}\") is not supported by blood-dotnet");
        context.IL.Emit(OpCodes.Newobj, _module.ImportReference(
            typeof(NotSupportedException).GetConstructor([typeof(string)])!));
        context.IL.Emit(OpCodes.Throw);
        return BloodType.Unit;
    }

    private BloodType EmitReturnExpression(ReturnExpr ret, MethodContext context)
    {
        EmitReturn(new ReturnStmt(ret.Value), context);
        return BloodType.Unit;
    }

    private BloodType InferIdentifier(string name, MethodContext context, BloodType? expected)
    {
        if (context.Variables.TryGetValue(name, out var local))
        {
            return local;
        }

        if (name == "__propagate")
        {
            return BloodType.Unit;
        }

        if (TryResolveExpectedEnumVariant(name, expected, out var expectedEnum))
        {
            return new BloodType(BloodTypeKind.User, expectedEnum.FullName);
        }

        if (TryResolveExpectedDotnetEnumVariant(name, expected, out _))
        {
            return expected!;
        }

        if (IsOptionNoneName(name))
        {
            return expected is { Kind: BloodTypeKind.Option }
                ? expected
                : new BloodType(BloodTypeKind.Option, "Option", [BloodType.Any], BloodType.Any);
        }

        if (name == "std.enc.HEX_VALUES")
        {
            return HexValuesType();
        }

        if (TryInferBuiltinConstant(name, out var builtinConstantType))
        {
            return builtinConstantType;
        }

        if (TryResolveConst(name, context.Namespace, out var constant))
        {
            return ResolveType(constant.Type, constant.Namespace) is { Kind: not BloodTypeKind.Unit } declared
                ? declared
                : InferExpr(constant.Value, context);
        }

        if (TryResolveEnumVariantPath(name, context.Namespace, out var enumInfo, out _))
        {
            return new BloodType(BloodTypeKind.User, enumInfo.FullName);
        }

        if (TryResolveFunction(name, context.Namespace, out var function))
        {
            return MakeFunctionBloodType(function.ParameterTypes, function.ReturnType);
        }

        if (name.Contains('.') && TrySplitDotnetTypeMember(name, out var dotnetType, out var dotnetMember))
        {
            var property = _resolver.ResolveProperty(dotnetType, dotnetMember, isStatic: true);
            if (property is not null)
            {
                return TypeSystem.FromClrType(property.PropertyType);
            }

            var field = _resolver.ResolveField(dotnetType, dotnetMember, isStatic: true);
            if (field is not null)
            {
                return TypeSystem.FromClrType(field.FieldType);
            }
        }

        if (name.Contains('.')
            && TryResolveDotnetMemberChain(name, out _, out var chainValueType))
        {
            return TypeSystem.FromClrType(chainValueType);
        }

        if (TryDesugarDottedValue(name, context, out var value))
        {
            return InferExpr(value, context, expected);
        }

        throw new InvalidOperationException($"unknown Blood name `{name}`");
    }

    private BloodType EmitExpr(Expr expr, BloodType? expected, MethodContext context)
    {
        BloodType actual = expr switch
        {
            LiteralExpr literal => EmitLiteral(literal, expected, context.IL),
            StringExpr stringExpr => EmitStringExpr(stringExpr, context),
            TaggedStringExpr tagged => EmitTaggedString(tagged, expected, context),
            IdentifierExpr identifier => EmitIdentifier(identifier.Name, expected, context),
            NamedArgExpr named => EmitExpr(named.Value, expected, context),
            ReturnExpr ret => EmitReturnExpression(ret, context),
            UnaryExpr unary => EmitUnary(unary, expected, context),
            BinaryExpr binary => EmitBinary(binary, expected, context),
            IsPatternExpr isPattern => EmitIsPattern(isPattern, context),
            AssertExpr assert => EmitAssertExpr(assert, context),
            AssignExpr assign => EmitAssign(assign, context),
            CastExpr cast => EmitCast(cast, context),
            CallExpr call => EmitCall(call, expected, context),
            MemberExpr member => EmitMember(member, expected, context),
            IndexExpr index => EmitIndex(index, context),
            ArrayExpr array => EmitArrayExpr(array, expected, context),
            ComprehensionExpr comprehension => EmitComprehension(comprehension, expected, context),
            TupleExpr tuple => EmitTupleExpr(tuple, expected, context),
            StructLiteralExpr structLiteral => EmitStructLiteral(structLiteral, expected, context),
            BlockExpr block => EmitBlockValue(block.Block, expected, context),
            IfExpr ifExpr => EmitIf(ifExpr, expected, context),
            MatchExpr match => EmitMatch(match, expected, context),
            ProvideExpr provide => EmitBlockValue(provide.Body, expected, context),
            TryExpr tryExpr => EmitTryExpr(tryExpr, expected, context),
            TryValueExpr tryValue => EmitTryValueExpr(tryValue, context),
            CatchExpr catchExpr => EmitTryExpr(
                new TryExpr(new BlockStmt([new ExprStmt(catchExpr.Value)]), CatchArms: catchExpr.Arms),
                expected,
                context),
            ClosureExpr closure => EmitClosure(closure, expected, context),
            LoopExpr loopExpr => EmitLoopExpr(loopExpr, expected, context),
            ForExpr forExpr => EmitForExpr(forExpr, expected, context),
            IntrinsicExpr intrinsic => EmitIntrinsicStub(intrinsic, context),
            PostfixExpr postfix => EmitPostfix(postfix, expected, context),
            RangeExpr => throw new InvalidOperationException(
                $"range expressions are only supported in `for` loops or slices (in `{context.Function.Key}`)"),
            _ => throw new InvalidOperationException($"unsupported expression `{expr.GetType().Name}`"),
        };

        if (expr is ReturnExpr)
        {
            return actual;
        }

        if (expected is not null && expected.Kind != BloodTypeKind.Unit)
        {
            if (actual.Kind == BloodTypeKind.Unit)
            {
                EmitDefault(expected, context.IL);
                return expected;
            }

            if (actual.Kind != expected.Kind || actual.Name != expected.Name)
            {
                EmitConvert(actual, expected, context.IL);
                return expected;
            }
        }

        return actual;
    }

    private BloodType EmitLiteral(LiteralExpr literal, BloodType? expected, ILProcessor il)
    {
        if (literal.Kind == TokenKind.Char)
        {
            var type = InferLiteral(literal, expected);
            EmitIntegerConstant((ulong)CharCodePoint(literal), type, il);
            return type;
        }

        if (literal.Kind == TokenKind.Int)
        {
            var type = InferLiteral(literal, expected);
            var (raw, suffix) = SplitLiteral(literal.RawText);
            var value = ParseUnsigned(raw);
            if (type.IsFloat)
            {
                EmitFloatConstant(value, type, il);
            }
            else
            {
                EmitIntegerConstant(value, type, il);
            }

            return type;
        }

        if (literal.Kind == TokenKind.Float)
        {
            var type = InferLiteral(literal, expected);
            var (raw, _) = SplitLiteral(literal.RawText);
            var value = double.Parse(raw.Replace("_", "", StringComparison.Ordinal), CultureInfo.InvariantCulture);
            EmitFloatConstant(value, type, il);
            return type;
        }

        if (literal.Value is bool boolValue)
        {
            il.Emit(boolValue ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            return BloodType.Bool;
        }

        if (literal.Value is string text)
        {
            il.Emit(OpCodes.Ldstr, text);
            return BloodType.Str;
        }

        return BloodType.Unit;
    }

    private static int CharCodePoint(LiteralExpr literal)
    {
        var text = literal.Value as string ?? "";
        return text.Length == 0 ? 0 : Rune.GetRuneAt(text, 0).Value;
    }

    private BloodType EmitIdentifier(string name, BloodType? expected, MethodContext context)
    {
        if (name == "__propagate" && context.ActiveExceptionLocal is not null)
        {
            context.IL.Emit(OpCodes.Ldloc, context.ActiveExceptionLocal);
            context.IL.Emit(OpCodes.Throw);
            return BloodType.Unit;
        }

        if (context.CaptureCells.TryGetValue(name, out var cell))
        {
            context.IL.Emit(OpCodes.Ldloc, cell.BoxLocal);
            context.IL.Emit(OpCodes.Ldfld, cell.ValueField);
            EmitConvert(BloodType.Any, cell.Type, context.IL);
            return cell.Type;
        }

        if (context.Locals.TryGetValue(name, out var local))
        {
            context.IL.Emit(OpCodes.Ldloc, local);
            if (context.MutableStringLocals.Contains(name))
            {
                EmitStringBuilderToString(context.IL);
            }

            return context.Variables[name];
        }

        if (context.Parameters.TryGetValue(name, out var index))
        {
            context.IL.Emit(OpCodes.Ldarg, context.Method.Parameters[index]);
            if (IsByRefParameter(context.Function, index))
            {
                context.IL.Emit(OpCodes.Ldobj, TypeRef(context.Function.ParameterTypes[index]));
            }

            if (context.MutableStringLocals.Contains(name))
            {
                EmitStringBuilderToString(context.IL);
            }

            return context.Variables[name];
        }

        if (TryResolveExpectedEnumVariant(name, expected, out var expectedEnum, out var expectedVariant))
        {
            return EmitEnumVariant(expectedEnum, expectedVariant, [], context.IL);
        }

        if (TryResolveExpectedDotnetEnumVariant(name, expected, out var dotnetEnumField))
        {
            EmitDotnetEnumConstant(expected!, dotnetEnumField, context.IL);
            return expected!;
        }

        if (IsOptionNoneName(name))
        {
            var optionType = expected is { Kind: BloodTypeKind.Option }
                ? expected
                : new BloodType(BloodTypeKind.Option, "Option", [BloodType.Any], BloodType.Any);
            EmitGenericHelper("None", [optionType.Args[0]], context.IL);
            return optionType;
        }

        if (name == "std.enc.HEX_VALUES")
        {
            context.IL.Emit(OpCodes.Ldsfld, _module.ImportReference(
                typeof(Helpers).GetField(nameof(Helpers.HexValues))!));
            return HexValuesType();
        }

        if (TryEmitBuiltinConstant(name, context.IL, out var builtinConstantType))
        {
            return builtinConstantType;
        }

        if (TryResolveConst(name, context.Namespace, out var constant))
        {
            var target = constant.Type is null ? null : ResolveType(constant.Type, constant.Namespace);
            return EmitConstantExpr(constant.Value, constant.Namespace, target, context.IL);
        }

        if (TryResolveEnumVariantPath(name, context.Namespace, out var enumInfo, out var variant))
        {
            return EmitEnumVariant(enumInfo, variant, [], context.IL);
        }

        if (TryResolveFunction(name, context.Namespace, out var function))
        {
            var functionType = expected is { Kind: BloodTypeKind.Function }
                ? expected
                : MakeFunctionBloodType(function.ParameterTypes, function.ReturnType);
            if (functionType.ClrType is null)
            {
                throw new InvalidOperationException($"function `{function.Key}` has no delegate type");
            }

            context.IL.Emit(OpCodes.Ldnull);
            context.IL.Emit(OpCodes.Ldftn, function.Method);
            context.IL.Emit(OpCodes.Newobj, DelegateCtorRef(functionType));
            return functionType;
        }

        if (_resolver.TryResolveType(name, out _))
        {
            throw new InvalidOperationException($"`.NET type `{name}` is not a value");
        }

        if (name.Contains('.') && TrySplitDotnetTypeMember(name, out var dotnetType, out var dotnetMember))
        {
            return EmitDotnetStaticMember(dotnetType, dotnetMember, context.IL);
        }

        if (name.Contains('.')
            && TryResolveDotnetMemberChain(name, out var chainSteps, out var chainValueType))
        {
            EmitDotnetMemberChain(chainSteps, context);
            return TypeSystem.FromClrType(chainValueType);
        }

        if (TryDesugarDottedValue(name, context, out var value))
        {
            return EmitExpr(value, expected, context);
        }

        throw new InvalidOperationException($"unknown Blood value `{name}`");
    }

    private bool TryResolveExpectedEnumVariant(
        string name,
        BloodType? expected,
        out BloodTypeInfo enumInfo)
    {
        if (TryResolveExpectedEnumVariant(name, expected, out var resolvedEnum, out _))
        {
            enumInfo = resolvedEnum;
            return true;
        }

        enumInfo = null!;
        return false;
    }

    private bool TryResolveExpectedEnumVariant(
        string name,
        BloodType? expected,
        out BloodTypeInfo enumInfo,
        out VariantInfo variant)
    {
        if (expected is { Kind: BloodTypeKind.User }
            && _types.TryGetValue(expected.Name, out var resolvedEnum)
            && resolvedEnum.Enum is not null)
        {
            var variantName = name.StartsWith('.') ? name[1..] : name;
            if (variantName.Length > 0 && resolvedEnum.Variants.TryGetValue(variantName, out variant!))
            {
                enumInfo = resolvedEnum;
                return true;
            }
        }

        enumInfo = null!;
        variant = null!;
        return false;
    }

    private static bool TryResolveExpectedDotnetEnumVariant(
        string name,
        BloodType? expected,
        out FieldInfo field)
    {
        if (expected is { Kind: BloodTypeKind.Dotnet, ClrType.IsEnum: true })
        {
            var variantName = name.StartsWith('.') ? name[1..] : name;
            field = expected.ClrType.GetField(
                variantName,
                BindingFlags.Public | BindingFlags.Static)!;
            return field is not null && field.IsLiteral;
        }

        field = null!;
        return false;
    }

    private void EmitDotnetEnumConstant(BloodType enumType, FieldInfo field, ILProcessor il)
    {
        var underlying = TypeSystem.FromClrType(Enum.GetUnderlyingType(enumType.ClrType!));
        var raw = field.GetRawConstantValue()!;
        var value = raw switch
        {
            ulong v => v,
            long v => unchecked((ulong)v),
            uint v => v,
            int v => unchecked((ulong)v),
            ushort v => v,
            short v => unchecked((ulong)v),
            byte v => v,
            sbyte v => unchecked((ulong)v),
            _ => Convert.ToUInt64(raw, CultureInfo.InvariantCulture),
        };
        EmitIntegerConstant(value, underlying, il);
    }

    private bool TryDesugarDottedValue(string name, MethodContext context, out Expr value)
    {
        for (var dot = name.LastIndexOf('.'); dot > 0; dot = name.LastIndexOf('.', dot - 1))
        {
            var prefix = name[..dot];
            if (!context.Variables.ContainsKey(prefix)
                && !TryResolveConst(prefix, context.Namespace, out _)
                && !TryGetBuiltinConstant(prefix, out _, out _)
                && !TryGetFloatConstant(prefix, out _, out _))
            {
                continue;
            }

            Expr current = new IdentifierExpr(prefix);
            foreach (var segment in name[(dot + 1)..].Split('.'))
            {
                current = new MemberExpr(current, segment);
            }

            value = current;
            return true;
        }

        value = null!;
        return false;
    }

    private BloodType EmitUnary(UnaryExpr unary, BloodType? expected, MethodContext context)
    {
        if (unary.Operator == "!")
        {
            var type = EmitExpr(unary.Operand, BloodType.Bool, context);
            EmitConvert(type, BloodType.Bool, context.IL);
            context.IL.Emit(OpCodes.Ldc_I4_0);
            context.IL.Emit(OpCodes.Ceq);
            return BloodType.Bool;
        }

        var operandType = EmitExpr(unary.Operand, expected is { IsNumeric: true } ? expected : null, context);
        if (unary.Operator == "-")
        {
            context.IL.Emit(OpCodes.Neg);
        }
        else if (unary.Operator == "~")
        {
            context.IL.Emit(OpCodes.Not);
        }

        return operandType;
    }

    private BloodType EmitIsPattern(IsPatternExpr isPattern, MethodContext context)
    {
        var valueType = EmitExpr(isPattern.Value, null, context);
        var valueLocal = NewTemp(valueType, context);
        context.IL.Emit(OpCodes.Stloc, valueLocal);
        var failed = Instruction.Create(OpCodes.Nop);
        var end = Instruction.Create(OpCodes.Nop);
        EmitPatternTest(isPattern.Pattern, valueType, valueLocal, context, failed, PatternRole.Test);
        context.IL.Emit(OpCodes.Ldc_I4_1);
        context.IL.Emit(OpCodes.Br, end);
        context.IL.Append(failed);
        context.IL.Emit(OpCodes.Ldc_I4_0);
        context.IL.Append(end);
        return BloodType.Bool;
    }

    private BloodType EmitAssertExpr(AssertExpr assert, MethodContext context)
    {
        var type = EmitExpr(assert.Condition, BloodType.Bool, context);
        EmitConvert(type, BloodType.Bool, context.IL);
        context.IL.Emit(OpCodes.Ldstr, $"assertion failed in `{context.Function.Key}`: {assert.Condition}");
        context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.Assert))!));
        return BloodType.Unit;
    }

    private BloodType EmitBinary(BinaryExpr binary, BloodType? expected, MethodContext context)
    {
        if (binary.Operator == "??")
        {
            return EmitCoalesce(binary, context);
        }

        if (binary.Operator is "&&" or "||")
        {
            return EmitLogical(binary, context);
        }

        if (binary.Operator is "==" or "!=")
        {
            var (leftType, rightType, _) = InferBinaryOperands(binary.Left, binary.Right, context, null);
            if (TryEmitByteSimdBinary(binary, leftType, rightType, context, out var byteComparison))
            {
                return byteComparison;
            }

            if (leftType.Kind == BloodTypeKind.Str || rightType.Kind == BloodTypeKind.Str)
            {
                EmitExpr(binary.Left, BloodType.Str, context);
                EmitExpr(binary.Right, BloodType.Str, context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(string).GetMethod(nameof(string.Equals), [typeof(string), typeof(string)])!));
                if (binary.Operator == "!=")
                {
                    context.IL.Emit(OpCodes.Ldc_I4_0);
                    context.IL.Emit(OpCodes.Ceq);
                }

                return BloodType.Bool;
            }

            if (leftType.Kind == BloodTypeKind.Any || rightType.Kind == BloodTypeKind.Any)
            {
                var actualLeft = EmitExpr(binary.Left, BloodType.Any, context);
                EmitConvert(actualLeft, BloodType.Any, context.IL);
                var actualRight = EmitExpr(binary.Right, BloodType.Any, context);
                EmitConvert(actualRight, BloodType.Any, context.IL);
                EmitGenericHelper("ValueEquals", [BloodType.Any], context.IL);
                if (binary.Operator == "!=")
                {
                    context.IL.Emit(OpCodes.Ldc_I4_0);
                    context.IL.Emit(OpCodes.Ceq);
                }

                return BloodType.Bool;
            }

            if (IsByteSliceComparison(leftType, rightType))
            {
                var sliceType = TypeSystem.FromClrType(typeof(ByteSlice));
                var actualLeft = EmitExpr(binary.Left, sliceType, context);
                EmitConvert(actualLeft, sliceType, context.IL);
                var actualRight = EmitExpr(binary.Right, sliceType, context);
                EmitConvert(actualRight, sliceType, context.IL);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.ByteSliceEquals))!));
                if (binary.Operator == "!=")
                {
                    context.IL.Emit(OpCodes.Ldc_I4_0);
                    context.IL.Emit(OpCodes.Ceq);
                }

                return BloodType.Bool;
            }

            var tupleEquality = IsValueTupleType(leftType.ClrType)
                && IsValueTupleType(rightType.ClrType)
                && leftType.Args.Count == rightType.Args.Count;
            if ((leftType.Kind == rightType.Kind
                    && (leftType.Name == rightType.Name || leftType.Kind == BloodTypeKind.Array)
                    && leftType.Kind is BloodTypeKind.User or BloodTypeKind.Vec or BloodTypeKind.Option
                        or BloodTypeKind.Result or BloodTypeKind.Array)
                || (IsSetType(leftType) && IsSetType(rightType))
                || tupleEquality)
            {
                var actualLeft = EmitExpr(binary.Left, leftType, context);
                EmitConvert(actualLeft, leftType, context.IL);
                var actualRight = EmitExpr(binary.Right, leftType, context);
                EmitConvert(actualRight, leftType, context.IL);
                if (leftType.Kind == BloodTypeKind.User
                    && TryResolveTraitMethod("std.Eq.eq", leftType, out var eqFunction))
                {
                    context.IL.Emit(OpCodes.Call, eqFunction.Method);
                }
                else
                {
                    EmitGenericHelper("ValueEquals", [leftType], context.IL);
                }

                if (binary.Operator == "!=")
                {
                    context.IL.Emit(OpCodes.Ldc_I4_0);
                    context.IL.Emit(OpCodes.Ceq);
                }

                return BloodType.Bool;
            }

            var common = CommonComparableType(leftType, rightType);
            EmitExpr(binary.Left, common, context);
            try
            {
                EmitExpr(binary.Right, common, context);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException(
                    $"in `{context.Function.Key}` comparing `{binary.Left}` with `{binary.Right}`: {ex.Message}",
                    ex);
            }
            EmitComparison(binary.Operator, common, context.IL);
            return BloodType.Bool;
        }

        if (binary.Operator is "<" or "<=" or ">" or ">=")
        {
            var (_, _, orderedCommon) = InferBinaryOperands(binary.Left, binary.Right, context, null);
            var leftActual = EmitExpr(binary.Left, orderedCommon, context);
            EmitConvert(leftActual, orderedCommon, context.IL);
            var rightActual = EmitExpr(binary.Right, orderedCommon, context);
            EmitConvert(rightActual, orderedCommon, context.IL);
            if (TryGetSimdVector(orderedCommon.ClrType, out var orderedVectorDefinition, out var orderedElement))
            {
                var comparison = binary.Operator switch
                {
                    "<" => "LessThan",
                    "<=" => "LessThanOrEqual",
                    ">" => "GreaterThan",
                    _ => "GreaterThanOrEqual",
                };
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    VectorGenericMethod(orderedVectorDefinition, comparison, orderedElement, 2)));
                return orderedCommon;
            }

            EmitComparison(binary.Operator, orderedCommon, context.IL);
            return BloodType.Bool;
        }

        var (lhs, rhs, arithmeticCommon) = InferBinaryOperands(binary.Left, binary.Right, context, expected);
        if (TryEmitByteSimdBinary(binary, lhs, rhs, context, out var byteOperation))
        {
            return byteOperation;
        }

        if (binary.Operator == "+"
            && (lhs.Kind == BloodTypeKind.Str || rhs.Kind == BloodTypeKind.Str))
        {
            EmitStringValue(binary.Left, context);
            EmitStringValue(binary.Right, context);
            context.IL.Emit(OpCodes.Call, _module.ImportReference(
                typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string)])!));
            return BloodType.Str;
        }

        var resultType = arithmeticCommon;
        var leftValue = EmitExpr(binary.Left, resultType, context);
        EmitConvert(leftValue, resultType, context.IL);
        if (binary.Operator is "<<" or ">>")
        {
            var shiftType = EmitExpr(binary.Right, BloodType.I32, context);
            EmitConvert(shiftType, BloodType.I32, context.IL);
            context.IL.Emit(binary.Operator == "<<"
                ? OpCodes.Shl
                : resultType.IsSignedInteger ? OpCodes.Shr : OpCodes.Shr_Un);
            return resultType;
        }

        var rightValue = EmitExpr(binary.Right, resultType, context);
        EmitConvert(rightValue, resultType, context.IL);

        if (TryGetSimdVector(resultType.ClrType, out var simdVectorDefinition, out var simdElement))
        {
            var operation = binary.Operator switch
            {
                "+" => "Add",
                "-" => "Subtract",
                "*" => "Multiply",
                "/" => "Divide",
                _ => throw new InvalidOperationException(
                    $"unsupported SIMD binary operator `{binary.Operator}`"),
            };
            context.IL.Emit(OpCodes.Call, _module.ImportReference(
                VectorGenericMethod(simdVectorDefinition, operation, simdElement, 2)));
            return resultType;
        }

        var opcode = binary.Operator switch
        {
            "+" => OpCodes.Add,
            "-" => OpCodes.Sub,
            "*" => OpCodes.Mul,
            "/" => resultType.IsSignedInteger || resultType.IsFloat ? OpCodes.Div : OpCodes.Div_Un,
            "%" => resultType.IsSignedInteger || resultType.IsFloat ? OpCodes.Rem : OpCodes.Rem_Un,
            "&" => OpCodes.And,
            "|" => OpCodes.Or,
            "^" => OpCodes.Xor,
            "<<" => OpCodes.Shl,
            ">>" => resultType.IsSignedInteger ? OpCodes.Shr : OpCodes.Shr_Un,
            _ => throw new InvalidOperationException($"unsupported binary operator `{binary.Operator}`"),
        };
        context.IL.Emit(opcode);
        return resultType;
    }

    private BloodType EmitCoalesce(BinaryExpr binary, MethodContext context)
    {
        var leftType = InferExpr(binary.Left, context);
        if (leftType.Kind == BloodTypeKind.Option)
        {
            var element = leftType.Args[0];
            var actualLeft = EmitExpr(binary.Left, leftType, context);
            EmitConvert(actualLeft, leftType, context.IL);
            var temp = NewTemp(leftType, context);
            context.IL.Emit(OpCodes.Stloc, temp);
            var useLeft = Instruction.Create(OpCodes.Nop);
            var end = Instruction.Create(OpCodes.Nop);
            context.IL.Emit(OpCodes.Ldloca, temp);
            context.IL.Emit(OpCodes.Call, RuntimePropertyGetterRef(leftType, nameof(Option<int>.IsSome)));
            context.IL.Emit(OpCodes.Brtrue, useLeft);
            if (binary.Right is ReturnExpr)
            {
                EmitExpr(binary.Right, element, context);
                context.IL.Append(useLeft);
                context.IL.Emit(OpCodes.Ldloca, temp);
                context.IL.Emit(OpCodes.Call, RuntimePropertyGetterRef(leftType, nameof(Option<int>.Value)));
                return element;
            }

            var fallback = EmitExpr(binary.Right, element, context);
            EmitConvert(fallback, element, context.IL);
            context.IL.Emit(OpCodes.Br, end);
            context.IL.Append(useLeft);
            context.IL.Emit(OpCodes.Ldloca, temp);
            context.IL.Emit(OpCodes.Call, RuntimePropertyGetterRef(leftType, nameof(Option<int>.Value)));
            context.IL.Append(end);
            return element;
        }

        if (leftType.Kind == BloodTypeKind.Result)
        {
            var element = leftType.Args[0];
            var actualLeft = EmitExpr(binary.Left, leftType, context);
            EmitConvert(actualLeft, leftType, context.IL);
            var temp = NewTemp(leftType, context);
            context.IL.Emit(OpCodes.Stloc, temp);
            var useLeft = Instruction.Create(OpCodes.Nop);
            var end = Instruction.Create(OpCodes.Nop);
            context.IL.Emit(OpCodes.Ldloca, temp);
            context.IL.Emit(OpCodes.Call, RuntimePropertyGetterRef(leftType, nameof(Result<int, int>.IsOk)));
            context.IL.Emit(OpCodes.Brtrue, useLeft);
            if (binary.Right is ReturnExpr)
            {
                EmitExpr(binary.Right, element, context);
                context.IL.Append(useLeft);
                context.IL.Emit(OpCodes.Ldloca, temp);
                context.IL.Emit(OpCodes.Call, RuntimePropertyGetterRef(leftType, nameof(Result<int, int>.Value)));
                return element;
            }

            var fallback = EmitExpr(binary.Right, element, context);
            EmitConvert(fallback, element, context.IL);
            context.IL.Emit(OpCodes.Br, end);
            context.IL.Append(useLeft);
            context.IL.Emit(OpCodes.Ldloca, temp);
            context.IL.Emit(OpCodes.Call, RuntimePropertyGetterRef(leftType, nameof(Result<int, int>.Value)));
            context.IL.Append(end);
            return element;
        }

        var fallbackResult = NewTemp(leftType, context);
        context.IL.BeginExceptionBlock();
        context.ExceptionDepth++;
        var fallibleLeft = EmitExpr(binary.Left, leftType, context);
        EmitConvert(fallibleLeft, leftType, context.IL);
        context.IL.Emit(OpCodes.Stloc, fallbackResult);
        context.IL.BeginCatchBlock(_module.ImportReference(typeof(Exception)));
        context.IL.Emit(OpCodes.Pop);
        var fallbackValue = EmitExpr(binary.Right, leftType, context);
        if (fallbackValue.Kind != BloodTypeKind.Unit)
        {
            EmitConvert(fallbackValue, leftType, context.IL);
            context.IL.Emit(OpCodes.Stloc, fallbackResult);
        }

        context.ExceptionDepth--;
        context.IL.EndExceptionBlock();
        context.IL.Emit(OpCodes.Ldloc, fallbackResult);
        return leftType;
    }

    private BloodType EmitLogical(BinaryExpr binary, MethodContext context)
    {
        var end = Instruction.Create(OpCodes.Nop);
        var leftType = EmitExpr(binary.Left, BloodType.Bool, context);
        EmitConvert(leftType, BloodType.Bool, context.IL);
        if (binary.Operator == "&&")
        {
            var falseTarget = Instruction.Create(OpCodes.Ldc_I4_0);
            context.IL.Emit(OpCodes.Brfalse, falseTarget);
            var rightType = EmitExpr(binary.Right, BloodType.Bool, context);
            EmitConvert(rightType, BloodType.Bool, context.IL);
            context.IL.Emit(OpCodes.Br, end);
            context.IL.Append(falseTarget);
            context.IL.Emit(OpCodes.Br, end);
        }
        else
        {
            var trueTarget = Instruction.Create(OpCodes.Ldc_I4_1);
            context.IL.Emit(OpCodes.Brtrue, trueTarget);
            var rightType = EmitExpr(binary.Right, BloodType.Bool, context);
            EmitConvert(rightType, BloodType.Bool, context.IL);
            context.IL.Emit(OpCodes.Br, end);
            context.IL.Append(trueTarget);
            context.IL.Emit(OpCodes.Br, end);
        }

        context.IL.Append(end);
        return BloodType.Bool;
    }

    private BloodType EmitAssign(AssignExpr assign, MethodContext context)
    {
        if (assign.Target is IdentifierExpr dotted)
        {
            if (TryDesugarDottedValue(dotted.Name, context, out var desugared))
            {
                return EmitAssign(assign with { Target = desugared }, context);
            }

            if (TrySplitDotnetTypeMember(dotted.Name, out var staticType, out var staticMember))
            {
                if (assign.Operator != "=")
                {
                    throw new InvalidOperationException("compound assignment to .NET static members is not supported");
                }

                var property = _resolver.ResolveProperty(staticType, staticMember, isStatic: true);
                if (property?.SetMethod is not null)
                {
                    var propertyType = TypeSystem.FromClrType(property.PropertyType);
                    var valueType = EmitExpr(assign.Value, propertyType, context);
                    EmitConvert(valueType, propertyType, context.IL);
                    var temp = NewTemp(propertyType, context);
                    context.IL.Emit(OpCodes.Stloc, temp);
                    context.IL.Emit(OpCodes.Ldloc, temp);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(property.SetMethod));
                    context.IL.Emit(OpCodes.Ldloc, temp);
                    return propertyType;
                }

                var field = _resolver.ResolveField(staticType, staticMember, isStatic: true);
                if (field is not null && !field.IsInitOnly && !field.IsLiteral)
                {
                    var fieldType = TypeSystem.FromClrType(field.FieldType);
                    var valueType = EmitExpr(assign.Value, fieldType, context);
                    EmitConvert(valueType, fieldType, context.IL);
                    var temp = NewTemp(fieldType, context);
                    context.IL.Emit(OpCodes.Stloc, temp);
                    context.IL.Emit(OpCodes.Ldloc, temp);
                    context.IL.Emit(OpCodes.Stsfld, _module.ImportReference(field));
                    context.IL.Emit(OpCodes.Ldloc, temp);
                    return fieldType;
                }
            }
        }

        if (assign.Target is IdentifierExpr id)
        {
            var targetType = InferExpr(assign.Target, context);
            if (assign.Operator != "=")
            {
                EmitIdentifier(id.Name, null, context);
            }

            var valueType = EmitExpr(assign.Value, targetType, context);
            if (assign.Operator != "=")
            {
                EmitConvert(valueType, targetType, context.IL);
                EmitCompoundOp(assign.Operator, targetType, context.IL);
            }
            else
            {
                EmitConvert(valueType, targetType, context.IL);
            }

            EmitCopyValue(targetType, context.IL);
            var result = NewTemp(targetType, context);
            context.IL.Emit(OpCodes.Stloc, result);
            if (context.CaptureCells.TryGetValue(id.Name, out var cell))
            {
                context.IL.Emit(OpCodes.Ldloc, cell.BoxLocal);
                context.IL.Emit(OpCodes.Ldloc, result);
                EmitConvert(targetType, BloodType.Any, context.IL);
                context.IL.Emit(OpCodes.Stfld, cell.ValueField);
            }
            else if (context.Locals.TryGetValue(id.Name, out var local))
            {
                context.IL.Emit(OpCodes.Ldloc, result);
                context.IL.Emit(OpCodes.Stloc, local);
            }
            else if (context.Parameters.TryGetValue(id.Name, out var parameterIndex))
            {
                if (IsByRefParameter(context.Function, parameterIndex))
                {
                    context.IL.Emit(OpCodes.Ldarg, context.Method.Parameters[parameterIndex]);
                    context.IL.Emit(OpCodes.Ldloc, result);
                    context.IL.Emit(OpCodes.Stobj, TypeRef(targetType));
                }
                else
                {
                    context.IL.Emit(OpCodes.Ldloc, result);
                    context.IL.Emit(OpCodes.Starg, context.Method.Parameters[parameterIndex]);
                }
            }
            else
            {
                throw new InvalidOperationException($"cannot assign to `{id.Name}`");
            }

            context.IL.Emit(OpCodes.Ldloc, result);
            return targetType;
        }

        if (assign.Target is MemberExpr member)
        {
            var receiverType = InferExpr(member.Target, context);
            if (receiverType.Kind == BloodTypeKind.User
                && _types.TryGetValue(receiverType.Name, out var info)
                && info.Fields.TryGetValue(member.MemberName, out var field))
            {
                EmitExpr(member.Target, receiverType, context);
                if (assign.Operator != "=")
                {
                    context.IL.Emit(OpCodes.Dup);
                    context.IL.Emit(OpCodes.Ldfld, field.Definition);
                }

                var rhs = EmitExpr(assign.Value, field.Type, context);
                EmitConvert(rhs, field.Type, context.IL);
                EmitCopyValue(field.Type, context.IL);
                if (assign.Operator != "=")
                {
                    EmitCompoundOp(assign.Operator, field.Type, context.IL);
                }

                var assigned = NewTemp(field.Type, context);
                context.IL.Emit(OpCodes.Stloc, assigned);
                context.IL.Emit(OpCodes.Ldloc, assigned);
                context.IL.Emit(OpCodes.Stfld, field.Definition);
                context.IL.Emit(OpCodes.Ldloc, assigned);
                return field.Type;
            }

            if (receiverType.ClrType is not null)
            {
                if (assign.Operator != "=")
                {
                    throw new InvalidOperationException("compound assignment to .NET members is not supported");
                }

                var property = _resolver.ResolveProperty(receiverType.ClrType, member.MemberName, isStatic: false);
                if (property?.SetMethod is not null)
                {
                    if (receiverType.ClrType.IsValueType)
                    {
                        throw new InvalidOperationException("assigning .NET properties on value types is not supported");
                    }

                    var propertyType = TypeSystem.FromClrType(property.PropertyType);
                    EmitExpr(member.Target, receiverType, context);
                    var rhs = EmitExpr(assign.Value, propertyType, context);
                    EmitConvert(rhs, propertyType, context.IL);
                    var temp = NewTemp(propertyType, context);
                    context.IL.Emit(OpCodes.Stloc, temp);
                    context.IL.Emit(OpCodes.Ldloc, temp);
                    context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(property.SetMethod));
                    context.IL.Emit(OpCodes.Ldloc, temp);
                    return propertyType;
                }

                var clrField = _resolver.ResolveField(receiverType.ClrType, member.MemberName, isStatic: false);
                if (clrField is not null && !clrField.IsInitOnly && !clrField.IsLiteral)
                {
                    if (receiverType.ClrType.IsValueType)
                    {
                        throw new InvalidOperationException("assigning .NET fields on value types is not supported");
                    }

                    var fieldType = TypeSystem.FromClrType(clrField.FieldType);
                    EmitExpr(member.Target, receiverType, context);
                    var rhs = EmitExpr(assign.Value, fieldType, context);
                    EmitConvert(rhs, fieldType, context.IL);
                    var temp = NewTemp(fieldType, context);
                    context.IL.Emit(OpCodes.Stloc, temp);
                    context.IL.Emit(OpCodes.Ldloc, temp);
                    context.IL.Emit(OpCodes.Stfld, _module.ImportReference(clrField));
                    context.IL.Emit(OpCodes.Ldloc, temp);
                    return fieldType;
                }
            }
        }

        if (assign.Target is IndexExpr index)
        {
            var targetType = InferExpr(index.Target, context);
            if (targetType.Kind == BloodTypeKind.Vec)
            {
                if (assign.Operator != "=")
                {
                    throw new InvalidOperationException("compound assignment to Vec elements is not supported");
                }

                var elementType = targetType.Args[0];
                EmitExpr(index.Target, null, context);
                var idx = EmitExpr(index.Index, BloodType.I32, context);
                EmitConvert(idx, BloodType.I32, context.IL);
                var value = EmitExpr(assign.Value, elementType, context);
                EmitConvert(value, elementType, context.IL);
                var setItem = ListMethodRef(elementType, "set_Item", BloodType.Unit, BloodType.I32, elementType);
                context.IL.Emit(OpCodes.Callvirt, setItem);
                return BloodType.Unit;
            }

            if (targetType.Kind == BloodTypeKind.Array)
            {
                if (assign.Operator != "=")
                {
                    throw new InvalidOperationException("compound assignment to array elements is not supported");
                }

                var elementType = targetType.Element!;
                EmitExpr(index.Target, null, context);
                var idx = EmitExpr(index.Index, BloodType.I32, context);
                EmitConvert(idx, BloodType.I32, context.IL);
                var value = EmitExpr(assign.Value, elementType, context);
                EmitConvert(value, elementType, context.IL);
                EmitArrayStore(elementType, context.IL);
                return BloodType.Unit;
            }

            if (targetType.ClrType == typeof(ByteSlice))
            {
                if (assign.Operator != "=")
                {
                    throw new InvalidOperationException("compound assignment to byte slices is not supported");
                }

                EmitExpr(index.Target, targetType, context);
                var idx = EmitExpr(index.Index, BloodType.I64, context);
                EmitConvert(idx, BloodType.I64, context.IL);
                var value = EmitExpr(assign.Value, BloodType.U8, context);
                EmitConvert(value, BloodType.U8, context.IL);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.ByteSet))!));
                return BloodType.Unit;
            }

            if (targetType.ClrType is not null)
            {
                var itemProperty = targetType.ClrType.GetProperty("Item");
                if (itemProperty?.SetMethod is not null && itemProperty.GetIndexParameters().Length == 1)
                {
                    if (assign.Operator != "=")
                    {
                        throw new InvalidOperationException("compound assignment to .NET indexers is not supported");
                    }

                    if (targetType.ClrType.IsValueType)
                    {
                        throw new InvalidOperationException("assigning .NET indexers on value types is not supported");
                    }

                    var indexType = TypeSystem.FromClrType(itemProperty.GetIndexParameters()[0].ParameterType);
                    var valueType = TypeSystem.FromClrType(itemProperty.PropertyType);
                    EmitExpr(index.Target, targetType, context);
                    var idx = EmitExpr(index.Index, indexType, context);
                    EmitConvert(idx, indexType, context.IL);
                    var value = EmitExpr(assign.Value, valueType, context);
                    EmitConvert(value, valueType, context.IL);
                    var temp = NewTemp(valueType, context);
                    context.IL.Emit(OpCodes.Stloc, temp);
                    context.IL.Emit(OpCodes.Ldloc, temp);
                    context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(itemProperty.SetMethod));
                    context.IL.Emit(OpCodes.Ldloc, temp);
                    return valueType;
                }
            }
        }

        throw new InvalidOperationException("unsupported assignment target in managed backend");
    }

    private BloodType EmitCast(CastExpr cast, MethodContext context)
    {
        var targetType = ResolveType(cast.Type, context.Namespace, context.Function.TypeBindings);
        var sourceType = EmitExpr(cast.Value, null, context);
        EmitConvert(sourceType, targetType, context.IL);
        return targetType;
    }

    private BloodType EmitIndex(IndexExpr index, MethodContext context)
    {
        var targetType = EmitExpr(index.Target, null, context);
        if (index.Index is RangeExpr range)
        {
            return EmitRangeIndex(targetType, range, context);
        }

        if (targetType.Kind == BloodTypeKind.Vec)
        {
            var elementType = targetType.Args[0];
            var indexType = EmitExpr(index.Index, BloodType.I64, context);
            EmitConvert(indexType, BloodType.I64, context.IL);
            EmitGenericHelper("Index", [elementType], context.IL);
            return elementType;
        }

        if (targetType.Kind == BloodTypeKind.Array)
        {
            var indexType = EmitExpr(index.Index, BloodType.I32, context);
            EmitConvert(indexType, BloodType.I32, context.IL);
            EmitArrayLoad(targetType.Element!, context.IL);
            return targetType.Element!;
        }

        if (targetType.ClrType == typeof(ByteSlice))
        {
            var indexType = EmitExpr(index.Index, BloodType.I64, context);
            EmitConvert(indexType, BloodType.I64, context.IL);
            context.IL.Emit(OpCodes.Call, _module.ImportReference(
                typeof(Helpers).GetMethod(nameof(Helpers.ByteGet))!));
            return BloodType.U8;
        }

        if (targetType.Kind == BloodTypeKind.Str)
        {
            var indexType = EmitExpr(index.Index, BloodType.I32, context);
            EmitConvert(indexType, BloodType.I32, context.IL);
            context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(
                typeof(string).GetProperty("Chars")!.GetMethod!));
            return BloodType.Str;
        }

        if (targetType.ClrType is not null)
        {
            var itemProperty = targetType.ClrType.GetProperty("Item");
            if (itemProperty?.GetMethod is not null && itemProperty.GetIndexParameters().Length == 1)
            {
                var indexParam = TypeSystem.FromClrType(itemProperty.GetIndexParameters()[0].ParameterType);
                var indexOpcode = targetType.ClrType.IsValueType ? OpCodes.Call : OpCodes.Callvirt;
                if (targetType.ClrType.IsValueType)
                {
                    var temp = NewTemp(targetType, context);
                    context.IL.Emit(OpCodes.Stloc, temp);
                    context.IL.Emit(OpCodes.Ldloca, temp);
                }

                var indexType = EmitExpr(index.Index, indexParam, context);
                EmitConvert(indexType, indexParam, context.IL);
                context.IL.Emit(indexOpcode, _module.ImportReference(itemProperty.GetMethod));
                return TypeSystem.FromClrType(itemProperty.PropertyType);
            }
        }

        throw new InvalidOperationException($"cannot index {TypeSystem.Display(targetType)}");
    }

    private BloodType EmitRangeIndex(BloodType targetType, RangeExpr range, MethodContext context)
    {
        var targetTemp = NewTemp(targetType, context);
        context.IL.Emit(OpCodes.Stloc, targetTemp);
        var startTemp = NewTemp(BloodType.I64, context);
        if (range.Start is null)
        {
            context.IL.Emit(OpCodes.Ldc_I4_0);
            context.IL.Emit(OpCodes.Conv_I8);
        }
        else
        {
            var startType = EmitExpr(range.Start, BloodType.I64, context);
            EmitConvert(startType, BloodType.I64, context.IL);
        }

        context.IL.Emit(OpCodes.Stloc, startTemp);
        var endTemp = NewTemp(BloodType.I64, context);
        if (range.End is null)
        {
            if (targetType.Kind == BloodTypeKind.Vec)
            {
                context.IL.Emit(OpCodes.Ldloc, targetTemp);
                context.IL.Emit(OpCodes.Callvirt, ListMethodRef(targetType.Args[0], "get_Count", BloodType.I32));
                context.IL.Emit(OpCodes.Conv_I8);
            }
            else if (targetType.Kind == BloodTypeKind.Array)
            {
                context.IL.Emit(OpCodes.Ldloc, targetTemp);
                context.IL.Emit(OpCodes.Ldlen);
                context.IL.Emit(OpCodes.Conv_I8);
            }
            else if (targetType.Kind == BloodTypeKind.Str)
            {
                context.IL.Emit(OpCodes.Ldloc, targetTemp);
                context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(
                    typeof(string).GetProperty(nameof(string.Length))!.GetMethod!));
                context.IL.Emit(OpCodes.Conv_I8);
            }
            else if (targetType.ClrType == typeof(ByteSlice))
            {
                context.IL.Emit(OpCodes.Ldloc, targetTemp);
                context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(
                    typeof(ByteSlice).GetProperty(nameof(ByteSlice.Length))!.GetMethod!));
                context.IL.Emit(OpCodes.Conv_I8);
            }
            else
            {
                throw new InvalidOperationException($"cannot slice {TypeSystem.Display(targetType)}");
            }
        }
        else
        {
            var endType = EmitExpr(range.End, BloodType.I64, context);
            EmitConvert(endType, BloodType.I64, context.IL);
        }

        if (range.Inclusive)
        {
            context.IL.Emit(OpCodes.Ldc_I4_1);
            context.IL.Emit(OpCodes.Conv_I8);
            context.IL.Emit(OpCodes.Add);
        }

        context.IL.Emit(OpCodes.Stloc, endTemp);
        context.IL.Emit(OpCodes.Ldloc, targetTemp);
        context.IL.Emit(OpCodes.Ldloc, startTemp);
        context.IL.Emit(OpCodes.Ldloc, endTemp);
        if (targetType.Kind == BloodTypeKind.Vec)
        {
            EmitGenericHelper("Slice", [targetType.Args[0]], context.IL);
            return targetType;
        }

        if (targetType.Kind == BloodTypeKind.Array)
        {
            if (targetType.Element is { Kind: BloodTypeKind.U8 })
            {
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.SliceByteView), [typeof(byte[]), typeof(long), typeof(long)])!));
                return TypeSystem.FromClrType(typeof(ByteSlice));
            }

            EmitGenericHelper("SliceArray", [targetType.Element!], context.IL);
            return targetType;
        }

        if (targetType.Kind == BloodTypeKind.Str)
        {
            context.IL.Emit(OpCodes.Call, _module.ImportReference(
                typeof(Helpers).GetMethod(nameof(Helpers.SliceString))!));
            return BloodType.Str;
        }

        if (targetType.ClrType == typeof(ByteSlice))
        {
            context.IL.Emit(OpCodes.Call, _module.ImportReference(
                typeof(Helpers).GetMethod(nameof(Helpers.SliceByteView), [typeof(ByteSlice), typeof(long), typeof(long)])!));
            return targetType;
        }

        throw new InvalidOperationException($"cannot slice {TypeSystem.Display(targetType)}");
    }

    private BloodType EmitArrayExpr(ArrayExpr array, BloodType? expected, MethodContext context)
    {
        var target = InferArray(array, context, expected);
        if (array.RepeatCount is not null)
        {
            return EmitRepeatArray(array, target, context);
        }

        if (target.Kind == BloodTypeKind.Array)
        {
            var elementType = target.Element!;
            context.IL.Emit(OpCodes.Ldc_I4, array.Elements.Count);
            context.IL.Emit(OpCodes.Newarr, TypeRef(elementType));
            var temp = NewTemp(target, context);
            context.IL.Emit(OpCodes.Stloc, temp);
            for (var i = 0; i < array.Elements.Count; i++)
            {
                context.IL.Emit(OpCodes.Ldloc, temp);
                context.IL.Emit(OpCodes.Ldc_I4, i);
                var itemType = EmitExpr(array.Elements[i], elementType, context);
                EmitConvert(itemType, elementType, context.IL);
                EmitArrayStore(elementType, context.IL);
            }

            context.IL.Emit(OpCodes.Ldloc, temp);
            return target;
        }

        if (IsSetType(target))
        {
            var elementType = target.Args[0];
            context.IL.Emit(OpCodes.Newobj, SetCtorRef(elementType));
            var setTemp = NewTemp(target, context);
            context.IL.Emit(OpCodes.Stloc, setTemp);
            foreach (var item in array.Elements)
            {
                context.IL.Emit(OpCodes.Ldloc, setTemp);
                var itemType = EmitExpr(item, elementType, context);
                EmitConvert(itemType, elementType, context.IL);
                context.IL.Emit(OpCodes.Callvirt, SetMethodRef(elementType, "insert", BloodType.Bool, elementType));
                context.IL.Emit(OpCodes.Pop);
            }

            context.IL.Emit(OpCodes.Ldloc, setTemp);
            return target;
        }

        var element = target.Args[0];
        context.IL.Emit(OpCodes.Ldc_I4, array.Elements.Count);
        EmitGenericHelper(nameof(Helpers.NewList), [element], context.IL);
        var listTemp = NewTemp(target, context);
        context.IL.Emit(OpCodes.Stloc, listTemp);
        foreach (var item in array.Elements)
        {
            context.IL.Emit(OpCodes.Ldloc, listTemp);
            BloodType itemType;
            try
            {
                itemType = EmitExpr(item, element, context);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException($"while emitting array literal `{array}`: {ex.Message}", ex);
            }
            EmitConvert(itemType, element, context.IL);
            context.IL.Emit(OpCodes.Callvirt, ListMethodRef(element, "Add", BloodType.Unit, element));
        }

        context.IL.Emit(OpCodes.Ldloc, listTemp);
        return target;
    }

    private BloodType EmitRepeatArray(ArrayExpr array, BloodType target, MethodContext context)
    {
        var countType = EmitExpr(array.RepeatCount!, BloodType.I32, context);
        EmitConvert(countType, BloodType.I32, context.IL);
        var countLocal = NewTemp(BloodType.I32, context);
        context.IL.Emit(OpCodes.Stloc, countLocal);

        if (target.Kind == BloodTypeKind.Array)
        {
            var element = target.Element!;
            var actual = EmitExpr(array.Elements[0], element, context);
            EmitConvert(actual, element, context.IL);
            context.IL.Emit(OpCodes.Ldloc, countLocal);
            EmitGenericHelper(nameof(Helpers.RepeatArray), [element], context.IL);
            return target;
        }

        if (IsSetType(target))
        {
            var element = target.Args[0];
            context.IL.Emit(OpCodes.Newobj, SetCtorRef(element));
            var set = NewTemp(target, context);
            context.IL.Emit(OpCodes.Stloc, set);
            context.IL.Emit(OpCodes.Ldloc, set);
            var setItemType = EmitExpr(array.Elements[0], element, context);
            EmitConvert(setItemType, element, context.IL);
            context.IL.Emit(OpCodes.Callvirt, SetMethodRef(element, "insert", BloodType.Bool, element));
            context.IL.Emit(OpCodes.Pop);
            context.IL.Emit(OpCodes.Ldloc, set);
            return target;
        }

        var elem = target.Args[0];
        context.IL.Emit(OpCodes.Ldloc, countLocal);
        EmitGenericHelper(nameof(Helpers.NewList), [elem], context.IL);
        var list = NewTemp(target, context);
        context.IL.Emit(OpCodes.Stloc, list);
        var index = NewTemp(BloodType.I32, context);
        context.IL.Emit(OpCodes.Ldc_I4_0);
        context.IL.Emit(OpCodes.Stloc, index);
        var start = Instruction.Create(OpCodes.Nop);
        var end = Instruction.Create(OpCodes.Nop);
        context.IL.Append(start);
        context.IL.Emit(OpCodes.Ldloc, index);
        context.IL.Emit(OpCodes.Ldloc, countLocal);
        context.IL.Emit(OpCodes.Clt);
        context.IL.Emit(OpCodes.Brfalse, end);
        context.IL.Emit(OpCodes.Ldloc, list);
        var itemType = EmitExpr(array.Elements[0], elem, context);
        EmitConvert(itemType, elem, context.IL);
        context.IL.Emit(OpCodes.Callvirt, ListMethodRef(elem, "Add", BloodType.Unit, elem));
        context.IL.Emit(OpCodes.Ldloc, index);
        context.IL.Emit(OpCodes.Ldc_I4_1);
        context.IL.Emit(OpCodes.Add);
        context.IL.Emit(OpCodes.Stloc, index);
        context.IL.Emit(OpCodes.Br, start);
        context.IL.Append(end);
        context.IL.Emit(OpCodes.Ldloc, list);
        return target;
    }

    private BloodType EmitTupleExpr(TupleExpr tuple, BloodType? expected, MethodContext context)
    {
        if (tuple.Elements.Count == 0)
        {
            return BloodType.Unit;
        }

        var expectedTuple = expected is { Kind: BloodTypeKind.Dotnet, ClrType: { IsGenericType: true } expectedClr }
            && expectedClr.FullName?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) == true
            && expected.Args.Count == tuple.Elements.Count;
        var type = expectedTuple ? expected! : InferTuple(tuple, context);
        EmitTupleValue(tuple.Elements, type.Args, 0, tuple.Elements.Count, type.ClrType!, context);
        return type;
    }

    private void EmitTupleValue(
        IReadOnlyList<Expr> elements,
        IReadOnlyList<BloodType> itemTypes,
        int offset,
        int count,
        Type clrType,
        MethodContext context)
    {
        var genericArgs = clrType.GetGenericArguments();
        var direct = Math.Min(count, 7);
        for (var i = 0; i < direct; i++)
        {
            var itemType = itemTypes[offset + i];
            var actual = EmitExpr(elements[offset + i], itemType, context);
            EmitConvert(actual, itemType, context.IL);
            var slotType = TypeSystem.FromClrType(genericArgs[i]);
            EmitConvert(itemType, slotType, context.IL);
        }

        if (count > 7)
        {
            EmitTupleValue(elements, itemTypes, offset + 7, count - 7, genericArgs[7], context);
        }

        var arity = count > 7 ? 8 : count;
        var ctor = clrType.GetConstructors().Single(c => c.GetParameters().Length == arity);
        context.IL.Emit(OpCodes.Newobj, _module.ImportReference(ctor));
    }

    private void EmitLoadTupleItem(
        ILProcessor il,
        VariableDefinition local,
        Type clrType,
        int index,
        out Type slotType)
    {
        var args = clrType.GetGenericArguments();
        if (index >= 7 && args.Length == 8 && IsValueTupleType(args[7]))
        {
            var restType = args[7];
            var restField = clrType.GetField("Item8", BindingFlags.Instance | BindingFlags.Public)
                ?? throw new InvalidOperationException("tuple rest field Item8 was not found");
            var restLocal = new VariableDefinition(_module.ImportReference(restType));
            il.Body.Variables.Add(restLocal);
            il.Emit(OpCodes.Ldloca, local);
            il.Emit(OpCodes.Ldfld, _module.ImportReference(restField));
            il.Emit(OpCodes.Stloc, restLocal);
            EmitLoadTupleItem(il, restLocal, restType, index - 7, out slotType);
            return;
        }

        if (index >= args.Length)
        {
            throw new InvalidOperationException($"tuple element {index} is out of range");
        }

        var field = clrType.GetField($"Item{index + 1}", BindingFlags.Instance | BindingFlags.Public)
            ?? throw new InvalidOperationException($"tuple field Item{index + 1} was not found");
        il.Emit(OpCodes.Ldloca, local);
        il.Emit(OpCodes.Ldfld, _module.ImportReference(field));
        slotType = args[index];
    }

    private void EmitCopyValue(BloodType type, ILProcessor il)
    {
        if (type.Kind == BloodTypeKind.User && _types.TryGetValue(type.Name, out var info)
            && info.Struct is { } data && data.Attributes.Any(a => a.Name == "derive"
                && a.RawArguments.Split(',', StringSplitOptions.TrimEntries).Contains("Copy")))
        {
            EmitGenericHelper(nameof(Helpers.Clone), [type], il);
        }
    }

    private BloodType EmitStructLiteral(StructLiteralExpr literal, BloodType? expected, MethodContext context)
    {
        if (literal.TypeName.StartsWith(".", StringComparison.Ordinal))
        {
            var variantName = literal.TypeName[1..];
            if (variantName == "Some" && expected is { Kind: BloodTypeKind.Option })
            {
                var valueExpr = FindField(literal, "value", 0);
                return EmitSome(valueExpr, expected, context);
            }

            if (variantName is "Ok" or "Err")
            {
                return EmitResultVariant(variantName, literal.Fields.Select(f => f.Value).ToList(), expected, context);
            }

            if (expected is { Kind: BloodTypeKind.User }
                && _types.TryGetValue(expected.Name, out var enumInfo)
                && enumInfo.Enum is not null)
            {
                return EmitPayloadVariantLiteral(enumInfo, variantName, literal.Fields, context);
            }

            throw new InvalidOperationException($"cannot construct `{literal.TypeName}` without an expected enum type");
        }

        BloodTypeInfo? userInfo = null;
        if (TryResolveStructOrEnum(literal.TypeName, context.Namespace, out var resolvedUser))
        {
            userInfo = resolvedUser;
        }
        else if (expected is { Kind: BloodTypeKind.User }
                 && _types.TryGetValue(expected.Name, out var expectedUser)
                 && literal.TypeName.Split('.').Last() == (expectedUser.TemplateFullName ?? expectedUser.FullName).Split('.').Last())
        {
            userInfo = expectedUser;
        }

        if (userInfo is not null)
        {
            if (userInfo.Enum is not null)
            {
                var dot = literal.TypeName.LastIndexOf('.');
                var variantName = dot >= 0 ? literal.TypeName[(dot + 1)..] : literal.TypeName;
                return EmitPayloadVariantLiteral(userInfo, variantName, literal.Fields, context);
            }

            context.IL.Emit(OpCodes.Newobj, userInfo.Constructor!);
            var temp = NewTemp(new BloodType(BloodTypeKind.User, userInfo.FullName), context);
            context.IL.Emit(OpCodes.Stloc, temp);
            var explicitNames = new HashSet<string>(
                literal.Fields.Where(f => f.Name != "..").Select(f => f.Name),
                StringComparer.Ordinal);
            VariableDefinition? restLocal = null;
            var restField = literal.Fields.FirstOrDefault(f => f.Name == "..");
            if (restField.Value is not null)
            {
                var restType = EmitExpr(restField.Value, new BloodType(BloodTypeKind.User, userInfo.FullName), context);
                EmitConvert(restType, new BloodType(BloodTypeKind.User, userInfo.FullName), context.IL);
                restLocal = NewTemp(new BloodType(BloodTypeKind.User, userInfo.FullName), context);
                context.IL.Emit(OpCodes.Stloc, restLocal);
            }

            foreach (var (name, valueExpr) in literal.Fields)
            {
                if (name == "..")
                {
                    continue;
                }

                if (!userInfo.Fields.TryGetValue(name, out var field))
                {
                    throw new InvalidOperationException($"unknown field `{userInfo.FullName}.{name}`");
                }

                context.IL.Emit(OpCodes.Ldloc, temp);
                BloodType valueType;
                try
                {
                    valueType = EmitExpr(valueExpr, field.Type, context);
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException(
                        $"in `{context.Function.Key}` while emitting field `{userInfo.FullName}.{name}` from `{valueExpr}`: {ex.Message}",
                        ex);
                }

                EmitConvert(valueType, field.Type, context.IL);
                EmitCopyValue(field.Type, context.IL);
                context.IL.Emit(OpCodes.Stfld, field.Definition);
            }

            if (restLocal is not null)
            {
                foreach (var (name, field) in userInfo.Fields)
                {
                    if (explicitNames.Contains(name))
                    {
                        continue;
                    }

                    context.IL.Emit(OpCodes.Ldloc, temp);
                    context.IL.Emit(OpCodes.Ldloc, restLocal);
                    context.IL.Emit(OpCodes.Ldfld, field.Definition);
                    EmitCopyValue(field.Type, context.IL);
                    context.IL.Emit(OpCodes.Stfld, field.Definition);
                }
            }

            context.IL.Emit(OpCodes.Ldloc, temp);
            return new BloodType(BloodTypeKind.User, userInfo.FullName);
        }

        throw new InvalidOperationException($"unknown Blood type `{literal.TypeName}`");
    }

    private BloodType EmitEnumVariantLiteral(
        BloodTypeInfo info,
        string variantName,
        List<(string Name, Expr Value)> fields,
        ILProcessor il,
        IReadOnlyList<Expr> positional)
        => throw new InvalidOperationException("internal: use context-aware enum variant emission");

    private BloodType EmitEnumVariant(BloodTypeInfo info, VariantInfo variant, IReadOnlyList<Expr> args, ILProcessor il)
    {
        if (info.IsSimpleEnum)
        {
            if (args.Count > 0)
            {
                throw new InvalidOperationException($"simple enum variant `{info.FullName}.{variant.Node.Name}` takes no fields");
            }

            il.Emit(OpCodes.Ldc_I4, variant.Tag);
            return new BloodType(BloodTypeKind.User, info.FullName);
        }

        if (args.Count != 0 || variant.Fields.Count != 0)
        {
            throw new InvalidOperationException(
                $"variant `{info.FullName}.{variant.Node.Name}` requires context-aware construction");
        }

        il.Emit(OpCodes.Newobj, info.Constructor!);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4, variant.Tag);
        il.Emit(OpCodes.Stfld, info.Definition.Fields.First(f => f.Name == "Tag"));
        return new BloodType(BloodTypeKind.User, info.FullName);
    }

    private BloodType EmitBlockValue(BlockStmt block, BloodType? expected, MethodContext context)
    {
        var resultType = EmitBlockStatements(block, context, expected, keepValue: true) ?? expected ?? BloodType.Unit;
        if (expected is not null && resultType.Kind != expected.Kind)
        {
            EmitConvert(resultType, expected, context.IL);
            return expected;
        }

        return resultType;
    }

    private BloodType EmitIf(IfExpr ifExpr, BloodType? expected, MethodContext context, bool statementMode = false)
    {
        var resultType = statementMode ? BloodType.Unit : InferIf(ifExpr, context, expected);
        var valueMode = !statementMode
            && (expected is { Kind: not BloodTypeKind.Unit } || resultType.Kind != BloodTypeKind.Unit);
        Instruction end;
        if (!valueMode)
        {
            var scope = SnapshotScope(context);
            var elseTarget = Instruction.Create(OpCodes.Nop);
            var conditionType = EmitExpr(ifExpr.Condition, BloodType.Bool, context);
            EmitConvert(conditionType, BloodType.Bool, context.IL);
            context.IL.Emit(OpCodes.Brfalse, elseTarget);
            EmitBlockStatements(ifExpr.Then, context, expected: null, keepValue: false);
            RestoreScope(context, scope);
            end = Instruction.Create(OpCodes.Nop);
            context.IL.Emit(OpCodes.Br, end);
            context.IL.Append(elseTarget);
            if (ifExpr.ElseBlock is not null)
            {
                EmitBlockStatements(ifExpr.ElseBlock, context, expected: null, keepValue: false);
            }
            else if (ifExpr.ElseIf is not null)
            {
                if (ifExpr.ElseIf is IfExpr nestedIf)
                {
                    EmitIf(nestedIf, null, context, statementMode: true);
                }
                else
                {
                    EmitExprAndDiscard(ifExpr.ElseIf, context);
                }
            }

            RestoreScope(context, scope);
            context.IL.Append(end);
            return BloodType.Unit;
        }

        var targetType = expected is { Kind: not BloodTypeKind.Unit } ? expected : resultType;
        var temp = NewTemp(targetType, context);
        var elseLabel = Instruction.Create(OpCodes.Nop);
        end = Instruction.Create(OpCodes.Nop);
        var valueScope = SnapshotScope(context);
        var cond = EmitExpr(ifExpr.Condition, BloodType.Bool, context);
        EmitConvert(cond, BloodType.Bool, context.IL);
        context.IL.Emit(OpCodes.Brfalse, elseLabel);
        if (ifExpr.Then.Statements.Count == 0)
        {
            EmitDefault(targetType, context.IL);
        }
        else
        {
            var thenType = EmitBlockValue(ifExpr.Then, targetType, context);
            EmitConvert(thenType, targetType, context.IL);
        }

        RestoreScope(context, valueScope);
        context.IL.Emit(OpCodes.Stloc, temp);
        context.IL.Emit(OpCodes.Br, end);
        context.IL.Append(elseLabel);
        if (ifExpr.ElseBlock is not null)
        {
            var elseType = EmitBlockValue(ifExpr.ElseBlock, targetType, context);
            EmitConvert(elseType, targetType, context.IL);
        }
        else if (ifExpr.ElseIf is not null)
        {
            var elseType = EmitExpr(ifExpr.ElseIf, targetType, context);
            EmitConvert(elseType, targetType, context.IL);
        }
        else
        {
            EmitDefault(targetType, context.IL);
        }

        RestoreScope(context, valueScope);
        context.IL.Emit(OpCodes.Stloc, temp);
        context.IL.Append(end);
        context.IL.Emit(OpCodes.Ldloc, temp);
        return targetType;
    }

    private void EmitExprAndDiscard(Expr expr, MethodContext context)
    {
        var type = EmitExpr(expr, null, context);
        if (type.Kind != BloodTypeKind.Unit)
        {
            context.IL.Emit(OpCodes.Pop);
        }
    }

    private BloodType EmitMatch(MatchExpr match, BloodType? expected, MethodContext context)
    {
        var valueType = EmitExpr(match.Value, null, context);
        var valueLocal = NewTemp(valueType, context);
        context.IL.Emit(OpCodes.Stloc, valueLocal);
        var resultType = InferMatch(match, context, expected);
        var valueMode = expected is { Kind: not BloodTypeKind.Unit } || resultType.Kind != BloodTypeKind.Unit;
        var targetType = expected is { Kind: not BloodTypeKind.Unit } ? expected : resultType;
        VariableDefinition? resultLocal = valueMode ? NewTemp(targetType, context) : null;
        var end = Instruction.Create(OpCodes.Nop);

        foreach (var arm in match.Arms)
        {
            var next = Instruction.Create(OpCodes.Nop);
            var bindings = CollectPatternBindings(arm.Pattern, valueType, context.Namespace, PatternRole.Test);
            var savedVariables = new Dictionary<string, BloodType?>(StringComparer.Ordinal);
            var savedLocals = new Dictionary<string, VariableDefinition?>(StringComparer.Ordinal);
            foreach (var name in bindings.Keys)
            {
                savedVariables[name] = context.Variables.TryGetValue(name, out var previousType) ? previousType : null;
                savedLocals[name] = context.Locals.TryGetValue(name, out var previousLocal) ? previousLocal : null;
            }
            try
            {
                EmitPatternTest(arm.Pattern, valueType, valueLocal, context, next, PatternRole.Test);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException(
                    $"in `{context.Function.Key}` matching `{match.Value}` against `{arm.Pattern}`: {ex.Message}",
                    ex);
            }
            try
            {
                if (arm.Guard is not null)
                {
                    var guardType = EmitExpr(arm.Guard, BloodType.Bool, context);
                    EmitConvert(guardType, BloodType.Bool, context.IL);
                    context.IL.Emit(OpCodes.Brfalse, next);
                }

                if (valueMode)
                {
                    BloodType armType;
                    if (arm.Body is BlockExpr block)
                    {
                        armType = EmitBlockValue(block.Block, targetType, context);
                    }
                    else
                    {
                        armType = EmitExpr(arm.Body, targetType, context);
                    }

                    EmitConvert(armType, targetType, context.IL);
                    context.IL.Emit(OpCodes.Stloc, resultLocal!);
                }
                else
                {
                    var armType = arm.Body is BlockExpr block
                        ? EmitBlockStatements(block.Block, context, expected: null, keepValue: false)
                        : EmitExpr(arm.Body, null, context);
                    if (armType is not null && armType.Kind != BloodTypeKind.Unit)
                    {
                        context.IL.Emit(OpCodes.Pop);
                    }
                }
            }
            finally
            {
                foreach (var (name, previousType) in savedVariables)
                {
                    if (previousType is null)
                    {
                        context.Variables.Remove(name);
                    }
                    else
                    {
                        context.Variables[name] = previousType;
                    }

                    if (savedLocals[name] is { } previousLocal)
                    {
                        context.Locals[name] = previousLocal;
                    }
                    else
                    {
                        context.Locals.Remove(name);
                    }
                }
            }

            context.IL.Emit(OpCodes.Br, end);
            context.IL.Append(next);
        }

        EmitStringValue(new StringExpr("non-exhaustive match"), context);
        context.IL.Emit(OpCodes.Newobj, _module.ImportReference(typeof(Exception).GetConstructor([typeof(string)])!));
        context.IL.Emit(OpCodes.Throw);
        context.IL.Append(end);
        if (valueMode)
        {
            context.IL.Emit(OpCodes.Ldloc, resultLocal!);
            return targetType;
        }

        return BloodType.Unit;
    }

    private void EmitPatternTest(
        PatternNode pattern,
        BloodType valueType,
        VariableDefinition valueLocal,
        MethodContext context,
        Instruction failTarget,
        PatternRole role,
        IReadOnlyDictionary<string, VariableDefinition>? sharedBindings = null)
    {
        switch (pattern)
        {
            case OrPattern orPattern:
            {
                var shared = sharedBindings is null
                    ? new Dictionary<string, VariableDefinition>(StringComparer.Ordinal)
                    : new Dictionary<string, VariableDefinition>(sharedBindings, StringComparer.Ordinal);
                foreach (var (name, type) in CollectPatternBindings(
                    orPattern, valueType, context.Namespace, role))
                {
                    if (!shared.TryGetValue(name, out var local))
                    {
                        local = NewTemp(type, context);
                        shared[name] = local;
                    }

                    context.Locals[name] = local;
                    context.Variables[name] = type;
                }

                var success = Instruction.Create(OpCodes.Nop);
                foreach (var alternative in orPattern.Alternatives)
                {
                    var nextAlternative = Instruction.Create(OpCodes.Nop);
                    EmitPatternTest(alternative, valueType, valueLocal, context, nextAlternative, role, shared);
                    context.IL.Emit(OpCodes.Br, success);
                    context.IL.Append(nextAlternative);
                }

                context.IL.Emit(OpCodes.Br, failTarget);
                context.IL.Append(success);
                return;
            }
            case WildcardPattern:
                return;
            case IdentifierPattern id:
                if (role == PatternRole.Test)
                {
                    if (IsBareEnumVariantPattern(valueType, id.Name))
                    {
                        EmitPatternTest(
                            new VariantPattern(null, id.Name, []),
                            valueType,
                            valueLocal,
                            context,
                            failTarget,
                            role,
                            sharedBindings);
                        return;
                    }

                    if (IsBareConstantPatternName(id.Name)
                        && TryResolveConst(id.Name, context.Namespace, out var constant))
                    {
                        EmitConstPatternTest(constant, valueType, valueLocal, context, failTarget);
                        return;
                    }
                }

                BindPatternLocal(id.Name, valueType, valueLocal, context, sharedBindings);
                return;
            case LiteralPattern literal:
                context.IL.Emit(OpCodes.Ldloc, valueLocal);
                var literalType = EmitExpr(literal.Value, valueType, context);
                EmitConvert(literalType, valueType, context.IL);
                EmitComparison("==", valueType, context.IL);
                context.IL.Emit(OpCodes.Brfalse, failTarget);
                return;
            case VariantPattern variant:
                var patternTypeName = PatternTypeName(variant);
                if (TryResolvePatternStruct(patternTypeName, valueType, context.Namespace, out var patternStruct))
                {
                    var userType = new BloodType(BloodTypeKind.User, patternStruct.FullName);
                    VariableDefinition typedValue;
                    if (valueType.Kind == BloodTypeKind.Any)
                    {
                        context.IL.Emit(OpCodes.Ldloc, valueLocal);
                        context.IL.Emit(OpCodes.Isinst, TypeRef(userType));
                        typedValue = NewTemp(userType, context);
                        context.IL.Emit(OpCodes.Stloc, typedValue);
                        context.IL.Emit(OpCodes.Ldloc, typedValue);
                        context.IL.Emit(OpCodes.Brfalse, failTarget);
                    }
                    else
                    {
                        typedValue = valueLocal;
                    }

                    foreach (var (fieldName, subPattern) in variant.Fields)
                    {
                        if (fieldName == ".." || !patternStruct.Fields.TryGetValue(fieldName, out var patternField))
                        {
                            continue;
                        }

                        context.IL.Emit(OpCodes.Ldloc, typedValue);
                        context.IL.Emit(OpCodes.Ldfld, patternField.Definition);
                        var fieldLocal = NewTemp(patternField.Type, context);
                        context.IL.Emit(OpCodes.Stloc, fieldLocal);
                        EmitPatternTest(
                            subPattern, patternField.Type, fieldLocal, context, failTarget, role, sharedBindings);
                    }

                    return;
                }

                if (variant.Variant == "tuple"
                    && valueType.ClrType is { IsGenericType: true }
                    && valueType.ClrType.FullName?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) == true)
                {
                    var index = 0;
                    foreach (var (_, subPattern) in variant.Fields)
                    {
                        var itemType = TupleElementType(valueType, index);
                        EmitLoadTupleItem(context.IL, valueLocal, valueType.ClrType, index, out var slotClrType);
                        var slotType = TypeSystem.FromClrType(slotClrType);
                        var itemLocal = NewTemp(itemType, context);
                        EmitConvert(slotType, itemType, context.IL);
                        context.IL.Emit(OpCodes.Stloc, itemLocal);
                        EmitPatternTest(subPattern, itemType, itemLocal, context, failTarget, role, sharedBindings);
                        index++;
                    }

                    return;
                }

                if (valueType.Kind == BloodTypeKind.User && _types.TryGetValue(valueType.Name, out var info) && info.Enum is not null)
                {
                    if (!info.Variants.TryGetValue(variant.Variant, out var variantInfo))
                    {
                        // Leading-dot built-ins.
                        if (variant.Variant is "Some" or "None" && valueType.Name == "Option" && valueType.Kind == BloodTypeKind.Option)
                        {
                            return;
                        }

                        throw new InvalidOperationException($"unknown variant `{variant.Variant}` for `{valueType.Name}`");
                    }

                    if (info.IsSimpleEnum)
                    {
                        context.IL.Emit(OpCodes.Ldloc, valueLocal);
                        context.IL.Emit(OpCodes.Ldc_I4, variantInfo.Tag);
                        context.IL.Emit(OpCodes.Ceq);
                        context.IL.Emit(OpCodes.Brfalse, failTarget);
                    }
                    else
                    {
                        var tagField = info.Definition.Fields.First(f => f.Name == "Tag");
                        context.IL.Emit(OpCodes.Ldloc, valueLocal);
                        context.IL.Emit(OpCodes.Ldfld, tagField);
                        context.IL.Emit(OpCodes.Ldc_I4, variantInfo.Tag);
                        context.IL.Emit(OpCodes.Ceq);
                        context.IL.Emit(OpCodes.Brfalse, failTarget);
                        foreach (var (name, subPattern) in variant.Fields)
                        {
                            if (variantInfo.Fields.TryGetValue(name, out var field))
                            {
                                var fieldLocal = NewTemp(field.Type, context);
                                context.IL.Emit(OpCodes.Ldloc, valueLocal);
                                context.IL.Emit(OpCodes.Ldfld, field.Definition);
                                context.IL.Emit(OpCodes.Stloc, fieldLocal);
                                EmitPatternTest(
                                    subPattern, field.Type, fieldLocal, context, failTarget, role, sharedBindings);
                            }
                        }
                    }

                    return;
                }

                if (valueType.Kind == BloodTypeKind.Option)
                {
                    if (variant.Variant is "Some" or "None")
                    {
                        context.IL.Emit(OpCodes.Ldloca, valueLocal);
                        var getIsSome = RuntimePropertyGetterRef(valueType, nameof(Option<int>.IsSome));
                        context.IL.Emit(OpCodes.Call, getIsSome);
                        if (variant.Variant == "None")
                        {
                            context.IL.Emit(OpCodes.Ldc_I4_0);
                            context.IL.Emit(OpCodes.Ceq);
                        }

                        context.IL.Emit(OpCodes.Brfalse, failTarget);
                        if (variant.Variant == "Some" && variant.Fields.Count > 0)
                        {
                            var getValue = RuntimePropertyGetterRef(valueType, nameof(Option<int>.Value));
                            foreach (var (_, subPattern) in variant.Fields)
                            {
                                var payload = NewTemp(valueType.Args[0], context);
                                context.IL.Emit(OpCodes.Ldloca, valueLocal);
                                context.IL.Emit(OpCodes.Call, getValue);
                                context.IL.Emit(OpCodes.Stloc, payload);
                                EmitPatternTest(
                                    subPattern, valueType.Args[0], payload, context, failTarget, role, sharedBindings);
                            }
                        }

                        return;
                    }
                }

                if (valueType.Kind == BloodTypeKind.Result)
                {
                    if (variant.Variant is "Ok" or "Err")
                    {
                        context.IL.Emit(OpCodes.Ldloca, valueLocal);
                        var getIsOk = RuntimePropertyGetterRef(valueType, nameof(Result<int, int>.IsOk));
                        context.IL.Emit(OpCodes.Call, getIsOk);
                        if (variant.Variant == "Err")
                        {
                            context.IL.Emit(OpCodes.Ldc_I4_0);
                            context.IL.Emit(OpCodes.Ceq);
                        }

                        context.IL.Emit(OpCodes.Brfalse, failTarget);
                        if (variant.Fields.Count > 0)
                        {
                            var payloadProperty = variant.Variant == "Ok" ? nameof(Result<int, int>.Value) : nameof(Result<int, int>.Error);
                            var payloadType = valueType.Args[variant.Variant == "Ok" ? 0 : 1];
                            var getPayload = RuntimePropertyGetterRef(valueType, payloadProperty);
                            foreach (var (_, subPattern) in variant.Fields)
                            {
                                var payload = NewTemp(payloadType, context);
                                context.IL.Emit(OpCodes.Ldloca, valueLocal);
                                context.IL.Emit(OpCodes.Call, getPayload);
                                context.IL.Emit(OpCodes.Stloc, payload);
                                EmitPatternTest(
                                    subPattern, payloadType, payload, context, failTarget, role, sharedBindings);
                            }
                        }

                        return;
                    }
                }

                if (valueType.Kind == BloodTypeKind.Dotnet && valueType.ClrType?.IsEnum == true)
                {
                    var enumField = _resolver.ResolveField(valueType.ClrType, variant.Variant, isStatic: true)
                        ?? throw new InvalidOperationException(
                            $"unknown enum variant `{variant.Variant}` for `{valueType.ClrType.FullName}`");
                    context.IL.Emit(OpCodes.Ldloc, valueLocal);
                    EmitClrConstant(enumField.GetRawConstantValue(), enumField.FieldType, context.IL);
                    EmitComparison("==", valueType, context.IL);
                    context.IL.Emit(OpCodes.Brfalse, failTarget);
                    return;
                }

                if (role == PatternRole.Test && variant.Fields.Count == 0)
                {
                    if (TryResolveConst(patternTypeName, context.Namespace, out var qualifiedConstant))
                    {
                        EmitConstPatternTest(qualifiedConstant, valueType, valueLocal, context, failTarget);
                        return;
                    }

                    if (TryInferBuiltinConstant(patternTypeName, out var builtinType))
                    {
                        context.IL.Emit(OpCodes.Ldloc, valueLocal);
                        TryEmitBuiltinConstant(patternTypeName, context.IL, out _);
                        EmitConvert(builtinType, valueType, context.IL);
                        EmitComparison("==", valueType, context.IL);
                        context.IL.Emit(OpCodes.Brfalse, failTarget);
                        return;
                    }
                }

                throw new InvalidOperationException(
                    $"unsupported pattern `{pattern}` on {TypeSystem.Display(valueType)} in `{context.Function.Key}`");
        }
    }

    private static bool IsBareConstantPatternName(string name)
        => name.Length > 0 && name[0] is >= 'A' and <= 'Z';

    private static string PatternTypeName(VariantPattern pattern) =>
        string.IsNullOrEmpty(pattern.TypeName) ? pattern.Variant : pattern.TypeName + "." + pattern.Variant;

    private bool TryResolvePatternStruct(string name, BloodType valueType, string ns, out BloodTypeInfo info)
    {
        if (valueType.Kind == BloodTypeKind.User
            && _types.TryGetValue(valueType.Name, out var specialized)
            && specialized.Struct is not null
            && specialized.TemplateFullName is { } template
            && TryFindGenericType(name, ns, out var patternTemplate, out _, out _)
            && template == patternTemplate)
        {
            info = specialized;
            return true;
        }

        return TryResolveUserType(name, ns, out info)
            && info.Struct is not null
            && (valueType.Kind == BloodTypeKind.Any
                || valueType.Kind == BloodTypeKind.User && valueType.Name == info.FullName);
    }

    private bool IsBareEnumVariantPattern(BloodType valueType, string name)
    {
        if (valueType.Kind == BloodTypeKind.User
            && _types.TryGetValue(valueType.Name, out var info)
            && info.Enum is not null
            && info.Variants.ContainsKey(name))
        {
            return true;
        }

        if (valueType.Kind == BloodTypeKind.Option && name is "Some" or "None")
        {
            return true;
        }

        if (valueType.Kind == BloodTypeKind.Result && name is "Ok" or "Err")
        {
            return true;
        }

        if (valueType.Kind == BloodTypeKind.Dotnet && valueType.ClrType?.IsEnum == true)
        {
            return _resolver.ResolveField(valueType.ClrType, name, isStatic: true) is not null;
        }

        return false;
    }

    private void EmitConstPatternTest(
        ConstDecl constant,
        BloodType valueType,
        VariableDefinition valueLocal,
        MethodContext context,
        Instruction failTarget)
    {
        var constantType = constant.Type is null
            ? InferConstantExprType(constant.Value, constant.Namespace, valueType)
            : ResolveType(constant.Type, constant.Namespace);
        context.IL.Emit(OpCodes.Ldloc, valueLocal);
        var emitted = EmitConstantExpr(constant.Value, constant.Namespace, constantType, context.IL);
        EmitConvert(emitted, valueType, context.IL);
        EmitComparison("==", valueType, context.IL);
        context.IL.Emit(OpCodes.Brfalse, failTarget);
    }

    private void BindPatternLocal(
        string name,
        BloodType type,
        VariableDefinition source,
        MethodContext context,
        IReadOnlyDictionary<string, VariableDefinition>? sharedBindings = null)
    {
        if (name == "_")
        {
            return;
        }

        var local = sharedBindings is not null && sharedBindings.TryGetValue(name, out var shared)
            ? shared
            : NewTemp(type, context);
        context.IL.Emit(OpCodes.Ldloc, source);
        context.IL.Emit(OpCodes.Stloc, local);
        context.Locals[name] = local;
        context.Variables[name] = type;
    }

    private BloodType EmitTryValueExpr(TryValueExpr tryValue, MethodContext context)
    {
        var resultType = InferTryValueExpr(tryValue, context);
        var valueType = resultType.Args[0];
        var errorType = resultType.Args[1];
        var result = NewTemp(resultType, context);
        var exceptionType = TypeSystem.FromClrType(typeof(Exception));
        context.IL.BeginExceptionBlock();
        context.ExceptionDepth++;
        var actual = EmitExpr(tryValue.Value, valueType, context);
        if (valueType.Kind == BloodTypeKind.Unit)
        {
            EmitDefault(TypeSystem.FromClrType(typeof(UnitValue)), context.IL);
        }
        else
        {
            EmitConvert(actual, valueType, context.IL);
        }

        EmitGenericHelper("Ok", [valueType, errorType], context.IL);
        context.IL.Emit(OpCodes.Stloc, result);
        context.IL.BeginCatchBlock(_module.ImportReference(typeof(Exception)));
        var exceptionLocal = NewVariable(exceptionType, context);
        context.IL.Emit(OpCodes.Stloc, exceptionLocal);
        context.IL.Emit(OpCodes.Ldloc, exceptionLocal);
        context.IL.Emit(OpCodes.Call, _module.ImportReference(
            typeof(Helpers).GetMethod(nameof(Helpers.ErrorPayload))!));
        EmitConvert(BloodType.Any, errorType, context.IL);
        EmitGenericHelper("Err", [valueType, errorType], context.IL);
        context.IL.Emit(OpCodes.Stloc, result);
        context.ExceptionDepth--;
        context.IL.EndExceptionBlock();
        context.IL.Emit(OpCodes.Ldloc, result);
        return resultType;
    }

    private BloodType InferTryValueExpr(TryValueExpr tryValue, MethodContext context)
    {
        var valueType = InferExpr(tryValue.Value, context);
        var errorType = BloodType.Any;
        if (TryResolveCallFunction(tryValue.Value, context, out var function)
            && TryGetSingleFailureType(function, context, out var declaredError))
        {
            errorType = declaredError;
        }
        else if (TryGetSingleFailureType(context.Function, context, out var enclosingFailure))
        {
            errorType = enclosingFailure;
        }

        return new BloodType(BloodTypeKind.Result, "Result", [valueType, errorType], valueType);
    }

    private BloodType EmitTryExpr(TryExpr tryExpr, BloodType? expected, MethodContext context)
    {
        var targetType = expected ?? InferBlock(tryExpr.Body, context, null);
        var valueMode = targetType.Kind != BloodTypeKind.Unit;
        VariableDefinition? result = valueMode ? NewTemp(targetType, context) : null;
        context.IL.BeginExceptionBlock();
        context.ExceptionDepth++;
        if (valueMode)
        {
            var bodyType = EmitBlockValue(tryExpr.Body, targetType, context);
            EmitConvert(bodyType, targetType, context.IL);
            context.IL.Emit(OpCodes.Stloc, result!);
        }
        else
        {
            EmitBlockStatements(tryExpr.Body, context, expected: null, keepValue: false);
        }

        if (tryExpr.CatchArms is { Count: > 0 } catchArms)
        {
            EmitCatchArms(catchArms, context, valueMode, targetType, result);
        }
        else if (tryExpr.CatchBlock is not null)
        {
            context.IL.BeginCatchBlock(_module.ImportReference(typeof(Exception)));
            var hadLocal = false;
            var hadType = false;
            VariableDefinition? previousLocal = null;
            BloodType? previousType = null;
            if (tryExpr.CatchName is not null)
            {
                hadLocal = context.Locals.TryGetValue(tryExpr.CatchName, out previousLocal);
                hadType = context.Variables.TryGetValue(tryExpr.CatchName, out previousType);
                var catchType = TypeSystem.FromClrType(typeof(Exception));
                var variable = NewVariable(catchType, context);
                context.IL.Emit(OpCodes.Stloc, variable);
                context.Locals[tryExpr.CatchName] = variable;
                context.Variables[tryExpr.CatchName] = catchType;
            }
            else
            {
                context.IL.Emit(OpCodes.Pop);
            }

            if (valueMode)
            {
                var catchType = EmitBlockValue(tryExpr.CatchBlock, targetType, context);
                EmitConvert(catchType, targetType, context.IL);
                context.IL.Emit(OpCodes.Stloc, result!);
            }
            else
            {
                EmitBlockStatements(tryExpr.CatchBlock, context, expected: null, keepValue: false);
            }

            if (tryExpr.CatchName is not null)
            {
                if (hadLocal)
                {
                    context.Locals[tryExpr.CatchName] = previousLocal!;
                }
                else
                {
                    context.Locals.Remove(tryExpr.CatchName);
                }

                if (hadType)
                {
                    context.Variables[tryExpr.CatchName] = previousType!;
                }
                else
                {
                    context.Variables.Remove(tryExpr.CatchName);
                }
            }
        }

        context.ExceptionDepth--;
        if (tryExpr.FinallyBlock is not null)
        {
            context.IL.BeginFinallyBlock();
            context.FinallyDepth++;
            EmitBlockStatements(tryExpr.FinallyBlock, context, expected: null, keepValue: false);
            context.FinallyDepth--;
        }

        context.IL.EndExceptionBlock();
        if (valueMode)
        {
            context.IL.Emit(OpCodes.Ldloc, result!);
            return targetType;
        }

        return BloodType.Unit;
    }

    private BloodType EmitPostfix(PostfixExpr postfix, BloodType? expected, MethodContext context)
    {
        var operandType = EmitExpr(postfix.Operand, null, context);
        if (postfix.Operator != "?")
        {
            return operandType;
        }

        if (IsFallibleCall(postfix.Operand, context))
        {
            return operandType;
        }

        if (operandType.Kind == BloodTypeKind.Option)
        {
            if (context.Function.ReturnType.Kind == BloodTypeKind.Option)
            {
                var optionLocal = NewTemp(operandType, context);
                var some = Instruction.Create(OpCodes.Nop);
                context.IL.Emit(OpCodes.Stloc, optionLocal);
                context.IL.Emit(OpCodes.Ldloc, optionLocal);
                EmitGenericHelper("OptionIsSome", [operandType.Args[0]], context.IL);
                context.IL.Emit(OpCodes.Brtrue, some);
                EmitEarlyReturn(
                    context.Function.ReturnType,
                    () => EmitDefault(context.Function.ReturnType, context.IL),
                    context);
                context.IL.Append(some);
                context.IL.Emit(OpCodes.Ldloc, optionLocal);
                EmitGenericHelper("OptionValue", [operandType.Args[0]], context.IL);
                return operandType.Args[0];
            }

            EmitGenericHelper("UnwrapOption", [operandType.Args[0]], context.IL);
            return operandType.Args[0];
        }

        if (operandType.Kind == BloodTypeKind.Result)
        {
            var returnType = context.Function.ReturnType;
            if (returnType.Kind == BloodTypeKind.Result)
            {
                var resultLocal = NewTemp(operandType, context);
                var ok = Instruction.Create(OpCodes.Nop);
                context.IL.Emit(OpCodes.Stloc, resultLocal);
                context.IL.Emit(OpCodes.Ldloc, resultLocal);
                EmitGenericHelper("ResultIsOk", [operandType.Args[0], operandType.Args[1]], context.IL);
                context.IL.Emit(OpCodes.Brtrue, ok);
                EmitEarlyReturn(
                    returnType,
                    () =>
                    {
                        context.IL.Emit(OpCodes.Ldloc, resultLocal);
                        EmitGenericHelper("ResultError", [operandType.Args[0], operandType.Args[1]], context.IL);
                        EmitConvert(operandType.Args[1], returnType.Args[1], context.IL);
                        EmitGenericHelper("Err", [returnType.Args[0], returnType.Args[1]], context.IL);
                    },
                    context);
                context.IL.Append(ok);
                context.IL.Emit(OpCodes.Ldloc, resultLocal);
                EmitGenericHelper("ResultValue", [operandType.Args[0], operandType.Args[1]], context.IL);
                return operandType.Args[0];
            }

            EmitGenericHelper("Unwrap", [operandType.Args[0], operandType.Args[1]], context.IL);
            return operandType.Args[0];
        }

        return operandType;
    }

    private bool IsFallibleCall(Expr expr, MethodContext context)
    {
        return TryResolveCallFunction(expr, context, out var function)
            && function.Decl.Fails.Count > 0;
    }

    private bool TryResolveCallFunction(Expr expr, MethodContext context, out FunctionInfo function)
    {
        function = null!;
        if (expr is not CallExpr call)
        {
            return false;
        }

        if (call.Target is IdentifierExpr identifier)
        {
            if (TryResolveFunction(identifier.Name, context.Namespace, out function))
            {
                return true;
            }

            if (TryResolveGenericFunctionCall(identifier.Name, call, context, null, out function))
            {
                return true;
            }

            if (TryDesugarDottedValue(identifier.Name, context, out var desugared))
            {
                return TryResolveCallFunction(call with { Target = desugared }, context, out function);
            }
        }

        if (call.Target is MemberExpr member)
        {
            var receiverType = InferExpr(member.Target, context);
            if (receiverType.Kind == BloodTypeKind.User
                && TryResolveUserMethodCall(receiverType, member.MemberName, call, context, null, out function))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryGetSingleFailureType(
        FunctionInfo function,
        MethodContext context,
        out BloodType errorType)
    {
        errorType = BloodType.Any;
        if (function.Decl.Fails.Count != 1)
        {
            return false;
        }

        try
        {
            errorType = ResolveType(
                TypeNode.Named(function.Decl.Fails[0]),
                function.Decl.Namespace,
                function.TypeBindings);
            return errorType.Kind != BloodTypeKind.Unit;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void EmitEarlyReturn(BloodType valueType, Action emitValue, MethodContext context)
    {
        if (context.FinallyDepth > 0)
        {
            throw new InvalidOperationException("`?` propagation inside a finally block is not supported");
        }

        var declared = context.Function.ReturnType;
        var callType = context.Function.IsMain ? BloodType.I32 : declared;
        emitValue();
        EmitConvert(valueType, declared, context.IL);
        EmitConvert(declared, callType, context.IL);
        if (context.ExceptionDepth == 0)
        {
            context.IL.Emit(OpCodes.Ret);
            return;
        }

        if (callType.Kind != BloodTypeKind.Unit)
        {
            context.ReturnLocal ??= NewVariable(callType, context);
            context.IL.Emit(OpCodes.Stloc, context.ReturnLocal);
        }
        else if (valueType.Kind != BloodTypeKind.Unit)
        {
            context.IL.Emit(OpCodes.Pop);
        }

        context.ReturnEpilogue ??= Instruction.Create(OpCodes.Nop);
        context.IL.Emit(OpCodes.Leave, context.ReturnEpilogue);
    }

    private BloodType EmitMember(MemberExpr member, BloodType? expected, MethodContext context)
    {
        if (member.Target is IdentifierExpr path)
        {
            if (TryResolveEnumVariantPath(path.Name + "." + member.MemberName, context.Namespace, out var enumInfo, out var variant))
            {
                return EmitEnumVariant(enumInfo, variant, [], context.IL);
            }

            if (TrySplitDotnetTypeMember(path.Name + "." + member.MemberName, out var type, out var memberName))
            {
                return EmitDotnetStaticMember(type, memberName, context.IL);
            }
        }

        var targetType = EmitExpr(member.Target, null, context);
        if (member.MemberName == "len" && targetType.Kind == BloodTypeKind.Str)
        {
            context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.Utf8Len))!));
            return BloodType.U64;
        }

        if (member.MemberName == "len" && targetType.Kind == BloodTypeKind.Array)
        {
            context.IL.Emit(OpCodes.Ldlen);
            context.IL.Emit(OpCodes.Conv_U8);
            return BloodType.U64;
        }

        if (member.MemberName == "len" && targetType.Kind == BloodTypeKind.Vec)
        {
            context.IL.Emit(OpCodes.Callvirt, ListMethodRef(targetType.Args[0], "get_Count", BloodType.I32));
            context.IL.Emit(OpCodes.Conv_U8);
            return BloodType.U64;
        }

        if (member.MemberName == "len" && targetType.ClrType == typeof(ByteSlice))
        {
            context.IL.Emit(OpCodes.Call, _module.ImportReference(
                typeof(Helpers).GetMethod(nameof(Helpers.ByteSliceLength))!));
            return BloodType.U64;
        }

        if (targetType.Kind == BloodTypeKind.User
            && _types.TryGetValue(targetType.Name, out var info)
            && info.Fields.TryGetValue(member.MemberName, out var field))
        {
            context.IL.Emit(OpCodes.Ldfld, field.Definition);
            return field.Type;
        }

        if (targetType.ClrType is not null
            && IsValueTupleType(targetType.ClrType)
            && int.TryParse(member.MemberName, out var tupleIndex)
            && tupleIndex >= 0
            && tupleIndex < targetType.Args.Count)
        {
            var temp = NewTemp(targetType, context);
            context.IL.Emit(OpCodes.Stloc, temp);
            EmitLoadTupleItem(context.IL, temp, targetType.ClrType, tupleIndex, out var slotClrType);
            var itemType = targetType.Args[tupleIndex];
            EmitConvert(TypeSystem.FromClrType(slotClrType), itemType, context.IL);
            return itemType;
        }

        if (targetType.ClrType is not null)
        {
            var memberName = member.MemberName;
            var valueReceiver = targetType.ClrType.IsValueType;
            var property = _resolver.ResolveProperty(targetType.ClrType, memberName, isStatic: false);
            if (property is not null)
            {
                if (valueReceiver)
                {
                    var temp = NewTemp(targetType, context);
                    context.IL.Emit(OpCodes.Stloc, temp);
                    context.IL.Emit(OpCodes.Ldloca, temp);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(property.GetMethod!));
                }
                else
                {
                    context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(property.GetMethod!));
                }

                return TypeSystem.FromClrType(property.PropertyType);
            }

            var fieldInfo = _resolver.ResolveField(targetType.ClrType, memberName, isStatic: false);
            if (fieldInfo is not null)
            {
                if (valueReceiver)
                {
                    var temp = NewTemp(targetType, context);
                    context.IL.Emit(OpCodes.Stloc, temp);
                    context.IL.Emit(OpCodes.Ldloca, temp);
                    context.IL.Emit(OpCodes.Ldfld, _module.ImportReference(fieldInfo));
                }
                else
                {
                    context.IL.Emit(OpCodes.Ldfld, _module.ImportReference(fieldInfo));
                }

                var fieldType = TypeSystem.FromClrType(fieldInfo.FieldType);
                return fieldType;
            }
        }

        throw new InvalidOperationException($"unknown member `{member.MemberName}` on {TypeSystem.Display(targetType)}");
    }

    private BloodType EmitDotnetStaticMember(Type type, string memberName, ILProcessor il)
    {
        var property = _resolver.ResolveProperty(type, memberName, isStatic: true);
        if (property is not null)
        {
            il.Emit(OpCodes.Call, _module.ImportReference(property.GetMethod!));
            return TypeSystem.FromClrType(property.PropertyType);
        }

        var field = _resolver.ResolveField(type, memberName, isStatic: true);
        if (field is not null)
        {
            if (field.IsLiteral)
            {
                EmitClrConstant(field.GetRawConstantValue(), field.FieldType, il);
            }
            else
            {
                il.Emit(OpCodes.Ldsfld, _module.ImportReference(field));
            }

            return TypeSystem.FromClrType(field.FieldType);
        }

        throw new InvalidOperationException($"no .NET static member `{type.FullName}.{memberName}`");
    }

    private static void EmitClrConstant(object? value, Type type, ILProcessor il)
    {
        if (type.IsEnum)
        {
            type = Enum.GetUnderlyingType(type);
        }

        switch (value)
        {
            case null:
                il.Emit(OpCodes.Ldnull);
                break;
            case bool b:
                il.Emit(b ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                break;
            case char c:
                il.Emit(OpCodes.Ldc_I4, (int)c);
                break;
            case sbyte sb:
                il.Emit(OpCodes.Ldc_I4, sb);
                break;
            case byte by:
                il.Emit(OpCodes.Ldc_I4, by);
                break;
            case short s:
                il.Emit(OpCodes.Ldc_I4, s);
                break;
            case ushort us:
                il.Emit(OpCodes.Ldc_I4, us);
                break;
            case int i:
                il.Emit(OpCodes.Ldc_I4, i);
                break;
            case uint ui:
                il.Emit(OpCodes.Ldc_I4, unchecked((int)ui));
                break;
            case long l:
                il.Emit(OpCodes.Ldc_I8, l);
                break;
            case ulong ul:
                il.Emit(OpCodes.Ldc_I8, unchecked((long)ul));
                break;
            case float f:
                il.Emit(OpCodes.Ldc_R4, f);
                break;
            case double d:
                il.Emit(OpCodes.Ldc_R8, d);
                break;
            case string str:
                il.Emit(OpCodes.Ldstr, str);
                break;
            default:
                throw new InvalidOperationException($"unsupported .NET constant type `{type.FullName}`");
        }
    }

    private BloodType InferMember(MemberExpr member, MethodContext context, BloodType? expected)
    {
        if (member.Target is IdentifierExpr path)
        {
            if (TryResolveEnumVariantPath(path.Name + "." + member.MemberName, context.Namespace, out _, out _))
            {
                return new BloodType(BloodTypeKind.User, ResolveUserTypeName(path.Name + "." + member.MemberName, context.Namespace));
            }

            if (TrySplitDotnetTypeMember(path.Name + "." + member.MemberName, out var type, out var memberName))
            {
                var property = _resolver.ResolveProperty(type, memberName, isStatic: true);
                if (property is not null)
                {
                    return TypeSystem.FromClrType(property.PropertyType);
                }

                var field = _resolver.ResolveField(type, memberName, isStatic: true);
                if (field is not null)
                {
                    return TypeSystem.FromClrType(field.FieldType);
                }

                throw new InvalidOperationException($"no .NET static member `{type.FullName}.{memberName}`");
            }
        }

        var target = InferExpr(member.Target, context);
        if (member.MemberName == "len" && target.Kind is BloodTypeKind.Array or BloodTypeKind.Vec or BloodTypeKind.Str)
        {
            return BloodType.U64;
        }

        if (member.MemberName == "len" && target.ClrType == typeof(ByteSlice))
        {
            return BloodType.U64;
        }

        if (target.Kind == BloodTypeKind.User && _types.TryGetValue(target.Name, out var info))
        {
            if (info.Fields.TryGetValue(member.MemberName, out var field))
            {
                return field.Type;
            }
        }

        if (target.ClrType is not null
            && IsValueTupleType(target.ClrType)
            && int.TryParse(member.MemberName, out var tupleIndex)
            && tupleIndex >= 0
            && tupleIndex < target.Args.Count)
        {
            return target.Args[tupleIndex];
        }

        if (target.ClrType is not null)
        {
            var memberName = member.MemberName;
            var property = _resolver.ResolveProperty(target.ClrType, memberName, isStatic: false);
            if (property is not null)
            {
                return TypeSystem.FromClrType(property.PropertyType);
            }

            var field = _resolver.ResolveField(target.ClrType, memberName, isStatic: false);
            if (field is not null)
            {
                return TypeSystem.FromClrType(field.FieldType);
            }
        }

        throw new InvalidOperationException(
            $"unknown member `{member.MemberName}` on {TypeSystem.Display(target)} from `{member.Target}` in `{context.Function.Key}`");
    }

    private BloodType InferIndex(IndexExpr index, MethodContext context)
    {
        var target = InferExpr(index.Target, context);
        if (index.Index is RangeExpr)
        {
            if (target.Kind == BloodTypeKind.Vec)
            {
                return target;
            }

            if (target.Kind == BloodTypeKind.Array)
            {
                return target.Element is { Kind: BloodTypeKind.U8 }
                    ? TypeSystem.FromClrType(typeof(ByteSlice))
                    : target;
            }

            if (target.Kind == BloodTypeKind.Str)
            {
                return BloodType.Str;
            }

            if (target.ClrType == typeof(ByteSlice))
            {
                return target;
            }
        }

        if (target.Kind == BloodTypeKind.Vec)
        {
            return target.Args[0];
        }

        if (target.Kind == BloodTypeKind.Array)
        {
            return target.Element!;
        }

        if (target.ClrType == typeof(ByteSlice))
        {
            return BloodType.U8;
        }

        if (target.Kind == BloodTypeKind.Str)
        {
            return BloodType.Str;
        }

        if (target.ClrType is not null)
        {
            var itemProperty = target.ClrType.GetProperty("Item");
            if (itemProperty?.GetMethod is not null && itemProperty.GetIndexParameters().Length == 1)
            {
                return TypeSystem.FromClrType(itemProperty.PropertyType);
            }
        }

        throw new InvalidOperationException($"cannot index {TypeSystem.Display(target)}");
    }

    private void EmitComparison(string op, BloodType operandType, ILProcessor il)
    {
        var unsigned = operandType.IsInteger && !operandType.IsSignedInteger;
        var unorderedGuard = unsigned || operandType.IsFloat;
        switch (op)
        {
            case "==":
                il.Emit(OpCodes.Ceq);
                break;
            case "!=":
                il.Emit(OpCodes.Ceq);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ceq);
                break;
            case "<":
                il.Emit(unsigned ? OpCodes.Clt_Un : OpCodes.Clt);
                break;
            case "<=":
                il.Emit(unorderedGuard ? OpCodes.Cgt_Un : OpCodes.Cgt);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ceq);
                break;
            case ">":
                il.Emit(unsigned ? OpCodes.Cgt_Un : OpCodes.Cgt);
                break;
            case ">=":
                il.Emit(unorderedGuard ? OpCodes.Clt_Un : OpCodes.Clt);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ceq);
                break;
            default:
                throw new InvalidOperationException($"unknown comparison `{op}`");
        }
    }

    private void EmitCompare(
        OpCode clt,
        OpCode cltUn,
        OpCode cgt,
        OpCode cgtUn,
        string comparison,
        BloodType type,
        ILProcessor il)
    {
        EmitComparison(comparison, type, il);
    }

    private void EmitCompoundOp(string assignmentOperator, BloodType type, ILProcessor il)
    {
        var op = assignmentOperator switch
        {
            "+=" => OpCodes.Add,
            "-=" => OpCodes.Sub,
            "*=" => OpCodes.Mul,
            "/=" => type.IsSignedInteger || type.IsFloat ? OpCodes.Div : OpCodes.Div_Un,
            "%=" => type.IsSignedInteger || type.IsFloat ? OpCodes.Rem : OpCodes.Rem_Un,
            "<<=" => OpCodes.Shl,
            ">>=" => type.IsSignedInteger ? OpCodes.Shr : OpCodes.Shr_Un,
            "&=" => OpCodes.And,
            "|=" => OpCodes.Or,
            "^=" => OpCodes.Xor,
            _ => throw new InvalidOperationException($"unsupported compound assignment `{assignmentOperator}`"),
        };
        il.Emit(op);
    }

    private BloodType CommonComparableType(BloodType left, BloodType right)
    {
        if (left.IsNumeric && right.IsNumeric)
        {
            return TypeSystem.CommonNumeric(left, right);
        }

        return left;
    }

    private static bool IsByteSliceComparison(BloodType left, BloodType right) =>
        (left.ClrType == typeof(ByteSlice) || right.ClrType == typeof(ByteSlice))
        && IsByteSequenceType(left)
        && IsByteSequenceType(right);

    private static bool IsByteSequenceType(BloodType type) =>
        type.ClrType == typeof(ByteSlice)
        || (type.Kind == BloodTypeKind.Array && type.Element is { Kind: BloodTypeKind.U8 })
        || (type.Kind == BloodTypeKind.Vec && type.Args[0].Kind == BloodTypeKind.U8);

    private BloodType EmitStringExpr(StringExpr expr, MethodContext context)
    {
        if (expr.IsBytes)
        {
            return EmitByteStringExpr(expr, context);
        }

        if (expr.IsRaw)
        {
            context.IL.Emit(OpCodes.Ldstr, expr.RawText);
            return BloodType.Str;
        }

        var segments = ParseStringSegments(expr.RawText, context);
        if (segments.Count == 1 && segments[0] is string literal)
        {
            context.IL.Emit(OpCodes.Ldstr, literal);
            return BloodType.Str;
        }

        var arrayType = new BloodType(BloodTypeKind.Array, "StringArray", Element: BloodType.Str, ClrType: typeof(string[]));
        context.IL.Emit(OpCodes.Ldc_I4, segments.Count);
        context.IL.Emit(OpCodes.Newarr, _module.TypeSystem.String);
        var local = NewTemp(arrayType, context);
        context.IL.Emit(OpCodes.Stloc, local);
        for (var i = 0; i < segments.Count; i++)
        {
            context.IL.Emit(OpCodes.Ldloc, local);
            context.IL.Emit(OpCodes.Ldc_I4, i);
            if (segments[i] is string text)
            {
                context.IL.Emit(OpCodes.Ldstr, text);
            }
            else
            {
                var segmentExpr = (Expr)segments[i];
                var valueType = EmitExpr(segmentExpr, null, context);
                if (IsValueType(valueType))
                {
                    context.IL.Emit(OpCodes.Box, TypeRef(valueType));
                }
                else if (valueType.Kind == BloodTypeKind.Any)
                {
                    // already object
                }

                context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.ToStr))!));
            }

            context.IL.Emit(OpCodes.Stelem_Ref);
        }

        context.IL.Emit(OpCodes.Ldloc, local);
        context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.JoinStrings))!));
        return BloodType.Str;
    }

    private BloodType EmitByteStringExpr(StringExpr expr, MethodContext context)
    {
        var bytes = DecodeByteString(expr.RawText);
        var arrayType = BloodType.Array(BloodType.U8);
        context.IL.Emit(OpCodes.Ldc_I4, bytes.Length);
        context.IL.Emit(OpCodes.Newarr, _module.TypeSystem.Byte);
        var local = NewTemp(arrayType, context);
        context.IL.Emit(OpCodes.Stloc, local);
        for (var i = 0; i < bytes.Length; i++)
        {
            context.IL.Emit(OpCodes.Ldloc, local);
            context.IL.Emit(OpCodes.Ldc_I4, i);
            context.IL.Emit(OpCodes.Ldc_I4, (int)bytes[i]);
            context.IL.Emit(OpCodes.Stelem_I1);
        }

        context.IL.Emit(OpCodes.Ldloc, local);
        return arrayType;
    }

    private static byte[] DecodeByteString(string raw)
    {
        var bytes = new List<byte>(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch != '\\' || i + 1 >= raw.Length)
            {
                AppendText(raw, ref i, bytes);
                continue;
            }

            var esc = raw[++i];
            switch (esc)
            {
                case 'n': bytes.Add((byte)'\n'); break;
                case 'r': bytes.Add((byte)'\r'); break;
                case 't': bytes.Add((byte)'\t'); break;
                case '0': bytes.Add(0); break;
                case '\\': bytes.Add((byte)'\\'); break;
                case '"': bytes.Add((byte)'"'); break;
                case '\'': bytes.Add((byte)'\''); break;
                case 'x':
                {
                    var value = 0;
                    for (var digit = 0; digit < 2 && i + 1 < raw.Length; digit++)
                    {
                        var parsed = HexValue(raw[i + 1]);
                        if (parsed < 0)
                        {
                            break;
                        }

                        value = (value << 4) | parsed;
                        i++;
                    }

                    bytes.Add((byte)value);
                    break;
                }
                case 'u':
                {
                    var scalar = -1;
                    if (i + 1 < raw.Length && raw[i + 1] == '{')
                    {
                        var end = raw.IndexOf('}', i + 2);
                        if (end > i + 2)
                        {
                            scalar = ParseHex(raw[(i + 2)..end]);
                            i = end;
                        }
                    }
                    else
                    {
                        scalar = ParseHex(raw.Substring(i + 1, Math.Min(4, raw.Length - i - 1)));
                        i = Math.Min(raw.Length - 1, i + 4);
                    }

                    if (scalar is >= 0 and <= 0x10ffff and not (>= 0xd800 and <= 0xdfff))
                    {
                        bytes.AddRange(Encoding.UTF8.GetBytes(char.ConvertFromUtf32(scalar)));
                    }

                    break;
                }
                default:
                    bytes.Add((byte)esc);
                    break;
            }
        }

        return bytes.ToArray();
    }

    private static void AppendText(string raw, ref int index, List<byte> bytes)
    {
        if (char.IsHighSurrogate(raw[index]) && index + 1 < raw.Length && char.IsLowSurrogate(raw[index + 1]))
        {
            bytes.AddRange(Encoding.UTF8.GetBytes(raw.Substring(index, 2)));
            index++;
            return;
        }

        bytes.AddRange(Encoding.UTF8.GetBytes(raw[index].ToString()));
    }

    private static int HexValue(char ch) =>
        ch is >= '0' and <= '9' ? ch - '0' :
        ch is >= 'a' and <= 'f' ? ch - 'a' + 10 :
        ch is >= 'A' and <= 'F' ? ch - 'A' + 10 : -1;

    private static int ParseHex(string text)
    {
        var value = 0;
        foreach (var ch in text)
        {
            var digit = HexValue(ch);
            if (digit < 0)
            {
                return -1;
            }

            value = (value << 4) | digit;
        }

        return value;
    }

    private List<object> ParseStringSegments(
        string raw,
        MethodContext? context,
        bool rawString = false,
        bool preserveEmptyLiterals = false)
    {
        var segments = new List<object>();
        var literal = new StringBuilder();

        void FlushLiteral(bool force = false)
        {
            if (literal.Length > 0 || force)
            {
                segments.Add(Parser.DecodeString(literal.ToString(), rawString));
                literal.Clear();
            }
        }

        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch == '\\' && i + 1 < raw.Length)
            {
                literal.Append(ch);
                literal.Append(raw[++i]);
                continue;
            }

            if (ch != '$')
            {
                literal.Append(ch);
                continue;
            }

            if (i + 1 < raw.Length && raw[i + 1] == '$')
            {
                literal.Append('$');
                i++;
                continue;
            }

            if (i + 1 < raw.Length && raw[i + 1] == '{')
            {
                var start = i + 2;
                var depth = 1;
                var end = start;
                while (end < raw.Length && depth > 0)
                {
                    if (raw[end] == '{') depth++;
                    else if (raw[end] == '}') depth--;
                    end++;
                }

                if (depth != 0)
                {
                    throw new InvalidOperationException("unterminated string interpolation");
                }

                FlushLiteral(preserveEmptyLiterals);
                var expressionText = raw[start..(end - 1)];
                var tokens = new Lexer(_program.FilePath, expressionText).Lex();
                var parser = new Parser(_program.FilePath, tokens);
                segments.Add(parser.ParseStandaloneExpression());
                i = end - 1;
                continue;
            }

            if (i + 1 < raw.Length && (char.IsLetter(raw[i + 1]) || raw[i + 1] == '_'))
            {
                var start = i + 1;
                var end = start + 1;
                while (end < raw.Length && (char.IsLetterOrDigit(raw[end]) || raw[end] == '_'))
                {
                    end++;
                }

                FlushLiteral(preserveEmptyLiterals);
                segments.Add(new IdentifierExpr(raw[start..end]));
                i = end - 1;
                continue;
            }

            literal.Append('$');
        }

        FlushLiteral(preserveEmptyLiterals);
        if (segments.Count == 0)
        {
            segments.Add("");
        }

        return segments;
    }

    private void EmitStringValue(Expr value, MethodContext context)
    {
        if (value is StringExpr stringExpr)
        {
            EmitStringExpr(stringExpr, context);
            return;
        }

        var type = EmitExpr(value, null, context);
        if (IsValueType(type))
        {
            context.IL.Emit(OpCodes.Box, TypeRef(type));
        }

        context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.ToStr))!));
    }

    private BloodType EmitConstantExpr(Expr expr, string ns, BloodType? target, ILProcessor il)
    {
        if (expr is LiteralExpr literal)
        {
            return EmitLiteral(literal, target, il);
        }

        if (expr is StringExpr stringExpr)
        {
            if (stringExpr.RawText.Contains('$'))
            {
                throw new InvalidOperationException("interpolated string constants are not supported yet");
            }

            il.Emit(OpCodes.Ldstr, Parser.DecodeString(stringExpr.RawText, stringExpr.IsRaw));
            return BloodType.Str;
        }

        if (expr is UnaryExpr unary)
        {
            if (unary.Operator == "!")
            {
                var logicalOperand = EmitConstantExpr(unary.Operand, ns, BloodType.Bool, il);
                EmitConvert(logicalOperand, BloodType.Bool, il);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ceq);
                return BloodType.Bool;
            }

            if (unary.Operator is not ("-" or "~" or "+"))
            {
                throw new InvalidOperationException(
                    $"unsupported unary constant operator `{unary.Operator}` in the managed backend");
            }

            if (unary.Operator == "+")
            {
                return EmitConstantExpr(unary.Operand, ns, target, il);
            }

            var operand = EmitConstantExpr(
                unary.Operand,
                ns,
                target is { IsNumeric: true } ? target : null,
                il);
            if (!operand.IsNumeric)
            {
                throw new InvalidOperationException(
                    $"constant `{unary.Operator}` requires a numeric operand, got {TypeSystem.Display(operand)}");
            }

            il.Emit(unary.Operator == "-" ? OpCodes.Neg : OpCodes.Not);
            return operand;
        }

        if (expr is BinaryExpr binary)
        {
            return EmitConstantBinary(binary, ns, target, il);
        }

        if (expr is IdentifierExpr builtinConstant
            && TryEmitBuiltinConstant(builtinConstant.Name, il, out var builtinConstantType))
        {
            return builtinConstantType;
        }

        if (expr is IdentifierExpr constantIdentifier)
        {
            var name = constantIdentifier.Name;
            if (target is { Kind: BloodTypeKind.User }
                && _types.TryGetValue(target.Name, out var expectedEnum)
                && expectedEnum.Enum is not null)
            {
                var variantName = name.StartsWith('.') ? name[1..] : name;
                if (expectedEnum.Variants.TryGetValue(variantName, out var expectedVariant))
                {
                    return EmitEnumVariant(expectedEnum, expectedVariant, [], il);
                }
            }

            if (IsOptionNoneName(name))
            {
                var optionType = target is { Kind: BloodTypeKind.Option }
                    ? target
                    : new BloodType(BloodTypeKind.Option, "Option", [BloodType.Any], BloodType.Any);
                EmitGenericHelper("None", [optionType.Args[0]], il);
                return optionType;
            }

            if (TryResolveConst(name, ns, out var referencedConstant))
            {
                var referencedTarget = referencedConstant.Type is null
                    ? target
                    : ResolveType(referencedConstant.Type, referencedConstant.Namespace);
                return EmitConstantExpr(
                    referencedConstant.Value,
                    referencedConstant.Namespace,
                    referencedTarget,
                    il);
            }
        }

        if (expr is IdentifierExpr identifier
            && TryResolveEnumVariantPath(identifier.Name, ns, out var enumInfo, out var enumVariant))
        {
            return EmitEnumVariant(enumInfo, enumVariant, [], il);
        }

        if (expr is ArrayExpr arrayExpr)
        {
            var collection = target;
            if (collection is null)
            {
                var element = arrayExpr.Elements.Count > 0 && arrayExpr.Elements[0] is LiteralExpr firstLiteral
                    ? InferLiteral(firstLiteral, null)
                    : BloodType.I64;
                collection = BloodType.Vec(element);
            }

            if (collection.Kind == BloodTypeKind.Array)
            {
                var element = collection.Element!;
                il.Emit(OpCodes.Ldc_I4, arrayExpr.Elements.Count);
                il.Emit(OpCodes.Newarr, TypeRef(element));
                var temp = new VariableDefinition(TypeRef(collection));
                il.Body.Variables.Add(temp);
                il.Emit(OpCodes.Stloc, temp);
                for (var i = 0; i < arrayExpr.Elements.Count; i++)
                {
                    il.Emit(OpCodes.Ldloc, temp);
                    il.Emit(OpCodes.Ldc_I4, i);
                    var itemType = EmitConstantExpr(arrayExpr.Elements[i], ns, element, il);
                    if (!SameType(itemType, element))
                    {
                        EmitConvert(itemType, element, il);
                    }

                    EmitArrayStore(element, il);
                }

                il.Emit(OpCodes.Ldloc, temp);
                return collection;
            }

            if (collection.Kind == BloodTypeKind.Vec)
            {
                var element = collection.Args[0];
                il.Emit(OpCodes.Newobj, ListCtorRef(element));
                var temp = new VariableDefinition(TypeRef(collection));
                il.Body.Variables.Add(temp);
                il.Emit(OpCodes.Stloc, temp);
                foreach (var item in arrayExpr.Elements)
                {
                    il.Emit(OpCodes.Ldloc, temp);
                    var itemType = EmitConstantExpr(item, ns, element, il);
                    if (!SameType(itemType, element))
                    {
                        EmitConvert(itemType, element, il);
                    }

                    EmitGenericHelper(nameof(Helpers.Push), [element], il);
                }

                il.Emit(OpCodes.Ldloc, temp);
                return collection;
            }

            throw new InvalidOperationException("unsupported constant array target type");
        }

        if (expr is StructLiteralExpr literalStruct
            && TryResolveStructOrEnum(literalStruct.TypeName, ns, out var userInfo))
        {
            if (userInfo.Enum is not null)
            {
                var dot = literalStruct.TypeName.LastIndexOf('.');
                var variantName = dot >= 0 ? literalStruct.TypeName[(dot + 1)..] : literalStruct.TypeName;
                if (!userInfo.Variants.TryGetValue(variantName, out var variant))
                {
                    throw new InvalidOperationException($"unknown enum variant `{literalStruct.TypeName}`");
                }

                foreach (var (fieldName, _) in variant.Node.Fields.Select(f => (f.Name, f)))
                {
                    var supplied = literalStruct.Fields.FirstOrDefault(f => f.Name == fieldName);
                    var fieldType = variant.Fields.TryGetValue(fieldName, out var info) ? info.Type : BloodType.Any;
                    var valueExpr = supplied.Value ?? throw new InvalidOperationException(
                        $"missing field `{fieldName}` for `{literalStruct.TypeName}`");
                    var valueType = EmitConstantExpr(valueExpr, ns, fieldType, il);
                    if (!SameType(valueType, fieldType))
                    {
                        EmitConvert(valueType, fieldType, il);
                    }
                }

                il.Emit(OpCodes.Call, variant.Factory!);
                return new BloodType(BloodTypeKind.User, userInfo.FullName);
            }

            il.Emit(OpCodes.Newobj, userInfo.Constructor!);
            var structType = new BloodType(BloodTypeKind.User, userInfo.FullName);
            var structTemp = new VariableDefinition(TypeRef(structType));
            il.Body.Variables.Add(structTemp);
            il.Emit(OpCodes.Stloc, structTemp);
            foreach (var (fieldName, fieldValue) in literalStruct.Fields)
            {
                if (!userInfo.Fields.TryGetValue(fieldName, out var field))
                {
                    throw new InvalidOperationException($"unknown field `{userInfo.FullName}.{fieldName}`");
                }

                il.Emit(OpCodes.Ldloc, structTemp);
                var valueType = EmitConstantExpr(fieldValue, ns, field.Type, il);
                if (!SameType(valueType, field.Type))
                {
                    EmitConvert(valueType, field.Type, il);
                }

                il.Emit(OpCodes.Stfld, field.Definition);
            }

            il.Emit(OpCodes.Ldloc, structTemp);
            return structType;
        }

        throw new InvalidOperationException(
            $"unsupported constant expression `{expr.GetType().Name}` in the managed backend: {expr}");
    }

    private BloodType InferConstantExprType(Expr expr, string ns, BloodType? target)
    {
        switch (expr)
        {
            case LiteralExpr literal:
                return InferLiteral(literal, target);
            case StringExpr stringExpr:
                return stringExpr.IsBytes ? BloodType.Array(BloodType.U8) : BloodType.Str;
            case UnaryExpr unary:
                if (unary.Operator == "!")
                {
                    return BloodType.Bool;
                }

                return target is { IsNumeric: true }
                    ? target
                    : InferConstantExprType(unary.Operand, ns, target);
            case BinaryExpr binary when binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">="
                or "&&" or "||":
                return BloodType.Bool;
            case BinaryExpr binary:
            {
                var left = InferConstantExprType(binary.Left, ns, target is { IsNumeric: true } ? target : null);
                var right = InferConstantExprType(binary.Right, ns, target is { IsNumeric: true } ? target : null);
                if (binary.Operator == "+" && (left.Kind == BloodTypeKind.Str || right.Kind == BloodTypeKind.Str))
                {
                    return BloodType.Str;
                }

                if (target is { IsNumeric: true })
                {
                    return target;
                }

                return left.IsNumeric && right.IsNumeric
                    ? TypeSystem.CommonNumeric(left, right)
                    : left;
            }
            case IdentifierExpr identifier:
            {
                var name = identifier.Name;
                if (TryGetBuiltinConstant(name, out _, out var builtinType)
                    || TryGetFloatConstant(name, out _, out builtinType))
                {
                    return builtinType;
                }

                if (IsOptionNoneName(name))
                {
                    return target is { Kind: BloodTypeKind.Option }
                        ? target
                        : new BloodType(BloodTypeKind.Option, "Option", [BloodType.Any], BloodType.Any);
                }

                if (TryResolveConst(name, ns, out var referenced))
                {
                    return referenced.Type is not null
                        ? ResolveType(referenced.Type, referenced.Namespace)
                        : InferConstantExprType(referenced.Value, referenced.Namespace, target);
                }

                if (TryResolveEnumVariantPath(name, ns, out var enumInfo, out _))
                {
                    return new BloodType(BloodTypeKind.User, enumInfo.FullName);
                }

                break;
            }
            case ArrayExpr array:
            {
                if (target is not null && (target.Kind == BloodTypeKind.Vec || target.Kind == BloodTypeKind.Array))
                {
                    return target;
                }

                var element = array.Elements.Count > 0
                    ? InferConstantExprType(array.Elements[0], ns, null)
                    : BloodType.I64;
                return BloodType.Vec(element);
            }
            case StructLiteralExpr literal when TryResolveStructOrEnum(literal.TypeName, ns, out var user):
                return new BloodType(BloodTypeKind.User, user.FullName);
        }

        throw new InvalidOperationException(
            $"cannot infer constant expression `{expr.GetType().Name}` in the managed backend: {expr}");
    }

    private BloodType EmitConstantBinary(BinaryExpr binary, string ns, BloodType? target, ILProcessor il)
    {
        if (binary.Operator is "&&" or "||")
        {
            var left = EmitConstantExpr(binary.Left, ns, BloodType.Bool, il);
            EmitConvert(left, BloodType.Bool, il);
            var end = Instruction.Create(OpCodes.Nop);
            if (binary.Operator == "&&")
            {
                var falseValue = Instruction.Create(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Brfalse, falseValue);
                var right = EmitConstantExpr(binary.Right, ns, BloodType.Bool, il);
                EmitConvert(right, BloodType.Bool, il);
                il.Emit(OpCodes.Br, end);
                il.Append(falseValue);
                il.Emit(OpCodes.Br, end);
            }
            else
            {
                var trueValue = Instruction.Create(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Brtrue, trueValue);
                var right = EmitConstantExpr(binary.Right, ns, BloodType.Bool, il);
                EmitConvert(right, BloodType.Bool, il);
                il.Emit(OpCodes.Br, end);
                il.Append(trueValue);
                il.Emit(OpCodes.Br, end);
            }

            il.Append(end);
            return BloodType.Bool;
        }

        if (binary.Operator is "==" or "!=" or "<" or "<=" or ">" or ">=")
        {
            var leftType = InferConstantExprType(binary.Left, ns, null);
            var rightType = InferConstantExprType(binary.Right, ns, null);
            var common = target is { IsNumeric: true } && leftType.IsNumeric && rightType.IsNumeric
                ? target
                : leftType.IsNumeric && rightType.IsNumeric
                    ? TypeSystem.CommonNumeric(leftType, rightType)
                    : leftType;
            if (binary.Operator is "==" or "!="
                && (common.Kind == BloodTypeKind.Str || rightType.Kind == BloodTypeKind.Str))
            {
                EmitConstantExpr(binary.Left, ns, BloodType.Str, il);
                EmitConstantExpr(binary.Right, ns, BloodType.Str, il);
                il.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(string).GetMethod(nameof(string.Equals), [typeof(string), typeof(string)])!));
            }
            else
            {
                var actualLeft = EmitConstantExpr(binary.Left, ns, common, il);
                EmitConvert(actualLeft, common, il);
                var actualRight = EmitConstantExpr(binary.Right, ns, common, il);
                EmitConvert(actualRight, common, il);
                if (binary.Operator is "==" or "!="
                    && (common.Kind is BloodTypeKind.User or BloodTypeKind.Vec or BloodTypeKind.Option
                        or BloodTypeKind.Result or BloodTypeKind.Array || IsSetType(common)))
                {
                    EmitGenericHelper("ValueEquals", [common], il);
                }
                else
                {
                    EmitComparison(binary.Operator, common, il);
                    return BloodType.Bool;
                }
            }

            if (binary.Operator == "!=")
            {
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ceq);
            }

            return BloodType.Bool;
        }

        if (binary.Operator == "+" && target?.Kind == BloodTypeKind.Str)
        {
            EmitConstantExpr(binary.Left, ns, BloodType.Str, il);
            EmitConstantExpr(binary.Right, ns, BloodType.Str, il);
            il.Emit(OpCodes.Call, _module.ImportReference(
                typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string)])!));
            return BloodType.Str;
        }

        var leftNumeric = InferConstantExprType(binary.Left, ns, target is { IsNumeric: true } ? target : null);
        var rightNumeric = InferConstantExprType(binary.Right, ns, target is { IsNumeric: true } ? target : null);
        var arithmetic = target is { IsNumeric: true }
            ? target
            : leftNumeric.IsNumeric && rightNumeric.IsNumeric
                ? TypeSystem.CommonNumeric(leftNumeric, rightNumeric)
                : leftNumeric;
        if (!arithmetic.IsNumeric)
        {
            throw new InvalidOperationException(
                $"constant operator `{binary.Operator}` requires numeric operands");
        }

        var leftValue = EmitConstantExpr(binary.Left, ns, arithmetic, il);
        EmitConvert(leftValue, arithmetic, il);
        if (binary.Operator is "<<" or ">>")
        {
            var shift = EmitConstantExpr(binary.Right, ns, BloodType.I32, il);
            EmitConvert(shift, BloodType.I32, il);
            il.Emit(binary.Operator == "<<" ? OpCodes.Shl : arithmetic.IsSignedInteger ? OpCodes.Shr : OpCodes.Shr_Un);
            return arithmetic;
        }

        var rightValue = EmitConstantExpr(binary.Right, ns, arithmetic, il);
        EmitConvert(rightValue, arithmetic, il);
        il.Emit(binary.Operator switch
        {
            "+" => OpCodes.Add,
            "-" => OpCodes.Sub,
            "*" => OpCodes.Mul,
            "/" => arithmetic.IsSignedInteger || arithmetic.IsFloat ? OpCodes.Div : OpCodes.Div_Un,
            "%" => arithmetic.IsSignedInteger || arithmetic.IsFloat ? OpCodes.Rem : OpCodes.Rem_Un,
            "&" => OpCodes.And,
            "|" => OpCodes.Or,
            "^" => OpCodes.Xor,
            _ => throw new InvalidOperationException(
                $"unsupported constant operator `{binary.Operator}` in the managed backend"),
        });
        return arithmetic;
    }

    private static bool IsOptionNoneName(string name) => name is ".None" or "Option.None";

    private static BloodType HexValuesType() =>
        new(BloodTypeKind.Array, "Array<u8>", [BloodType.U8], BloodType.U8, 256, typeof(byte[]));

    private void EmitDefault(BloodType type, ILProcessor il)
    {
        if (type.Kind == BloodTypeKind.Unit)
        {
            return;
        }

        if (type.Kind == BloodTypeKind.Dotnet && type.ClrType is { IsValueType: true })
        {
            var temp = new VariableDefinition(TypeRef(type));
            il.Body.Variables.Add(temp);
            il.Emit(OpCodes.Ldloca, temp);
            il.Emit(OpCodes.Initobj, TypeRef(type));
            il.Emit(OpCodes.Ldloc, temp);
            return;
        }

        if (type.Kind == BloodTypeKind.Bool || type.Kind == BloodTypeKind.Str
            || type.Kind == BloodTypeKind.Vec || type.Kind == BloodTypeKind.Array
            || type.Kind == BloodTypeKind.User || type.Kind == BloodTypeKind.Dotnet
            || type.Kind == BloodTypeKind.Any)
        {
            if (type.Kind == BloodTypeKind.Bool)
            {
                il.Emit(OpCodes.Ldc_I4_0);
            }
            else
            {
                il.Emit(OpCodes.Ldnull);
            }

            return;
        }

        if (type.IsFloat)
        {
            il.Emit(OpCodes.Ldc_R8, 0.0);
        }
        else if (type.IsInteger)
        {
            if (type.IsSignedInteger && type.Kind == BloodTypeKind.I64)
            {
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Conv_I8);
            }
            else if (type.Kind is BloodTypeKind.U64 or BloodTypeKind.ISize or BloodTypeKind.USize)
            {
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Conv_I8);
            }
            else
            {
                il.Emit(OpCodes.Ldc_I4_0);
            }
        }
        else
        {
            var temp = new VariableDefinition(TypeRef(type));
            il.Body.Variables.Add(temp);
            il.Emit(OpCodes.Ldloca, temp);
            il.Emit(OpCodes.Initobj, TypeRef(type));
            il.Emit(OpCodes.Ldloc, temp);
        }
    }

    private void EmitConvert(BloodType from, BloodType to, ILProcessor il)
    {
        if (SameType(from, to) || to.Kind == BloodTypeKind.Unit)
        {
            return;
        }

        if (to.Kind == BloodTypeKind.Any)
        {
            if (IsValueType(from))
            {
                il.Emit(OpCodes.Box, TypeRef(from));
            }

            return;
        }

        if (from.Kind == BloodTypeKind.Any
            || from is { Kind: BloodTypeKind.Dotnet, ClrType: not null } && from.ClrType == typeof(object))
        {
            if (IsValueType(to))
            {
                il.Emit(OpCodes.Unbox_Any, TypeRef(to));
            }
            else
            {
                il.Emit(OpCodes.Castclass, TypeRef(to));
            }

            return;
        }

        if (to.Kind == BloodTypeKind.Dotnet && to.ClrType == typeof(object))
        {
            if (IsValueType(from))
            {
                il.Emit(OpCodes.Box, TypeRef(from));
            }

            return;
        }

        if (to.Kind == BloodTypeKind.User
            && (from.Kind == BloodTypeKind.Any
                || from is { Kind: BloodTypeKind.Dotnet, ClrType: not null }
                    && from.ClrType == typeof(object)))
        {
            il.Emit(IsValueType(to) ? OpCodes.Unbox_Any : OpCodes.Castclass, TypeRef(to));
            return;
        }

        if (from.IsNumeric && to.IsNumeric)
        {
            if (from.IsInteger && !from.IsSignedInteger && to.IsFloat)
            {
                il.Emit(OpCodes.Conv_R_Un);
            }

            il.Emit(to.Kind switch
            {
                BloodTypeKind.F32 or BloodTypeKind.F16 => OpCodes.Conv_R4,
                BloodTypeKind.F64 => OpCodes.Conv_R8,
                BloodTypeKind.I8 => OpCodes.Conv_I1,
                BloodTypeKind.I16 => OpCodes.Conv_I2,
                BloodTypeKind.I32 => OpCodes.Conv_I4,
                BloodTypeKind.I64 when from.Kind is BloodTypeKind.U32 or BloodTypeKind.USize => OpCodes.Conv_U8,
                BloodTypeKind.I64 => OpCodes.Conv_I8,
                BloodTypeKind.U8 => OpCodes.Conv_U1,
                BloodTypeKind.U16 => OpCodes.Conv_U2,
                BloodTypeKind.U32 => OpCodes.Conv_U4,
                BloodTypeKind.U64 or BloodTypeKind.USize => OpCodes.Conv_U8,
                BloodTypeKind.ISize => OpCodes.Conv_I,
                _ => OpCodes.Nop,
            });
            return;
        }

        if (from.Kind == BloodTypeKind.Bool && to.IsNumeric)
        {
            il.Emit(to.Kind switch
            {
                BloodTypeKind.F32 or BloodTypeKind.F16 => OpCodes.Conv_R4,
                BloodTypeKind.F64 => OpCodes.Conv_R8,
                BloodTypeKind.I8 => OpCodes.Conv_I1,
                BloodTypeKind.I16 => OpCodes.Conv_I2,
                BloodTypeKind.I32 => OpCodes.Conv_I4,
                BloodTypeKind.I64 => OpCodes.Conv_I8,
                BloodTypeKind.U8 => OpCodes.Conv_U1,
                BloodTypeKind.U16 => OpCodes.Conv_U2,
                BloodTypeKind.U32 => OpCodes.Conv_U4,
                BloodTypeKind.U64 or BloodTypeKind.USize => OpCodes.Conv_U8,
                BloodTypeKind.ISize => OpCodes.Conv_I,
                _ => OpCodes.Conv_I4,
            });
            return;
        }

        if (to.ClrType == typeof(ByteSlice))
        {
            if (from.Kind == BloodTypeKind.Str)
            {
                il.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.Utf8Bytes))!));
                from = BloodType.Array(BloodType.U8);
            }
            if (from.Kind == BloodTypeKind.Array && from.Element is { Kind: BloodTypeKind.U8 })
            {
                il.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.AsByteSlice), [typeof(byte[])])!));
                return;
            }

            if (from.Kind == BloodTypeKind.Vec && from.Args[0].Kind == BloodTypeKind.U8)
            {
                il.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.AsByteSlice), [typeof(List<byte>)])!));
                return;
            }
        }

        if (to.Kind == BloodTypeKind.Dotnet && to.ClrType is not null)
        {
            if (from.ClrType is not null && to.ClrType.IsAssignableFrom(from.ClrType))
            {
                return;
            }

            il.Emit(OpCodes.Castclass, TypeRef(to));
            return;
        }

        if (from.Kind == BloodTypeKind.Str
            && to.Kind == BloodTypeKind.Array
            && to.Element is { Kind: BloodTypeKind.U8 })
        {
            il.Emit(OpCodes.Call, _module.ImportReference(
                typeof(Helpers).GetMethod(nameof(Helpers.Utf8Bytes))!));
            return;
        }

        if (from.ClrType == typeof(ByteSlice)
            && to.Kind == BloodTypeKind.Array
            && to.Element is { Kind: BloodTypeKind.U8 })
        {
            il.Emit(OpCodes.Call, _module.ImportReference(
                typeof(Helpers).GetMethod(nameof(Helpers.ByteSliceToArray))!));
            return;
        }

        if (from.Kind == BloodTypeKind.Array && to.Kind == BloodTypeKind.Array)
        {
            if (from.Element is not null && to.Element is not null && !SameType(from.Element, to.Element))
            {
                throw new InvalidOperationException(
                    $"cannot convert `{TypeSystem.Display(from)}` to `{TypeSystem.Display(to)}`");
            }

            return;
        }

        if (from.Kind == BloodTypeKind.Vec && to.Kind == BloodTypeKind.Vec)
        {
            if (!SameType(from.Args[0], to.Args[0]))
            {
                EmitVecConvert(from.Args[0], to.Args[0], il);
            }

            return;
        }

        if (from.Kind == BloodTypeKind.Vec && to.Kind == BloodTypeKind.Array && to.Element is not null)
        {
            EmitVecToArrayConvert(from.Args[0], to.Element, il);
            return;
        }

        throw new InvalidOperationException(
            $"cannot convert `{TypeSystem.Display(from)}` to `{TypeSystem.Display(to)}`");
    }

    private void EmitVecToArrayConvert(BloodType fromElement, BloodType toElement, ILProcessor il)
    {
        if (SameType(fromElement, toElement))
        {
            il.Emit(OpCodes.Callvirt, ListMethodRef(fromElement, "ToArray", BloodType.Array(toElement)));
            return;
        }

        var source = new VariableDefinition(TypeRef(BloodType.Vec(fromElement)));
        var target = new VariableDefinition(TypeRef(BloodType.Array(toElement)));
        var index = new VariableDefinition(_module.TypeSystem.Int32);
        il.Body.Variables.Add(source);
        il.Body.Variables.Add(target);
        il.Body.Variables.Add(index);
        il.Emit(OpCodes.Stloc, source);
        il.Emit(OpCodes.Ldloc, source);
        il.Emit(OpCodes.Callvirt, ListMethodRef(fromElement, "get_Count", BloodType.I32));
        il.Emit(OpCodes.Newarr, TypeRef(toElement));
        il.Emit(OpCodes.Stloc, target);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, index);
        var condition = Instruction.Create(OpCodes.Nop);
        var after = Instruction.Create(OpCodes.Nop);
        il.Append(condition);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, source);
        il.Emit(OpCodes.Callvirt, ListMethodRef(fromElement, "get_Count", BloodType.I32));
        il.Emit(OpCodes.Clt);
        il.Emit(OpCodes.Brfalse, after);
        il.Emit(OpCodes.Ldloc, target);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, source);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Callvirt, ListMethodRef(fromElement, "get_Item", fromElement, BloodType.I32));
        EmitConvert(fromElement, toElement, il);
        EmitArrayStore(toElement, il);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, condition);
        il.Append(after);
        il.Emit(OpCodes.Ldloc, target);
    }

    private void EmitVecConvert(BloodType fromElement, BloodType toElement, ILProcessor il)
    {
        var sourceLocal = new VariableDefinition(TypeRef(BloodType.Vec(fromElement)));
        il.Body.Variables.Add(sourceLocal);
        il.Emit(OpCodes.Stloc, sourceLocal);
        il.Emit(OpCodes.Newobj, ListCtorRef(toElement));
        var targetLocal = new VariableDefinition(TypeRef(BloodType.Vec(toElement)));
        il.Body.Variables.Add(targetLocal);
        il.Emit(OpCodes.Stloc, targetLocal);
        var indexLocal = new VariableDefinition(_module.TypeSystem.Int32);
        var itemLocal = new VariableDefinition(TypeRef(fromElement));
        il.Body.Variables.Add(indexLocal);
        il.Body.Variables.Add(itemLocal);
        var start = Instruction.Create(OpCodes.Nop);
        var end = Instruction.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Append(start);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, sourceLocal);
        il.Emit(OpCodes.Callvirt, ListMethodRef(fromElement, "get_Count", BloodType.I32));
        il.Emit(OpCodes.Clt);
        il.Emit(OpCodes.Brfalse, end);
        il.Emit(OpCodes.Ldloc, targetLocal);
        il.Emit(OpCodes.Ldloc, sourceLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Callvirt, ListMethodRef(fromElement, "get_Item", fromElement, BloodType.I32));
        il.Emit(OpCodes.Stloc, itemLocal);
        il.Emit(OpCodes.Ldloc, itemLocal);
        EmitConvert(fromElement, toElement, il);
        EmitGenericHelper(nameof(Helpers.Push), [toElement], il);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, start);
        il.Append(end);
        il.Emit(OpCodes.Ldloc, targetLocal);
    }

    private static bool SameType(BloodType a, BloodType b)
    {
        if (a.Kind != b.Kind || a.Name != b.Name)
        {
            return false;
        }

        if (a.Kind is BloodTypeKind.User or BloodTypeKind.Dotnet or BloodTypeKind.Function)
        {
            return true;
        }

        return a.Args.Count == b.Args.Count
            && a.Args.Zip(b.Args).All(pair => SameType(pair.First, pair.Second));
    }

    private void EmitIntegerConstant(ulong value, BloodType type, ILProcessor il)
    {
        var width = type.Kind is BloodTypeKind.I64 or BloodTypeKind.U64
            or BloodTypeKind.ISize or BloodTypeKind.USize ? 64 : 32;
        if (width == 64)
        {
            il.Emit(OpCodes.Ldc_I8, unchecked((long)value));
        }
        else
        {
            il.Emit(OpCodes.Ldc_I4, unchecked((int)(uint)value));
        }
    }

    private void EmitFloatConstant(double value, BloodType type, ILProcessor il)
    {
        if (type.Kind == BloodTypeKind.F32 || type.Kind == BloodTypeKind.F16)
        {
            il.Emit(OpCodes.Ldc_R4, (float)value);
        }
        else
        {
            il.Emit(OpCodes.Ldc_R8, value);
        }
    }

    private void EmitNumericConstant(long value, BloodType type, ILProcessor il)
    {
        if (type.IsFloat)
        {
            EmitFloatConstant(value, type, il);
        }
        else if (type.Kind is BloodTypeKind.I64 or BloodTypeKind.U64 or BloodTypeKind.ISize or BloodTypeKind.USize)
        {
            il.Emit(OpCodes.Ldc_I8, value);
        }
        else
        {
            il.Emit(OpCodes.Ldc_I4, (int)value);
        }
    }

    private static (string Raw, string? Suffix) SplitLiteral(string text)
    {
        var cleaned = text.Replace("_", "", StringComparison.Ordinal);
        foreach (var suffix in new[] { "usize", "isize", "u64", "u32", "u16", "u8", "i64", "i32", "i16", "i8", "f16", "f32", "f64" })
        {
            if (cleaned.EndsWith(suffix, StringComparison.Ordinal) && cleaned.Length > suffix.Length)
            {
                return (cleaned[..^suffix.Length], suffix);
            }
        }

        return (cleaned, null);
    }

    private static string? LiteralSuffix(string text) => SplitLiteral(text).Suffix;

    private static ulong ParseUnsigned(string raw)
    {
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return Convert.ToUInt64(raw[2..], 16);
        }

        if (raw.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            return Convert.ToUInt64(raw[2..], 2);
        }

        return ulong.Parse(raw, CultureInfo.InvariantCulture);
    }

    private void EmitArrayStore(BloodType elementType, ILProcessor il)
    {
        switch (elementType.Kind)
        {
            case BloodTypeKind.Bool:
            case BloodTypeKind.I8:
            case BloodTypeKind.U8:
                il.Emit(OpCodes.Stelem_I1);
                return;
            case BloodTypeKind.I16:
            case BloodTypeKind.U16:
                il.Emit(OpCodes.Stelem_I2);
                return;
            case BloodTypeKind.I32:
            case BloodTypeKind.U32:
                il.Emit(OpCodes.Stelem_I4);
                return;
            case BloodTypeKind.I64:
            case BloodTypeKind.U64:
                il.Emit(OpCodes.Stelem_I8);
                return;
            case BloodTypeKind.ISize:
            case BloodTypeKind.USize:
                il.Emit(OpCodes.Stelem_I);
                return;
            case BloodTypeKind.F32:
                il.Emit(OpCodes.Stelem_R4);
                return;
            case BloodTypeKind.F64:
                il.Emit(OpCodes.Stelem_R8);
                return;
        }

        if (IsValueType(elementType))
        {
            il.Emit(OpCodes.Stelem_Any, TypeRef(elementType));
        }
        else
        {
            il.Emit(OpCodes.Stelem_Ref);
        }
    }

    private void EmitArrayLoad(BloodType elementType, ILProcessor il)
    {
        switch (elementType.Kind)
        {
            case BloodTypeKind.Bool:
            case BloodTypeKind.U8:
                il.Emit(OpCodes.Ldelem_U1);
                return;
            case BloodTypeKind.I8:
                il.Emit(OpCodes.Ldelem_I1);
                return;
            case BloodTypeKind.I16:
                il.Emit(OpCodes.Ldelem_I2);
                return;
            case BloodTypeKind.U16:
                il.Emit(OpCodes.Ldelem_U2);
                return;
            case BloodTypeKind.I32:
            case BloodTypeKind.U32:
                il.Emit(OpCodes.Ldelem_I4);
                return;
            case BloodTypeKind.I64:
            case BloodTypeKind.U64:
                il.Emit(OpCodes.Ldelem_I8);
                return;
            case BloodTypeKind.ISize:
            case BloodTypeKind.USize:
                il.Emit(OpCodes.Ldelem_I);
                return;
            case BloodTypeKind.F32:
                il.Emit(OpCodes.Ldelem_R4);
                return;
            case BloodTypeKind.F64:
                il.Emit(OpCodes.Ldelem_R8);
                return;
        }

        if (IsValueType(elementType))
        {
            il.Emit(OpCodes.Ldelem_Any, TypeRef(elementType));
        }
        else
        {
            il.Emit(OpCodes.Ldelem_Ref);
        }
    }

    private VariableDefinition NewTemp(BloodType type, MethodContext context) =>
        NewVariable(type, context);

    private VariableDefinition NewVariable(BloodType type, MethodContext context)
    {
        var local = new VariableDefinition(TypeRef(type));
        context.Method.Body.Variables.Add(local);
        return local;
    }

    private void EmitGenericHelper(string methodName, IReadOnlyList<BloodType> typeArguments, ILProcessor il)
    {
        var open = typeof(Helpers).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == methodName && m.IsGenericMethodDefinition
                && m.GetGenericArguments().Length == typeArguments.Count);
        var imported = _module.ImportReference(open);
        var instance = new GenericInstanceMethod(imported);
        foreach (var arg in typeArguments)
        {
            instance.GenericArguments.Add(TypeSystem.GetTypeArgumentReference(_module, arg, _userTypeDefinitions));
        }

        il.Emit(OpCodes.Call, instance);
    }

    private MethodReference RuntimePropertyGetterRef(BloodType ownerType, string propertyName)
    {
        var openType = ownerType.Kind switch
        {
            BloodTypeKind.Option => typeof(Option<>),
            BloodTypeKind.Result => typeof(Result<,>),
            _ => throw new InvalidOperationException(
                $"`{propertyName}` is not a runtime property of {TypeSystem.Display(ownerType)}"),
        };
        var getter = openType.GetProperty(propertyName)?.GetMethod
            ?? throw new InvalidOperationException($"runtime type `{openType.Name}` has no property `{propertyName}`");
        return InstanceMemberRef(TypeRef(ownerType), getter);
    }

    private MethodReference DelegateCtorRef(BloodType type) =>
        InstanceMemberRef(TypeRef(type), type.ClrType!.GetConstructor([typeof(object), typeof(nint)])!);

    private MethodReference InstanceMemberRef(TypeReference owner, MethodBase member)
    {
        var imported = _module.ImportReference(member);
        var reference = new MethodReference(imported.Name, imported.ReturnType, owner)
        {
            HasThis = imported.HasThis,
            ExplicitThis = imported.ExplicitThis,
            CallingConvention = imported.CallingConvention,
        };
        foreach (var parameter in imported.Parameters)
        {
            reference.Parameters.Add(new ParameterDefinition(
                parameter.Name,
                parameter.Attributes,
                parameter.ParameterType));
        }

        return reference;
    }

    private MethodReference ListCtorRef(BloodType element)
    {
        var listType = TypeRef(BloodType.Vec(element));
        return new MethodReference(".ctor", _module.TypeSystem.Void, listType) { HasThis = true };
    }

    private MethodReference SetCtorRef(BloodType element)
    {
        var setType = TypeRef(MakeSetType(element));
        return new MethodReference(".ctor", _module.TypeSystem.Void, setType) { HasThis = true };
    }

    private MethodReference SetMethodRef(BloodType element, string name, BloodType returnType, params BloodType[] parameters)
    {
        var setType = TypeRef(MakeSetType(element));
        var openMethod = typeof(BloodSet<>).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .First(m => m.Name == name && !m.IsGenericMethodDefinition && m.GetParameters().Length == parameters.Length);
        return InstanceMemberRef(setType, openMethod);
    }

    private MethodReference ListMethodRef(BloodType element, string name, BloodType returnType, params BloodType[] parameters)
    {
        var listType = TypeRef(BloodType.Vec(element));
        var openMethod = typeof(List<>).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .First(m => m.Name == name && !m.IsGenericMethodDefinition && m.GetParameters().Length == parameters.Length);
        return InstanceMemberRef(listType, openMethod);
    }

    private static bool TryInferBuiltinConstant(string name, out BloodType type)
    {
        return TryGetBuiltinConstant(name, out _, out type)
            || TryGetFloatConstant(name, out _, out type);
    }

    private bool TryEmitBuiltinConstant(string name, ILProcessor il, out BloodType type)
    {
        if (TryGetBuiltinConstant(name, out var value, out type))
        {
            EmitIntegerConstant(value, type, il);
            return true;
        }

        if (TryGetFloatConstant(name, out var floating, out type))
        {
            EmitFloatConstant(floating, type, il);
            return true;
        }

        return false;
    }

    private static bool TryGetBuiltinConstant(string name, out ulong value, out BloodType type)
    {
        (value, type) = name switch
        {
            "std.hash.FNV_BASIS" => (14695981039346656037UL, BloodType.U64),
            "std.hash.FNV_PRIME" => (1099511628211UL, BloodType.U64),
            "std.hash.FNV32_BASIS" => (2166136261UL, BloodType.U32),
            "std.hash.FNV32_PRIME" => (16777619UL, BloodType.U32),
            "std.i8.MIN" => (unchecked((ulong)(long)sbyte.MinValue), BloodType.I8),
            "std.i8.MAX" => ((ulong)sbyte.MaxValue, BloodType.I8),
            "std.i16.MIN" => (unchecked((ulong)(long)short.MinValue), BloodType.I16),
            "std.i16.MAX" => ((ulong)short.MaxValue, BloodType.I16),
            "std.i32.MIN" => (unchecked((ulong)(long)int.MinValue), BloodType.I32),
            "std.i32.MAX" => ((ulong)int.MaxValue, BloodType.I32),
            "std.i64.MIN" => (unchecked((ulong)long.MinValue), BloodType.I64),
            "std.i64.MAX" => ((ulong)long.MaxValue, BloodType.I64),
            "std.u8.MIN" => (0UL, BloodType.U8),
            "std.u8.MAX" => (byte.MaxValue, BloodType.U8),
            "std.u16.MIN" => (0UL, BloodType.U16),
            "std.u16.MAX" => (ushort.MaxValue, BloodType.U16),
            "std.u32.MIN" => (0UL, BloodType.U32),
            "std.u32.MAX" => (uint.MaxValue, BloodType.U32),
            "std.u64.MIN" => (0UL, BloodType.U64),
            "std.u64.MAX" => (ulong.MaxValue, BloodType.U64),
            "std.isize.MIN" => (unchecked((ulong)(long)nint.MinValue), BloodType.ISize),
            "std.isize.MAX" => (unchecked((ulong)(long)nint.MaxValue), BloodType.ISize),
            "std.usize.MIN" => (0UL, BloodType.USize),
            "std.usize.MAX" => ((ulong)nuint.MaxValue, BloodType.USize),
            "std.f32.INF" => (0x7f80_0000UL, BloodType.U32),
            "std.f32.SIGN" => (0x8000_0000UL, BloodType.U32),
            "std.f32.MANTISSA" => (0x007f_ffffUL, BloodType.U32),
            "std.f64.INF" => (0x7ff0_0000_0000_0000UL, BloodType.U64),
            "std.f64.SIGN" => (0x8000_0000_0000_0000UL, BloodType.U64),
            "std.f64.MANTISSA" => (0x000f_ffff_ffff_ffffUL, BloodType.U64),
            _ => (0UL, BloodType.Unit),
        };
        return type.Kind != BloodTypeKind.Unit;
    }

    private static bool TryGetFloatConstant(string name, out double value, out BloodType type)
    {
        if (!name.StartsWith("std.f32.", StringComparison.Ordinal)
            && !name.StartsWith("std.f64.", StringComparison.Ordinal))
        {
            value = 0;
            type = BloodType.Unit;
            return false;
        }

        var isSingle = name.StartsWith("std.f32.", StringComparison.Ordinal);
        var suffix = name[8..];
        type = isSingle ? BloodType.F32 : BloodType.F64;
        value = suffix switch
        {
            "PI" => Math.PI,
            "TAU" => Math.Tau,
            "HALF_PI" => Math.PI / 2,
            "INV_PI" => 1 / Math.PI,
            "E" => Math.E,
            "NAN" => isSingle ? BitConverter.UInt32BitsToSingle(0x7fc0_0000) : double.NaN,
            "INFINITY" => double.PositiveInfinity,
            "NEG_INFINITY" => double.NegativeInfinity,
            "EPSILON" => isSingle ? Math.Pow(2, -23) : Math.Pow(2, -52),
            "MAX" => isSingle ? float.MaxValue : double.MaxValue,
            "MIN" => isSingle ? float.MinValue : double.MinValue,
            "MIN_POSITIVE" => isSingle ? 1.1754943508222875e-38 : 2.2250738585072014e-308,
            _ => double.NaN,
        };
        return suffix is "PI" or "TAU" or "HALF_PI" or "INV_PI" or "E" or "NAN"
            or "INFINITY" or "NEG_INFINITY" or "EPSILON" or "MAX" or "MIN" or "MIN_POSITIVE";
    }

    private bool TryResolveConst(string name, string ns, out ConstDecl constant)
    {
        if (_consts.TryGetValue(name, out constant!))
        {
            return true;
        }

        if (_consts.TryGetValue(ns + "." + name, out constant!))
        {
            return true;
        }

        var suffix = "." + name;
        var matches = _consts.Where(p => p.Key.EndsWith(suffix, StringComparison.Ordinal)).ToList();
        if (matches.Count == 1)
        {
            constant = matches[0].Value;
            return true;
        }

        constant = null!;
        return false;
    }

    private static Expr FindField(StructLiteralExpr literal, string name, int fallbackIndex)
    {
        foreach (var (fieldName, value) in literal.Fields)
        {
            if (fieldName == name)
            {
                return value;
            }
        }

        return literal.Fields.Count > fallbackIndex
            ? literal.Fields[fallbackIndex].Value
            : throw new InvalidOperationException($"missing field `{name}`");
    }

    private bool TryResolveStructOrEnum(string name, string currentNamespace, out BloodTypeInfo info)
    {
        if (TryResolveUserType(name, currentNamespace, out info))
        {
            return true;
        }

        var dot = name.LastIndexOf('.');
        if (dot > 0 && TryResolveUserType(name[..dot], currentNamespace, out info) && info.Enum is not null)
        {
            return true;
        }

        return false;
    }

    private bool TryResolveEnumVariantPath(string path, string currentNamespace, out BloodTypeInfo info, out VariantInfo variant)
    {
        if (TryResolveStructOrEnum(path, currentNamespace, out info) && info.Enum is not null)
        {
            var dot = path.LastIndexOf('.');
            var variantName = dot >= 0 ? path[(dot + 1)..] : path;
            if (info.Variants.TryGetValue(variantName, out variant!))
            {
                return true;
            }
        }

        var lastDot = path.LastIndexOf('.');
        if (lastDot > 0)
        {
            var typeName = path[..lastDot];
            var variantName = path[(lastDot + 1)..];
            if (TryResolveUserType(typeName, currentNamespace, out info) && info.Enum is not null
                && info.Variants.TryGetValue(variantName, out variant!))
            {
                return true;
            }
        }

        info = null!;
        variant = null!;
        return false;
    }

    private string ResolveUserTypeName(string pathWithVariant, string currentNamespace)
    {
        if (TryResolveEnumVariantPath(pathWithVariant, currentNamespace, out var info, out _))
        {
            return info.FullName;
        }

        throw new InvalidOperationException($"unknown enum variant `{pathWithVariant}`");
    }
}
