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
    private int _closureCounter;

    private BloodType InferClosure(ClosureExpr closure, MethodContext context, BloodType? expected)
    {
        if (expected is { Kind: BloodTypeKind.Function })
        {
            if (expected.Args.Count != closure.Parameters.Count + 1)
            {
                throw new InvalidOperationException(
                    $"closure has {closure.Parameters.Count} parameter(s), expected {expected.Args.Count - 1}");
            }

            return expected;
        }

        var parameterTypes = closure.Parameters
            .Select(p => p.Type is null
                ? BloodType.Any
                : ResolveType(p.Type, context.Namespace, context.Function.TypeBindings))
            .ToList();
        var scope = SnapshotScope(context);
        for (var i = 0; i < closure.Parameters.Count; i++)
        {
            context.Variables[closure.Parameters[i].Name] = parameterTypes[i];
        }

        BloodType returnType;
        try
        {
            if (closure.ReturnType is not null)
            {
                returnType = ResolveType(closure.ReturnType, context.Namespace, context.Function.TypeBindings);
            }
            else
            {
                returnType = closure.Body is BlockExpr block
                    ? InferBlock(block.Block, context, null)
                    : InferExpr(closure.Body, context);
            }
        }
        finally
        {
            RestoreScope(context, scope);
        }

        return MakeFunctionBloodType(parameterTypes, returnType);
    }

    private BloodType EmitClosure(ClosureExpr closure, BloodType? expected, MethodContext context)
    {
        var functionType = expected is { Kind: BloodTypeKind.Function }
            ? expected
            : InferClosure(closure, context, null);
        if (functionType.Kind != BloodTypeKind.Function || functionType.ClrType is null)
        {
            throw new InvalidOperationException("closure requires a function type");
        }

        if (functionType.Args.Count != closure.Parameters.Count + 1)
        {
            throw new InvalidOperationException(
                $"closure has {closure.Parameters.Count} parameter(s), expected {functionType.Args.Count - 1}");
        }

        var parameterTypes = functionType.Args.Take(functionType.Args.Count - 1).ToList();
        var returnType = functionType.Args[^1];
        var captures = CollectClosureCaptures(closure, context);
        var closureType = CreateClosureType(captures);
        var invoke = EmitClosureMethod(closure, closureType, captures, parameterTypes, returnType, context);
        var ctor = closureType.Methods.First(m => m.IsConstructor && !m.IsStatic);

        VariableDefinition? closureLocal = null;
        if (captures.Count > 0)
        {
            context.IL.Emit(OpCodes.Newobj, ctor);
            closureLocal = new VariableDefinition(closureType);
            context.Method.Body.Variables.Add(closureLocal);
            context.IL.Emit(OpCodes.Stloc, closureLocal);
            foreach (var capture in captures)
            {
                var cell = EnsureCaptureCell(capture.Name, context);
                context.IL.Emit(OpCodes.Ldloc, closureLocal);
                context.IL.Emit(OpCodes.Ldloc, cell.BoxLocal);
                context.IL.Emit(OpCodes.Stfld, capture.Field);
            }

            context.IL.Emit(OpCodes.Ldloc, closureLocal);
        }
        else
        {
            context.IL.Emit(OpCodes.Ldnull);
        }

        context.IL.Emit(OpCodes.Ldftn, invoke);
        context.IL.Emit(OpCodes.Newobj, DelegateCtorRef(functionType));
        return functionType;
    }

    private TypeDefinition CreateClosureType(List<ClosureCapture> captures)
    {
        var definition = new TypeDefinition(
            "Blood.Generated.Closures",
            "__Closure" + _closureCounter++,
            TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _module.TypeSystem.Object);
        _module.Types.Add(definition);
        AddDefaultConstructor(definition);
        foreach (var capture in captures)
        {
            var field = new FieldDefinition(
                capture.Name,
                FieldAttributes.Public,
                _module.ImportReference(typeof(CaptureCell)));
            definition.Fields.Add(field);
            capture.Field = field;
        }

        return definition;
    }

    private MethodDefinition EmitClosureMethod(
        ClosureExpr closure,
        TypeDefinition closureType,
        List<ClosureCapture> captures,
        List<BloodType> parameterTypes,
        BloodType returnType,
        MethodContext outer)
    {
        var attributes = MethodAttributes.Public | MethodAttributes.HideBySig
            | (captures.Count == 0 ? MethodAttributes.Static : 0);
        var invoke = new MethodDefinition("Invoke", attributes, TypeRef(returnType));
        for (var i = 0; i < closure.Parameters.Count; i++)
        {
            invoke.Parameters.Add(new ParameterDefinition(
                closure.Parameters[i].Name,
                ParameterAttributes.None,
                TypeRef(parameterTypes[i])));
        }

        closureType.Methods.Add(invoke);
        var body = new MethodBody(invoke) { InitLocals = true };
        invoke.Body = body;
        var parameterNodes = closure.Parameters
            .Select((p, i) => new ParameterNode(
                p.Name,
                p.Type ?? CanonicalTypeNode(parameterTypes[i], outer.Namespace)))
            .ToList();
        var decl = new FunctionDecl(
            outer.Namespace,
            invoke.Name,
            false,
            [],
            [],
            parameterNodes,
            closure.ReturnType ?? CanonicalTypeNode(returnType, outer.Namespace),
            [],
            null,
            false,
            null);
        var function = new FunctionInfo
        {
            Decl = decl,
            ReturnType = returnType,
            ParameterTypes = parameterTypes,
            Method = invoke,
            HostType = closureType,
            TypeBindings = outer.Function.TypeBindings,
        };
        var context = new MethodContext
        {
            Function = function,
            Method = invoke,
            IL = body.GetILProcessor(),
        };

        foreach (var capture in captures)
        {
            var cellLocal = new VariableDefinition(_module.ImportReference(typeof(CaptureCell)));
            body.Variables.Add(cellLocal);
            context.IL.Emit(OpCodes.Ldarg_0);
            context.IL.Emit(OpCodes.Ldfld, capture.Field);
            context.IL.Emit(OpCodes.Stloc, cellLocal);
            var valueField = _module.ImportReference(typeof(CaptureCell).GetField(nameof(CaptureCell.Value))!);
            context.CaptureCells[capture.Name] = new CaptureCellInfo(cellLocal, capture.Type, valueField);
            context.Variables[capture.Name] = capture.Type;
        }

        for (var i = 0; i < closure.Parameters.Count; i++)
        {
            context.Parameters[closure.Parameters[i].Name] = i;
            context.Variables[closure.Parameters[i].Name] = parameterTypes[i];
        }

        var returnsValue = returnType.Kind != BloodTypeKind.Unit;
        BloodType? emitted;
        if (closure.Body is BlockExpr block)
        {
            emitted = EmitBlockStatements(
                block.Block,
                context,
                expected: returnsValue ? returnType : null,
                keepValue: returnsValue);
        }
        else
        {
            emitted = EmitExpr(closure.Body, returnsValue ? returnType : null, context);
        }

        if (!returnsValue)
        {
            if (emitted is not null && emitted.Kind != BloodTypeKind.Unit)
            {
                context.IL.Emit(OpCodes.Pop);
            }

            context.IL.Emit(OpCodes.Ret);
        }
        else
        {
            if (emitted is null)
            {
                EmitDefault(returnType, context.IL);
            }
            else
            {
                EmitConvert(emitted, returnType, context.IL);
            }

            context.IL.Emit(OpCodes.Ret);
        }

        if (context.ReturnEpilogue is not null)
        {
            context.IL.Append(context.ReturnEpilogue);
            if (context.ReturnLocal is not null)
            {
                context.IL.Emit(OpCodes.Ldloc, context.ReturnLocal);
            }

            context.IL.Emit(OpCodes.Ret);
        }

        return invoke;
    }

    private void EmitCapturedValue(string name, MethodContext context)
    {
        if (context.Locals.TryGetValue(name, out var local))
        {
            context.IL.Emit(OpCodes.Ldloc, local);
            return;
        }

        if (context.Parameters.TryGetValue(name, out var index))
        {
            context.IL.Emit(OpCodes.Ldarg, context.Method.Parameters[index]);
            return;
        }

        throw new InvalidOperationException($"closure capture `{name}` has no storage");
    }

    private CaptureCellInfo EnsureCaptureCell(string name, MethodContext context)
    {
        if (context.CaptureCells.TryGetValue(name, out var existing))
        {
            return existing;
        }

        if (!context.Variables.TryGetValue(name, out var type))
        {
            throw new InvalidOperationException($"closure capture `{name}` has no type");
        }

        var cellLocal = new VariableDefinition(_module.ImportReference(typeof(CaptureCell)));
        context.Method.Body.Variables.Add(cellLocal);
        var initialized = Instruction.Create(OpCodes.Nop);
        context.IL.Emit(OpCodes.Ldloc, cellLocal);
        context.IL.Emit(OpCodes.Brtrue, initialized);
        EmitCapturedValue(name, context);
        EmitConvert(type, BloodType.Any, context.IL);
        var ctor = _module.ImportReference(typeof(CaptureCell).GetConstructor([typeof(object)])!);
        context.IL.Emit(OpCodes.Newobj, ctor);
        context.IL.Emit(OpCodes.Stloc, cellLocal);
        context.IL.Append(initialized);
        var valueField = _module.ImportReference(typeof(CaptureCell).GetField(nameof(CaptureCell.Value))!);
        var cell = new CaptureCellInfo(cellLocal, type, valueField);
        context.CaptureCells[name] = cell;
        return cell;
    }

    private List<ClosureCapture> CollectClosureCaptures(ClosureExpr closure, MethodContext context)
    {
        var locals = new HashSet<string>(closure.Parameters.Select(p => p.Name), StringComparer.Ordinal);
        CollectDeclaredNames(closure.Body, locals);
        var free = new List<string>();
        CollectFreeNames(closure.Body, locals, free);
        var captures = new List<ClosureCapture>();
        foreach (var name in free)
        {
            if (!context.Variables.TryGetValue(name, out var type))
            {
                continue;
            }

            if (captures.Any(c => c.Name == name))
            {
                continue;
            }

            captures.Add(new ClosureCapture(name, type, null!));
        }

        return captures;
    }

    private static void CollectDeclaredNames(Expr expr, HashSet<string> names)
    {
        switch (expr)
        {
            case ClosureExpr nested:
                foreach (var parameter in nested.Parameters)
                {
                    names.Add(parameter.Name);
                }

                CollectDeclaredNames(nested.Body, names);
                break;
            case BlockExpr block:
                CollectDeclaredNames(block.Block, names);
                break;
            case IfExpr ifExpr:
                CollectDeclaredNames(ifExpr.Then, names);
                if (ifExpr.ElseBlock is not null) CollectDeclaredNames(ifExpr.ElseBlock, names);
                if (ifExpr.ElseIf is not null) CollectDeclaredNames(ifExpr.ElseIf, names);
                break;
            case MatchExpr match:
                foreach (var arm in match.Arms)
                {
                    CollectPatternNames(arm.Pattern, names);
                    CollectDeclaredNames(arm.Body, names);
                }

                break;
            case TryExpr tryExpr:
                CollectDeclaredNames(tryExpr.Body, names);
                if (tryExpr.CatchBlock is not null) CollectDeclaredNames(tryExpr.CatchBlock, names);
                if (tryExpr.CatchArms is not null)
                {
                    foreach (var arm in tryExpr.CatchArms)
                    {
                        CollectPatternNames(arm.Pattern, names);
                        CollectDeclaredNames(arm.Body, names);
                    }
                }
                if (tryExpr.FinallyBlock is not null) CollectDeclaredNames(tryExpr.FinallyBlock, names);
                break;
            case TryValueExpr tryValue:
                CollectDeclaredNames(tryValue.Value, names);
                break;
            case CatchExpr catchExpr:
                CollectDeclaredNames(catchExpr.Value, names);
                foreach (var arm in catchExpr.Arms)
                {
                    CollectPatternNames(arm.Pattern, names);
                    CollectDeclaredNames(arm.Body, names);
                }

                break;
            case ComprehensionExpr comprehension:
                CollectDeclaredNames(comprehension.Iterable, names);
                CollectDeclaredNames(comprehension.Element, names);
                if (comprehension.Filter is not null) CollectDeclaredNames(comprehension.Filter, names);
                names.Add(comprehension.Binding);
                break;
            case ProvideExpr provide:
                CollectDeclaredNames(provide.Body, names);
                break;
            case LoopExpr loop:
                if (loop.Bindings is not null)
                {
                    foreach (var binding in loop.Bindings) names.Add(binding.Name);
                }

                CollectDeclaredNames(loop.Body, names);
                break;
            case BinaryExpr binary:
                CollectDeclaredNames(binary.Left, names);
                CollectDeclaredNames(binary.Right, names);
                break;
            case UnaryExpr unary:
                CollectDeclaredNames(unary.Operand, names);
                break;
            case AssignExpr assign:
                CollectDeclaredNames(assign.Target, names);
                CollectDeclaredNames(assign.Value, names);
                break;
            case AssertExpr assert:
                CollectDeclaredNames(assert.Condition, names);
                break;
            case CallExpr call:
                CollectDeclaredNames(call.Target, names);
                foreach (var arg in call.Arguments) CollectDeclaredNames(arg, names);
                break;
            case MemberExpr member:
                CollectDeclaredNames(member.Target, names);
                break;
            case IndexExpr index:
                CollectDeclaredNames(index.Target, names);
                CollectDeclaredNames(index.Index, names);
                break;
            case ArrayExpr array:
                foreach (var item in array.Elements) CollectDeclaredNames(item, names);
                break;
            case TupleExpr tuple:
                foreach (var item in tuple.Elements) CollectDeclaredNames(item, names);
                break;
            case StructLiteralExpr literal:
                foreach (var field in literal.Fields) CollectDeclaredNames(field.Value, names);
                break;
            case PostfixExpr postfix:
                CollectDeclaredNames(postfix.Operand, names);
                break;
        }
    }

    private static void CollectDeclaredNames(BlockStmt block, HashSet<string> names)
    {
        foreach (var statement in block.Statements)
        {
            switch (statement)
            {
                case LetStmt let:
                    names.Add(let.Name);
                    CollectDeclaredNames(let.Value, names);
                    break;
                case LetPatternStmt pattern:
                    CollectPatternNames(pattern.Pattern, names);
                    CollectDeclaredNames(pattern.Value, names);
                    CollectDeclaredNames(pattern.ElseBlock, names);
                    break;
                case ForStmt loop:
                    names.Add(loop.Binding);
                    CollectDeclaredNames(loop.Body, names);
                    break;
                case BlockStmt nested:
                    CollectDeclaredNames(nested, names);
                    break;
                case ExprStmt expr:
                    CollectDeclaredNames(expr.Expression, names);
                    break;
                case ReturnStmt { Value: not null } ret:
                    CollectDeclaredNames(ret.Value, names);
                    break;
                case WhileStmt loop:
                    CollectDeclaredNames(loop.Condition, names);
                    CollectDeclaredNames(loop.Body, names);
                    break;
                case LoopStmt loop:
                    CollectDeclaredNames(loop.Body, names);
                    break;
                case WhilePatternStmt loop:
                    CollectPatternNames(loop.Pattern, names);
                    CollectDeclaredNames(loop.Body, names);
                    break;
                case TryStmt tryStmt:
                    CollectDeclaredNames(tryStmt.Body, names);
                    if (tryStmt.CatchName is not null) names.Add(tryStmt.CatchName);
                    if (tryStmt.CatchBlock is not null) CollectDeclaredNames(tryStmt.CatchBlock, names);
                    if (tryStmt.FinallyBlock is not null) CollectDeclaredNames(tryStmt.FinallyBlock, names);
                    break;
                case ProvideStmt provide:
                    CollectDeclaredNames(provide.Body, names);
                    break;
            }
        }
    }

    private static void CollectPatternNames(PatternNode pattern, HashSet<string> names)
    {
        switch (pattern)
        {
            case IdentifierPattern id:
                names.Add(id.Name);
                break;
            case VariantPattern variant:
                foreach (var (_, child) in variant.Fields) CollectPatternNames(child, names);
                break;
            case OrPattern orPattern:
                foreach (var alternative in orPattern.Alternatives) CollectPatternNames(alternative, names);
                break;
        }
    }

    private static void CollectFreeNames(Expr expr, HashSet<string> bound, List<string> free)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                AddRootName(id.Name, bound, free);
                break;
            case ClosureExpr nested:
                var nestedBound = new HashSet<string>(bound, StringComparer.Ordinal);
                foreach (var parameter in nested.Parameters) nestedBound.Add(parameter.Name);
                CollectDeclaredNames(nested.Body, nestedBound);
                CollectFreeNames(nested.Body, nestedBound, free);
                break;
            case BlockExpr block:
                CollectFreeNames(block.Block, bound, free);
                break;
            case BinaryExpr binary:
                CollectFreeNames(binary.Left, bound, free);
                CollectFreeNames(binary.Right, bound, free);
                break;
            case IsPatternExpr isPattern:
                CollectFreeNames(isPattern.Value, bound, free);
                break;
            case UnaryExpr unary:
                CollectFreeNames(unary.Operand, bound, free);
                break;
            case AssignExpr assign:
                CollectFreeNames(assign.Target, bound, free);
                CollectFreeNames(assign.Value, bound, free);
                break;
            case AssertExpr assert:
                CollectFreeNames(assert.Condition, bound, free);
                break;
            case CastExpr cast:
                CollectFreeNames(cast.Value, bound, free);
                break;
            case CallExpr call:
                CollectFreeNames(call.Target, bound, free);
                foreach (var arg in call.Arguments) CollectFreeNames(arg, bound, free);
                break;
            case MemberExpr member:
                CollectFreeNames(member.Target, bound, free);
                break;
            case IndexExpr index:
                CollectFreeNames(index.Target, bound, free);
                CollectFreeNames(index.Index, bound, free);
                break;
            case ArrayExpr array:
                foreach (var item in array.Elements) CollectFreeNames(item, bound, free);
                if (array.RepeatCount is not null) CollectFreeNames(array.RepeatCount, bound, free);
                break;
            case TupleExpr tuple:
                foreach (var item in tuple.Elements) CollectFreeNames(item, bound, free);
                break;
            case StructLiteralExpr literal:
                foreach (var field in literal.Fields) CollectFreeNames(field.Value, bound, free);
                break;
            case IfExpr ifExpr:
                CollectFreeNames(ifExpr.Condition, bound, free);
                CollectFreeNames(new BlockExpr(ifExpr.Then), bound, free);
                if (ifExpr.ElseBlock is not null) CollectFreeNames(new BlockExpr(ifExpr.ElseBlock), bound, free);
                if (ifExpr.ElseIf is not null) CollectFreeNames(ifExpr.ElseIf, bound, free);
                break;
            case MatchExpr match:
                CollectFreeNames(match.Value, bound, free);
                foreach (var arm in match.Arms)
                {
                    var armBound = new HashSet<string>(bound, StringComparer.Ordinal);
                    CollectPatternNames(arm.Pattern, armBound);
                    if (arm.Guard is not null) CollectFreeNames(arm.Guard, armBound, free);
                    CollectFreeNames(arm.Body, armBound, free);
                }

                break;
            case TryExpr tryExpr:
                CollectFreeNames(new BlockExpr(tryExpr.Body), bound, free);
                if (tryExpr.CatchBlock is not null) CollectFreeNames(new BlockExpr(tryExpr.CatchBlock), bound, free);
                if (tryExpr.CatchArms is not null)
                {
                    foreach (var arm in tryExpr.CatchArms)
                    {
                        var armBound = new HashSet<string>(bound, StringComparer.Ordinal);
                        CollectPatternNames(arm.Pattern, armBound);
                        CollectFreeNames(arm.Body, armBound, free);
                    }
                }
                if (tryExpr.FinallyBlock is not null) CollectFreeNames(new BlockExpr(tryExpr.FinallyBlock), bound, free);
                break;
            case TryValueExpr tryValue:
                CollectFreeNames(tryValue.Value, bound, free);
                break;
            case CatchExpr catchExpr:
                CollectFreeNames(catchExpr.Value, bound, free);
                foreach (var arm in catchExpr.Arms)
                {
                    var armBound = new HashSet<string>(bound, StringComparer.Ordinal);
                    CollectPatternNames(arm.Pattern, armBound);
                    CollectFreeNames(arm.Body, armBound, free);
                }

                break;
            case ComprehensionExpr comprehension:
                CollectFreeNames(comprehension.Iterable, bound, free);
                var comprehensionBound = new HashSet<string>(bound, StringComparer.Ordinal)
                {
                    comprehension.Binding,
                };
                CollectFreeNames(comprehension.Element, comprehensionBound, free);
                if (comprehension.Filter is not null) CollectFreeNames(comprehension.Filter, comprehensionBound, free);
                break;
            case ProvideExpr provide:
                CollectFreeNames(new BlockExpr(provide.Body), bound, free);
                break;
            case LoopExpr loop:
                if (loop.Bindings is not null)
                {
                    foreach (var binding in loop.Bindings) CollectFreeNames(binding.Init, bound, free);
                }

                CollectFreeNames(new BlockExpr(loop.Body), bound, free);
                break;
            case PostfixExpr postfix:
                CollectFreeNames(postfix.Operand, bound, free);
                break;
            case RangeExpr range:
                if (range.Start is not null) CollectFreeNames(range.Start, bound, free);
                if (range.End is not null) CollectFreeNames(range.End, bound, free);
                break;
        }
    }

    private static void CollectFreeNames(BlockStmt block, HashSet<string> bound, List<string> free)
    {
        foreach (var statement in block.Statements)
        {
            switch (statement)
            {
                case LetStmt let:
                    CollectFreeNames(let.Value, bound, free);
                    break;
                case LetPatternStmt pattern:
                    CollectFreeNames(pattern.Value, bound, free);
                    CollectFreeNames(pattern.ElseBlock, bound, free);
                    break;
                case ForStmt loop:
                    CollectFreeNames(loop.Iterable, bound, free);
                    CollectFreeNames(loop.Body, bound, free);
                    break;
                case BlockStmt nested:
                    CollectFreeNames(nested, bound, free);
                    break;
                case ExprStmt expr:
                    CollectFreeNames(expr.Expression, bound, free);
                    break;
                case ReturnStmt { Value: not null } ret:
                    CollectFreeNames(ret.Value, bound, free);
                    break;
                case BreakStmt { Value: not null } brk:
                    CollectFreeNames(brk.Value, bound, free);
                    break;
                case ContinueStmt { Values: not null } cont:
                    foreach (var value in cont.Values) CollectFreeNames(value, bound, free);
                    break;
                case AssertStmt assert:
                    CollectFreeNames(assert.Condition, bound, free);
                    break;
                case FailStmt fail:
                    CollectFreeNames(fail.Value, bound, free);
                    break;
                case WhileStmt loop:
                    CollectFreeNames(loop.Condition, bound, free);
                    CollectFreeNames(loop.Body, bound, free);
                    break;
                case LoopStmt loop:
                    if (loop.Bindings is not null)
                    {
                        foreach (var binding in loop.Bindings) CollectFreeNames(binding.Init, bound, free);
                    }

                    CollectFreeNames(loop.Body, bound, free);
                    break;
                case WhilePatternStmt loop:
                    CollectFreeNames(loop.Value, bound, free);
                    CollectFreeNames(loop.Body, bound, free);
                    break;
                case TryStmt tryStmt:
                    CollectFreeNames(tryStmt.Body, bound, free);
                    if (tryStmt.CatchBlock is not null) CollectFreeNames(tryStmt.CatchBlock, bound, free);
                    if (tryStmt.FinallyBlock is not null) CollectFreeNames(tryStmt.FinallyBlock, bound, free);
                    break;
                case ProvideStmt provide:
                    CollectFreeNames(provide.Body, bound, free);
                    break;
            }
        }
    }

    private static void AddRootName(string name, HashSet<string> bound, List<string> free)
    {
        if (name.StartsWith(".", StringComparison.Ordinal))
        {
            return;
        }

        var dot = name.IndexOf('.');
        var root = dot > 0 ? name[..dot] : name;
        if (!bound.Contains(root))
        {
            free.Add(root);
        }
    }

    private sealed class ClosureCapture
    {
        public ClosureCapture(string name, BloodType type, FieldDefinition field)
        {
            Name = name;
            Type = type;
            Field = field;
        }

        public string Name { get; }
        public BloodType Type { get; }
        public FieldDefinition Field { get; set; }
    }
}
