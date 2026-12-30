using Blood.Runtime;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Blood.Dotnet;

internal sealed partial class ManagedCompiler
{
    private sealed record DeferActivationStmt(VariableDefinition Flag) : Stmt;

    private BloodType? EmitBlockStatements(
        BlockStmt block,
        MethodContext context,
        BloodType? expected,
        bool keepValue)
    {
        var scope = SnapshotScope(context);
        try
        {
            return EmitBlockStatementsCore(block, context, expected, keepValue);
        }
        finally
        {
            RestoreScope(context, scope);
        }
    }

    private BloodType? EmitBlockStatementsCore(
        BlockStmt block,
        MethodContext context,
        BloodType? expected,
        bool keepValue)
    {
        if (block.Statements.Count == 0)
        {
            if (keepValue)
            {
                EmitDefault(expected ?? BloodType.Unit, context.IL);
                return expected ?? BloodType.Unit;
            }

            return null;
        }

        var deferred = new List<DeferStmt>();
        var executable = new List<Stmt>();
        var deferFlags = new List<VariableDefinition>();
        var hasErrDeferred = block.Statements.Any(s => s is DeferStmt { ErrorOnly: true });
        for (var i = 0; i < block.Statements.Count; i++)
        {
            var statement = block.Statements[i];
            if (statement is DeferStmt defer)
            {
                deferred.Add(defer);
                if (hasErrDeferred)
                {
                    var flag = new VariableDefinition(_module.TypeSystem.Boolean);
                    context.Method.Body.Variables.Add(flag);
                    deferFlags.Add(flag);
                    executable.Add(new DeferActivationStmt(flag));
                }

                continue;
            }

            executable.Add(statement);
        }

        if (hasErrDeferred)
        {
            return EmitBlockWithErrDeferred(executable, deferred, deferFlags, context, expected, keepValue);
        }

        return EmitExecutableStatements(executable, deferred, null, context, expected, keepValue);
    }

    private BloodType? EmitExecutableStatements(
        IReadOnlyList<Stmt> statements,
        IReadOnlyList<DeferStmt> deferred,
        IReadOnlyList<VariableDefinition>? deferFlags,
        MethodContext context,
        BloodType? expected,
        bool keepValue)
    {
        if (statements.Count == 0)
        {
            EmitDeferred(deferred, context, runOnFailure: false, deferFlags);
            if (keepValue)
            {
                EmitDefault(expected ?? BloodType.Unit, context.IL);
                return expected ?? BloodType.Unit;
            }

            return null;
        }

        for (var i = 0; i < statements.Count; i++)
        {
            var statement = statements[i];
            var isLast = i == statements.Count - 1;
            if (isLast && keepValue)
            {
                var type = EmitStmt(statement, context, expected, keepValue: true);
                EmitDeferred(deferred, context, runOnFailure: false, deferFlags);
                return type;
            }

            EmitStmt(statement, context, expected: null, keepValue: false);
        }

        EmitDeferred(deferred, context, runOnFailure: false, deferFlags);
        if (keepValue)
        {
            EmitDefault(expected ?? BloodType.Unit, context.IL);
            return expected ?? BloodType.Unit;
        }

        return null;
    }

    private BloodType? EmitBlockWithErrDeferred(
        IReadOnlyList<Stmt> statements,
        IReadOnlyList<DeferStmt> deferred,
        IReadOnlyList<VariableDefinition> deferFlags,
        MethodContext context,
        BloodType? expected,
        bool keepValue)
    {
        var targetType = keepValue
            ? expected ?? InferBlock(new BlockStmt(statements.ToList()), context, null)
            : BloodType.Unit;
        var hasValue = keepValue && targetType.Kind != BloodTypeKind.Unit;
        var result = hasValue ? NewTemp(targetType, context) : null;
        var after = Instruction.Create(OpCodes.Nop);
        foreach (var flag in deferFlags)
        {
            context.IL.Emit(OpCodes.Ldc_I4_0);
            context.IL.Emit(OpCodes.Stloc, flag);
        }

        context.IL.BeginExceptionBlock();
        context.ExceptionDepth++;
        if (statements.Count == 0)
        {
            context.IL.Emit(OpCodes.Nop);
        }
        else
        {
            var emitted = EmitExecutableStatements(
                statements,
                deferred,
                deferFlags,
                context,
                hasValue ? targetType : null,
                keepValue: hasValue);
            if (hasValue)
            {
                if (emitted is not null && !SameType(emitted, targetType))
                {
                    EmitConvert(emitted, targetType, context.IL);
                }

                context.IL.Emit(OpCodes.Stloc, result!);
            }
        }

        context.IL.Emit(OpCodes.Leave, after);
        context.IL.BeginCatchBlock(_module.ImportReference(typeof(BloodException)));
        var exceptionLocal = new VariableDefinition(_module.ImportReference(typeof(BloodException)));
        context.Method.Body.Variables.Add(exceptionLocal);
        context.IL.Emit(OpCodes.Stloc, exceptionLocal);
        EmitDeferred(deferred, context, runOnFailure: true, deferFlags);
        context.IL.Emit(OpCodes.Ldloc, exceptionLocal);
        context.IL.Emit(OpCodes.Throw);
        context.ExceptionDepth--;
        context.IL.EndExceptionBlock();
        context.IL.Append(after);
        if (hasValue)
        {
            context.IL.Emit(OpCodes.Ldloc, result!);
            return targetType;
        }

        return keepValue ? BloodType.Unit : null;
    }

    private void EmitDeferred(
        IReadOnlyList<DeferStmt> deferred,
        MethodContext context,
        bool runOnFailure,
        IReadOnlyList<VariableDefinition>? deferFlags = null)
    {
        for (var i = deferred.Count - 1; i >= 0; i--)
        {
            if (!runOnFailure && deferred[i].ErrorOnly)
            {
                continue;
            }

            if (deferFlags is not null)
            {
                var skip = Instruction.Create(OpCodes.Nop);
                context.IL.Emit(OpCodes.Ldloc, deferFlags[i]);
                context.IL.Emit(OpCodes.Brfalse, skip);
                EmitStmt(deferred[i].Statement, context, expected: null, keepValue: false);
                context.IL.Append(skip);
                continue;
            }

            EmitStmt(deferred[i].Statement, context, expected: null, keepValue: false);
        }
    }

    private BloodType? EmitStmt(Stmt stmt, MethodContext context, BloodType? expected, bool keepValue)
    {
        switch (stmt)
        {
            case BlockStmt block:
                return EmitBlockStatements(block, context, expected, keepValue);

            case LetStmt let:
            {
                var declared = let.Type is null
                    ? null
                    : ResolveType(let.Type, context.Namespace, context.Function.TypeBindings);
                var valueType = EmitExpr(let.Value, declared, context);
                var localType = declared ?? valueType;
                if (localType.Kind == BloodTypeKind.Unit)
                {
                    localType = BloodType.Any;
                }

                if (localType.Kind != valueType.Kind || localType.Name != valueType.Name)
                {
                    EmitConvert(valueType, localType, context.IL);
                }

                EmitCopyValue(localType, context.IL);
                var variable = new VariableDefinition(
                    localType.Kind == BloodTypeKind.Str
                        ? _module.ImportReference(typeof(StringBuilder))
                        : TypeRef(localType));
                context.Method.Body.Variables.Add(variable);
                if (localType.Kind == BloodTypeKind.Str)
                {
                    context.IL.Emit(OpCodes.Newobj, _module.ImportReference(
                        typeof(StringBuilder).GetConstructor([typeof(string)])!));
                    context.MutableStringLocals.Add(let.Name);
                }

                context.IL.Emit(OpCodes.Stloc, variable);
                context.Locals[let.Name] = variable;
                context.Variables[let.Name] = localType;
                if (keepValue)
                {
                    context.IL.Emit(OpCodes.Ldloc, variable);
                    return localType;
                }

                return null;
            }

            case ExprStmt exprStmt:
            {
                if (!keepValue && exprStmt.Expression is IfExpr ifExpr)
                {
                    EmitIf(ifExpr, null, context, statementMode: true);
                    return null;
                }

                BloodType type;
                try
                {
                    type = EmitExpr(exprStmt.Expression, keepValue ? expected : null, context);
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException(
                        $"in `{context.Function.Key}` emitting `{exprStmt.Expression}`: {ex.Message}",
                        ex);
                }

                if (keepValue)
                {
                    if (type.Kind == BloodTypeKind.Unit)
                    {
                        EmitDefault(expected ?? BloodType.Unit, context.IL);
                        return expected ?? BloodType.Unit;
                    }

                    if (expected is not null && (expected.Kind != type.Kind || expected.Name != type.Name))
                    {
                        EmitConvert(type, expected, context.IL);
                        return expected;
                    }

                    return type;
                }

                if (type.Kind != BloodTypeKind.Unit)
                {
                    context.IL.Emit(OpCodes.Pop);
                }

                return null;
            }

            case ReturnStmt ret:
                EmitReturn(ret, context);
                if (keepValue)
                {
                    EmitDefault(expected ?? BloodType.Unit, context.IL);
                }

                return keepValue ? expected ?? BloodType.Unit : null;

            case BreakStmt brk:
                if (context.Loops.Count == 0)
                {
                    throw new InvalidOperationException("`break` outside a loop");
                }

                var breakLoop = context.Loops.Peek();
                if (brk.Value is not null)
                {
                    if (breakLoop.ResultLocal is not null)
                    {
                        var valueType = EmitExpr(brk.Value, breakLoop.ResultType, context);
                        EmitConvert(valueType, breakLoop.ResultType!, context.IL);
                        context.IL.Emit(OpCodes.Stloc, breakLoop.ResultLocal);
                    }
                    else
                    {
                        var valueType = EmitExpr(brk.Value, null, context);
                        if (valueType.Kind != BloodTypeKind.Unit)
                        {
                            context.IL.Emit(OpCodes.Pop);
                        }
                    }
                }

                context.IL.Emit(
                    breakLoop.ExceptionDepth < context.ExceptionDepth ? OpCodes.Leave : OpCodes.Br,
                    breakLoop.BreakTarget);
                return null;

            case ContinueStmt cont:
                if (context.Loops.Count == 0)
                {
                    throw new InvalidOperationException("`continue` outside a loop");
                }

                var continueLoop = context.Loops.Peek();
                if (cont.Values is { Count: > 0 } values)
                {
                    if (continueLoop.Bindings is null || continueLoop.Bindings.Count != values.Count)
                    {
                        throw new InvalidOperationException(
                            "`continue(...)` requires a stateful `loop` with the same number of bindings");
                    }

                    var temps = new List<VariableDefinition>(values.Count);
                    for (var i = 0; i < values.Count; i++)
                    {
                        var bindingType = continueLoop.Bindings[i].Type;
                        var actual = EmitExpr(values[i], bindingType, context);
                        EmitConvert(actual, bindingType, context.IL);
                        var temp = NewTemp(bindingType, context);
                        context.IL.Emit(OpCodes.Stloc, temp);
                        temps.Add(temp);
                    }

                    for (var i = 0; i < temps.Count; i++)
                    {
                        context.IL.Emit(OpCodes.Ldloc, temps[i]);
                        context.IL.Emit(OpCodes.Stloc, continueLoop.Bindings[i].Local);
                    }
                }

                context.IL.Emit(
                    continueLoop.ExceptionDepth < context.ExceptionDepth ? OpCodes.Leave : OpCodes.Br,
                    continueLoop.ContinueTarget);
                return null;

            case WhileStmt loop:
                EmitWhile(loop, context);
                return null;

            case LoopStmt loop:
                EmitLoop(loop, context);
                return null;

            case WhilePatternStmt loop:
                EmitWhilePattern(loop, context);
                return null;

            case LetPatternStmt letPattern:
                EmitLetPattern(letPattern, context);
                return null;

            case ForStmt loop:
                EmitFor(loop, context);
                return null;

            case AssertStmt assert:
            {
                var type = EmitExpr(assert.Condition, BloodType.Bool, context);
                EmitConvert(type, BloodType.Bool, context.IL);
                context.IL.Emit(OpCodes.Ldstr, $"assertion failed in `{context.Function.Key}`: {assert.Condition}");
                context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.Assert))!));
                return null;
            }

            case FailStmt fail:
            {
                var valueType = EmitExpr(fail.Value, null, context);
                EmitConvert(valueType, BloodType.Any, context.IL);
                context.IL.Emit(OpCodes.Newobj, _module.ImportReference(
                    typeof(BloodException).GetConstructor([typeof(object)])!));
                context.IL.Emit(OpCodes.Throw);
                return null;
            }

            case ProvideStmt provide:
                return EmitBlockStatements(provide.Body, context, expected, keepValue);

            case TryStmt tryStmt:
                EmitTryStmt(tryStmt, context);
                return null;

            case IgnoreStmt:
            case DeferStmt:
                return null;

            case DeferActivationStmt activation:
                context.IL.Emit(OpCodes.Ldc_I4_1);
                context.IL.Emit(OpCodes.Stloc, activation.Flag);
                return null;

            default:
                throw new InvalidOperationException($"unsupported statement `{stmt.GetType().Name}`");
        }
    }

    private void EmitReturn(ReturnStmt ret, MethodContext context)
    {
        if (context.FinallyDepth > 0)
        {
            throw new InvalidOperationException("`return` inside a finally block is not supported");
        }

        var declared = context.Function.ReturnType;
        var callType = context.Function.IsMain ? BloodType.I32 : declared;
        if (context.ExceptionDepth > 0)
        {
            if (callType.Kind != BloodTypeKind.Unit)
            {
                context.ReturnLocal ??= NewVariable(callType, context);
                EmitReturnValue(ret, declared, callType, context);
                context.IL.Emit(OpCodes.Stloc, context.ReturnLocal);
            }
            else if (ret.Value is not null)
            {
                var type = EmitExpr(ret.Value, null, context);
                if (type.Kind != BloodTypeKind.Unit)
                {
                    context.IL.Emit(OpCodes.Pop);
                }
            }

            context.ReturnEpilogue ??= Instruction.Create(OpCodes.Nop);
            context.IL.Emit(OpCodes.Leave, context.ReturnEpilogue);
            return;
        }

        EmitReturnValue(ret, declared, callType, context);
        context.IL.Emit(OpCodes.Ret);
    }

    private void EmitReturnValue(ReturnStmt ret, BloodType declared, BloodType callType, MethodContext context)
    {
        if (ret.Value is null)
        {
            if (declared.Kind != BloodTypeKind.Unit)
            {
                EmitDefault(declared, context.IL);
            }
        }
        else
        {
            var valueType = EmitExpr(ret.Value, declared.Kind == BloodTypeKind.Unit ? null : declared, context);
            if (declared.Kind == BloodTypeKind.Unit)
            {
                if (valueType.Kind != BloodTypeKind.Unit)
                {
                    context.IL.Emit(OpCodes.Pop);
                }
            }
            else
            {
                EmitConvert(valueType, declared, context.IL);
            }
        }

        if (declared.Kind != BloodTypeKind.Unit && !SameType(declared, callType))
        {
            EmitConvert(declared, callType, context.IL);
        }
        else if (declared.Kind == BloodTypeKind.Unit && callType.Kind != BloodTypeKind.Unit)
        {
            context.IL.Emit(OpCodes.Ldc_I4_0);
        }
    }

    private void EmitWhile(WhileStmt loop, MethodContext context)
    {
        var scope = SnapshotScope(context);
        var conditionStart = Instruction.Create(OpCodes.Nop);
        var after = Instruction.Create(OpCodes.Nop);
        context.Loops.Push(new LoopContext { BreakTarget = after, ContinueTarget = conditionStart, ExceptionDepth = context.ExceptionDepth });
        context.IL.Append(conditionStart);
        var conditionType = EmitExpr(loop.Condition, BloodType.Bool, context);
        EmitConvert(conditionType, BloodType.Bool, context.IL);
        context.IL.Emit(OpCodes.Brfalse, after);
        EmitBlockStatements(loop.Body, context, expected: null, keepValue: false);
        RestoreScope(context, scope);
        context.IL.Emit(OpCodes.Br, conditionStart);
        context.IL.Append(after);
        RestoreScope(context, scope);
        context.Loops.Pop();
    }

    private void EmitLoop(LoopStmt loop, MethodContext context)
    {
        EmitLoopCore(loop.Body, loop.Bindings, null, null, context);
    }

    private void EmitLoopCore(
        BlockStmt body,
        List<LoopBinding>? bindings,
        BloodType? resultType,
        VariableDefinition? resultLocal,
        MethodContext context)
    {
        var start = Instruction.Create(OpCodes.Nop);
        var after = Instruction.Create(OpCodes.Nop);
        var bindingInfos = new List<LoopBindingInfo>();
        var savedLocals = new Dictionary<string, VariableDefinition?>(StringComparer.Ordinal);
        var savedTypes = new Dictionary<string, BloodType?>(StringComparer.Ordinal);
        if (bindings is not null)
        {
            foreach (var binding in bindings)
            {
                savedLocals[binding.Name] = context.Locals.TryGetValue(binding.Name, out var previousLocal) ? previousLocal : null;
                savedTypes[binding.Name] = context.Variables.TryGetValue(binding.Name, out var previousType) ? previousType : null;
            }
        }

        try
        {
            if (bindings is not null)
            {
                foreach (var binding in bindings)
                {
                    var declared = binding.Type is null
                        ? null
                        : ResolveType(binding.Type, context.Namespace, context.Function.TypeBindings);
                    var actual = EmitExpr(binding.Init, declared, context);
                    var localType = declared ?? actual;
                    if (localType.Kind == BloodTypeKind.Unit)
                    {
                        localType = BloodType.Any;
                    }

                    if (!SameType(actual, localType))
                    {
                        EmitConvert(actual, localType, context.IL);
                    }

                    var local = NewVariable(localType, context);
                    context.IL.Emit(OpCodes.Stloc, local);
                    bindingInfos.Add(new LoopBindingInfo(local, localType));
                    context.Locals[binding.Name] = local;
                    context.Variables[binding.Name] = localType;
                }
            }

            context.Loops.Push(new LoopContext
            {
                BreakTarget = after,
                ContinueTarget = start,
                ExceptionDepth = context.ExceptionDepth,
                Bindings = bindings is null ? null : bindingInfos,
                ResultLocal = resultLocal,
                ResultType = resultType,
            });
            context.IL.Append(start);
            EmitBlockStatements(body, context, expected: null, keepValue: false);
            context.IL.Emit(OpCodes.Br, start);
            context.IL.Append(after);
            context.Loops.Pop();
        }
        finally
        {
            if (bindings is not null)
            {
                foreach (var binding in bindings)
                {
                    if (savedLocals[binding.Name] is { } previousLocal)
                    {
                        context.Locals[binding.Name] = previousLocal;
                    }
                    else
                    {
                        context.Locals.Remove(binding.Name);
                    }

                    if (savedTypes[binding.Name] is { } previousType)
                    {
                        context.Variables[binding.Name] = previousType;
                    }
                    else
                    {
                        context.Variables.Remove(binding.Name);
                    }
                }
            }
        }
    }

    private void EmitWhilePattern(WhilePatternStmt loop, MethodContext context)
    {
        var valueType = InferExpr(loop.Value, context);
        var valueLocal = NewTemp(valueType, context);
        var start = Instruction.Create(OpCodes.Nop);
        var after = Instruction.Create(OpCodes.Nop);
        var bindings = CollectPatternBindings(loop.Pattern, valueType, context.Namespace, PatternRole.Test);
        var savedLocals = new Dictionary<string, VariableDefinition?>(StringComparer.Ordinal);
        var savedTypes = new Dictionary<string, BloodType?>(StringComparer.Ordinal);
        foreach (var name in bindings.Keys)
        {
            savedLocals[name] = context.Locals.TryGetValue(name, out var previousLocal) ? previousLocal : null;
            savedTypes[name] = context.Variables.TryGetValue(name, out var previousType) ? previousType : null;
        }

        try
        {
            context.Loops.Push(new LoopContext
            {
                BreakTarget = after,
                ContinueTarget = start,
                ExceptionDepth = context.ExceptionDepth,
            });
            context.IL.Append(start);
            var actual = EmitExpr(loop.Value, valueType, context);
            EmitConvert(actual, valueType, context.IL);
            context.IL.Emit(OpCodes.Stloc, valueLocal);
            EmitPatternTest(loop.Pattern, valueType, valueLocal, context, after, PatternRole.Test);
            EmitBlockStatements(loop.Body, context, expected: null, keepValue: false);
            context.IL.Emit(OpCodes.Br, start);
            context.IL.Append(after);
            context.Loops.Pop();
        }
        finally
        {
            foreach (var name in bindings.Keys)
            {
                if (savedLocals[name] is { } previousLocal)
                {
                    context.Locals[name] = previousLocal;
                }
                else
                {
                    context.Locals.Remove(name);
                }

                if (savedTypes[name] is { } previousType)
                {
                    context.Variables[name] = previousType;
                }
                else
                {
                    context.Variables.Remove(name);
                }
            }
        }
    }

    private void EmitLetPattern(LetPatternStmt statement, MethodContext context)
    {
        var declared = statement.Type is null
            ? null
            : ResolveType(statement.Type, context.Namespace, context.Function.TypeBindings);
        var valueType = EmitExpr(statement.Value, declared, context);
        if (declared is not null)
        {
            EmitConvert(valueType, declared, context.IL);
            valueType = declared;
        }

        var valueLocal = NewTemp(valueType, context);
        context.IL.Emit(OpCodes.Stloc, valueLocal);
        var elseStart = Instruction.Create(OpCodes.Nop);
        var end = Instruction.Create(OpCodes.Nop);
        EmitPatternTest(statement.Pattern, valueType, valueLocal, context, elseStart, PatternRole.Bind);
        context.IL.Emit(OpCodes.Br, end);
        context.IL.Append(elseStart);
        EmitBlockStatements(statement.ElseBlock, context, expected: null, keepValue: false);
        context.IL.Append(end);
    }

    private void EmitFor(ForStmt loop, MethodContext context)
    {
        EmitForCore(
            loop.Binding,
            loop.Iterable,
            loop.Body,
            null,
            loop.Type,
            loop.Pattern,
            null,
            null,
            context);
    }

    private void EmitForCore(
        string binding,
        Expr iterable,
        BlockStmt body,
        BlockStmt? elseBlock,
        TypeNode? type,
        PatternNode? pattern,
        BloodType? resultType,
        VariableDefinition? resultLocal,
        MethodContext context)
    {
        if (iterable is RangeExpr range)
        {
            EmitRangeFor(binding, range, body, elseBlock, type, resultType, resultLocal, context);
            return;
        }

        EmitCollectionFor(binding, iterable, body, elseBlock, type, pattern, resultType, resultLocal, context);
    }

    private void EmitRangeFor(
        string binding,
        RangeExpr range,
        BlockStmt body,
        BlockStmt? elseBlock,
        TypeNode? type,
        BloodType? resultType,
        VariableDefinition? resultLocal,
        MethodContext context)
    {
        var declared = type is null
            ? null
            : ResolveType(type, context.Namespace, context.Function.TypeBindings);
        var rangeStart = range.Start ?? new LiteralExpr(null, "0", TokenKind.Int);
        var rangeEnd = range.End ?? throw new InvalidOperationException("range loop requires an end bound");
        var startType = EmitExpr(rangeStart, null, context);
        var startLocal = new VariableDefinition(TypeRef(startType));
        context.Method.Body.Variables.Add(startLocal);
        context.IL.Emit(OpCodes.Stloc, startLocal);

        var endType = InferExpr(rangeEnd, context);
        var loopType = declared ?? TypeSystem.CommonNumeric(startType, endType);
        if (startType.Kind != loopType.Kind)
        {
            context.IL.Emit(OpCodes.Ldloc, startLocal);
            EmitConvert(startType, loopType, context.IL);
            context.IL.Emit(OpCodes.Stloc, startLocal);
            startLocal.VariableType = TypeRef(loopType);
        }

        var endTypeActual = EmitExpr(rangeEnd, loopType, context);
        if (endTypeActual.Kind != loopType.Kind)
        {
            EmitConvert(endTypeActual, loopType, context.IL);
        }

        var endLocal = new VariableDefinition(TypeRef(loopType));
        context.Method.Body.Variables.Add(endLocal);
        context.IL.Emit(OpCodes.Stloc, endLocal);

        var conditionStart = Instruction.Create(OpCodes.Nop);
        var incrementStart = Instruction.Create(OpCodes.Nop);
        var normalEnd = Instruction.Create(OpCodes.Nop);
        var after = Instruction.Create(OpCodes.Nop);
        context.Loops.Push(new LoopContext
        {
            BreakTarget = after,
            ContinueTarget = incrementStart,
            ExceptionDepth = context.ExceptionDepth,
            ResultLocal = resultLocal,
            ResultType = resultType,
        });

        var previousLocal = context.Locals.TryGetValue(binding, out var oldLocal) ? oldLocal : null;
        var previousType = context.Variables.TryGetValue(binding, out var oldType) ? oldType : null;
        context.Locals[binding] = startLocal;
        context.Variables[binding] = loopType;

        context.IL.Append(conditionStart);
        context.IL.Emit(OpCodes.Ldloc, startLocal);
        context.IL.Emit(OpCodes.Ldloc, endLocal);
        EmitCompare(OpCodes.Clt, OpCodes.Clt_Un, OpCodes.Cgt, OpCodes.Cgt_Un, range.Inclusive ? "<=" : "<", loopType, context.IL);
        context.IL.Emit(OpCodes.Brfalse, normalEnd);

        EmitBlockStatements(body, context, expected: null, keepValue: false);
        context.IL.Append(incrementStart);
        context.IL.Emit(OpCodes.Ldloc, startLocal);
        EmitNumericConstant(1, loopType, context.IL);
        context.IL.Emit(OpCodes.Add);
        context.IL.Emit(OpCodes.Stloc, startLocal);
        context.IL.Emit(OpCodes.Br, conditionStart);
        context.IL.Append(normalEnd);
        context.Loops.Pop();

        if (previousLocal is not null)
        {
            context.Locals[binding] = previousLocal;
        }
        else
        {
            context.Locals.Remove(binding);
        }

        if (previousType is not null)
        {
            context.Variables[binding] = previousType;
        }
        else
        {
            context.Variables.Remove(binding);
        }

        EmitForCompletion(elseBlock, resultType, resultLocal, context);
        context.IL.Append(after);
    }

    private void EmitCollectionFor(
        string binding,
        Expr iterable,
        BlockStmt body,
        BlockStmt? elseBlock,
        TypeNode? type,
        PatternNode? pattern,
        BloodType? resultType,
        VariableDefinition? resultLocal,
        MethodContext context)
    {
        var declared = type is null
            ? null
            : ResolveType(type, context.Namespace, context.Function.TypeBindings);
        var iterableType = EmitExpr(iterable, null, context);
        if (iterableType.Kind is not (BloodTypeKind.Vec or BloodTypeKind.Array)
            && iterableType.ClrType != typeof(ByteSlice) && !IsListSlice(iterableType))
        {
            throw new InvalidOperationException(
                $"managed backend supports `for` over ranges, Vec, arrays and slices; got {TypeSystem.Display(iterableType)}");
        }

        var collection = NewTemp(iterableType, context);
        context.IL.Emit(OpCodes.Stloc, collection);
        EmitIndexedFor(
            binding,
            body,
            elseBlock,
            pattern,
            context,
            collection,
            iterableType,
            declared,
            resultType,
            resultLocal);
    }

    private static bool IsListSlice(BloodType type) =>
        type.ClrType is { IsGenericType: true } clr && clr.GetGenericTypeDefinition() == typeof(ListSlice<>);

    private void EmitIndexedFor(
        string binding,
        BlockStmt body,
        BlockStmt? elseBlock,
        PatternNode? pattern,
        MethodContext context,
        VariableDefinition collection,
        BloodType collectionType,
        BloodType? declaredType,
        BloodType? resultType,
        VariableDefinition? resultLocal)
    {
        var isArray = collectionType.Kind == BloodTypeKind.Array;
        var byteSlice = collectionType.ClrType == typeof(ByteSlice);
        var listSlice = IsListSlice(collectionType);
        var elementType = byteSlice ? BloodType.U8 : listSlice ? collectionType.Args[0] : collectionType.Element!;
        var bindingType = declaredType ?? elementType;
        var indexLocal = new VariableDefinition(_module.TypeSystem.Int32);
        context.Method.Body.Variables.Add(indexLocal);
        context.IL.Emit(OpCodes.Ldc_I4_0);
        context.IL.Emit(OpCodes.Stloc, indexLocal);

        var itemLocal = new VariableDefinition(TypeRef(bindingType));
        context.Method.Body.Variables.Add(itemLocal);

        var conditionStart = Instruction.Create(OpCodes.Nop);
        var incrementStart = Instruction.Create(OpCodes.Nop);
        var normalEnd = Instruction.Create(OpCodes.Nop);
        var after = Instruction.Create(OpCodes.Nop);
        context.Loops.Push(new LoopContext
        {
            BreakTarget = after,
            ContinueTarget = incrementStart,
            ExceptionDepth = context.ExceptionDepth,
            ResultLocal = resultLocal,
            ResultType = resultType,
        });

        var patternBindings = pattern is null
            ? new Dictionary<string, BloodType>(StringComparer.Ordinal)
            : CollectPatternBindings(pattern, bindingType, context.Namespace, PatternRole.Bind);
        var bindingNames = pattern is null
            ? new List<string> { binding }
            : patternBindings.Keys.ToList();
        var savedLocals = bindingNames.ToDictionary(
            name => name,
            name => context.Locals.TryGetValue(name, out var oldLocal) ? oldLocal : null,
            StringComparer.Ordinal);
        var savedTypes = bindingNames.ToDictionary(
            name => name,
            name => context.Variables.TryGetValue(name, out var oldType) ? oldType : null,
            StringComparer.Ordinal);
        if (pattern is null)
        {
            context.Locals[binding] = itemLocal;
            context.Variables[binding] = bindingType;
        }

        context.IL.Append(conditionStart);
        context.IL.Emit(OpCodes.Ldloc, indexLocal);
        context.IL.Emit(OpCodes.Ldloc, collection);
        if (byteSlice)
        {
            context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(
                typeof(ByteSlice).GetProperty(nameof(ByteSlice.Length))!.GetMethod!));
        }
        else if (listSlice)
        {
            context.IL.Emit(OpCodes.Callvirt, InstanceMemberRef(TypeRef(collectionType),
                typeof(ListSlice<>).GetProperty(nameof(ListSlice<int>.Count))!.GetMethod!));
        }
        else if (isArray)
        {
            context.IL.Emit(OpCodes.Ldlen);
            context.IL.Emit(OpCodes.Conv_I4);
        }
        else
        {
            context.IL.Emit(OpCodes.Callvirt, ListMethodRef(elementType, "get_Count", BloodType.I32));
        }

        context.IL.Emit(OpCodes.Clt);
        context.IL.Emit(OpCodes.Brfalse, normalEnd);

        context.IL.Emit(OpCodes.Ldloc, collection);
        context.IL.Emit(OpCodes.Ldloc, indexLocal);
        if (byteSlice)
        {
            context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(typeof(ByteSlice).GetMethod(nameof(ByteSlice.Read))!));
        }
        else if (listSlice)
        {
            context.IL.Emit(OpCodes.Callvirt, InstanceMemberRef(TypeRef(collectionType),
                typeof(ListSlice<>).GetProperty("Item")!.GetMethod!));
        }
        else if (isArray)
        {
            EmitArrayLoad(elementType, context.IL);
        }
        else
        {
            var getItem = ListMethodRef(elementType, "get_Item", elementType, BloodType.I32);
            context.IL.Emit(OpCodes.Callvirt, getItem);
        }

        if (!SameType(elementType, bindingType))
        {
            EmitConvert(elementType, bindingType, context.IL);
        }

        context.IL.Emit(OpCodes.Stloc, itemLocal);
        if (pattern is not null)
        {
            EmitPatternTest(pattern, bindingType, itemLocal, context, incrementStart, PatternRole.Bind);
        }

        EmitBlockStatements(body, context, expected: null, keepValue: false);

        context.IL.Append(incrementStart);
        context.IL.Emit(OpCodes.Ldloc, indexLocal);
        context.IL.Emit(OpCodes.Ldc_I4_1);
        context.IL.Emit(OpCodes.Add);
        context.IL.Emit(OpCodes.Stloc, indexLocal);
        context.IL.Emit(OpCodes.Br, conditionStart);
        context.IL.Append(normalEnd);
        context.Loops.Pop();

        foreach (var name in bindingNames)
        {
            if (savedLocals[name] is { } previousLocal)
            {
                context.Locals[name] = previousLocal;
            }
            else
            {
                context.Locals.Remove(name);
            }

            if (savedTypes[name] is { } previousType)
            {
                context.Variables[name] = previousType;
            }
            else
            {
                context.Variables.Remove(name);
            }
        }

        EmitForCompletion(elseBlock, resultType, resultLocal, context);
        context.IL.Append(after);
    }

    private void EmitForCompletion(
        BlockStmt? elseBlock,
        BloodType? resultType,
        VariableDefinition? resultLocal,
        MethodContext context)
    {
        if (elseBlock is not null)
        {
            if (resultLocal is null || resultType is null)
            {
                EmitBlockStatements(elseBlock, context, expected: null, keepValue: false);
                return;
            }

            var actual = EmitBlockValue(elseBlock, resultType, context);
            if (!SameType(actual, resultType))
            {
                EmitConvert(actual, resultType, context.IL);
            }

            context.IL.Emit(OpCodes.Stloc, resultLocal);
            return;
        }

        if (resultLocal is not null && resultType is not null)
        {
            EmitDefault(resultType, context.IL);
            context.IL.Emit(OpCodes.Stloc, resultLocal);
        }
    }

    private void EmitCatchArms(
        List<MatchArm> arms,
        MethodContext context,
        bool valueMode,
        BloodType? targetType,
        VariableDefinition? result)
    {
        context.IL.BeginCatchBlock(_module.ImportReference(typeof(Exception)));
        var exceptionType = TypeSystem.FromClrType(typeof(Exception));
        var exceptionLocal = NewVariable(exceptionType, context);
        context.IL.Emit(OpCodes.Stloc, exceptionLocal);
        context.IL.Emit(OpCodes.Ldloc, exceptionLocal);
        context.IL.Emit(OpCodes.Call, _module.ImportReference(
            typeof(Helpers).GetMethod(nameof(Helpers.ErrorPayload))!));
        var payloadType = BloodType.Any;
        var payloadLocal = NewVariable(payloadType, context);
        context.IL.Emit(OpCodes.Stloc, payloadLocal);
        var previousException = context.ActiveExceptionLocal;
        context.ActiveExceptionLocal = exceptionLocal;
        var success = Instruction.Create(OpCodes.Nop);
        foreach (var arm in arms)
        {
            var scope = SnapshotScope(context);
            var nextArm = Instruction.Create(OpCodes.Nop);
            EmitPatternTest(arm.Pattern, payloadType, payloadLocal, context, nextArm, PatternRole.Test);
            if (arm.Guard is not null)
            {
                var guardType = EmitExpr(arm.Guard, BloodType.Bool, context);
                EmitConvert(guardType, BloodType.Bool, context.IL);
                context.IL.Emit(OpCodes.Brfalse, nextArm);
            }

            BindCatchPattern(arm.Pattern, payloadLocal, context);
            if (valueMode)
            {
                var armType = arm.Body is BlockExpr block
                    ? EmitBlockValue(block.Block, targetType!, context)
                    : EmitExpr(arm.Body, targetType, context);
                EmitConvert(armType, targetType!, context.IL);
                context.IL.Emit(OpCodes.Stloc, result!);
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

            RestoreScope(context, scope);
            context.IL.Emit(OpCodes.Br, success);
            context.IL.Append(nextArm);
        }

        context.IL.Emit(OpCodes.Ldloc, exceptionLocal);
        context.IL.Emit(OpCodes.Throw);
        context.IL.Append(success);
        context.ActiveExceptionLocal = previousException;
    }

    private void BindCatchPattern(
        PatternNode pattern,
        VariableDefinition payloadLocal,
        MethodContext context)
    {
        switch (pattern)
        {
            case IdentifierPattern { Name: not "_" } id:
            {
                var local = NewTemp(BloodType.Any, context);
                context.IL.Emit(OpCodes.Ldloc, payloadLocal);
                context.IL.Emit(OpCodes.Stloc, local);
                context.Locals[id.Name] = local;
                context.Variables[id.Name] = BloodType.Any;
                break;
            }
            case VariantPattern variant:
                var patternTypeName = string.IsNullOrEmpty(variant.TypeName)
                    ? variant.Variant
                    : variant.TypeName + "." + variant.Variant;
                if (TryResolveUserType(patternTypeName, context.Namespace, out var patternStruct)
                    && patternStruct.Struct is not null
                    && patternStruct.Enum is null)
                {
                    var userType = new BloodType(BloodTypeKind.User, patternStruct.FullName);
                    var typedLocal = NewTemp(userType, context);
                    context.IL.Emit(OpCodes.Ldloc, payloadLocal);
                    EmitConvert(BloodType.Any, userType, context.IL);
                    context.IL.Emit(OpCodes.Stloc, typedLocal);
                    BindStructPatternFields(variant, typedLocal, patternStruct, context);
                }
                break;
            case OrPattern { Alternatives.Count: > 0 } orPattern:
                BindCatchPattern(orPattern.Alternatives[0], payloadLocal, context);
                break;
        }
    }

    private void BindStructPatternFields(
        VariantPattern variant,
        VariableDefinition typedValue,
        BloodTypeInfo patternStruct,
        MethodContext context)
    {
        foreach (var (fieldName, child) in variant.Fields)
        {
            if (fieldName == ".." || !patternStruct.Fields.TryGetValue(fieldName, out var field))
            {
                continue;
            }

            context.IL.Emit(OpCodes.Ldloc, typedValue);
            context.IL.Emit(OpCodes.Ldfld, field.Definition);
            var fieldLocal = NewTemp(field.Type, context);
            context.IL.Emit(OpCodes.Stloc, fieldLocal);
            BindCatchPatternValue(child, fieldLocal, field.Type, context);
        }
    }

    private void BindCatchPatternValue(
        PatternNode pattern,
        VariableDefinition source,
        BloodType sourceType,
        MethodContext context)
    {
        switch (pattern)
        {
            case IdentifierPattern { Name: not "_" } id:
            {
                var local = NewTemp(sourceType, context);
                context.IL.Emit(OpCodes.Ldloc, source);
                context.IL.Emit(OpCodes.Stloc, local);
                context.Locals[id.Name] = local;
                context.Variables[id.Name] = sourceType;
                break;
            }
            case OrPattern { Alternatives.Count: > 0 } orPattern:
                BindCatchPatternValue(orPattern.Alternatives[0], source, sourceType, context);
                break;
        }
    }

    private void EmitTryStmt(TryStmt tryStmt, MethodContext context)
    {
        context.IL.BeginExceptionBlock();
        context.ExceptionDepth++;
        EmitBlockStatements(tryStmt.Body, context, expected: null, keepValue: false);
        if (tryStmt.CatchArms is { Count: > 0 } catchArms)
        {
            EmitCatchArms(catchArms, context, valueMode: false, targetType: null, result: null);
        }
        else if (tryStmt.CatchBlock is not null)
        {
            context.IL.BeginCatchBlock(_module.ImportReference(typeof(Exception)));
            var hadLocal = false;
            var hadType = false;
            VariableDefinition? previousLocal = null;
            BloodType? previousType = null;
            if (tryStmt.CatchName is not null)
            {
                hadLocal = context.Locals.TryGetValue(tryStmt.CatchName, out previousLocal);
                hadType = context.Variables.TryGetValue(tryStmt.CatchName, out previousType);
                var catchType = TypeSystem.FromClrType(typeof(Exception));
                var variable = new VariableDefinition(TypeRef(catchType));
                context.Method.Body.Variables.Add(variable);
                context.IL.Emit(OpCodes.Stloc, variable);
                context.Locals[tryStmt.CatchName] = variable;
                context.Variables[tryStmt.CatchName] = catchType;
            }
            else
            {
                context.IL.Emit(OpCodes.Pop);
            }

            EmitBlockStatements(tryStmt.CatchBlock, context, expected: null, keepValue: false);
            if (tryStmt.CatchName is not null)
            {
                if (hadLocal)
                {
                    context.Locals[tryStmt.CatchName] = previousLocal!;
                }
                else
                {
                    context.Locals.Remove(tryStmt.CatchName);
                }

                if (hadType)
                {
                    context.Variables[tryStmt.CatchName] = previousType!;
                }
                else
                {
                    context.Variables.Remove(tryStmt.CatchName);
                }
            }
        }

        context.ExceptionDepth--;
        if (tryStmt.FinallyBlock is not null)
        {
            context.IL.BeginFinallyBlock();
            context.FinallyDepth++;
            EmitBlockStatements(tryStmt.FinallyBlock, context, expected: null, keepValue: false);
            context.FinallyDepth--;
        }

        context.IL.EndExceptionBlock();
    }
}
