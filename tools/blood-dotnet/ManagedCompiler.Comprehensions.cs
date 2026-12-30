using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Blood.Dotnet;

internal sealed partial class ManagedCompiler
{
    private BloodType InferComprehension(
        ComprehensionExpr comprehension,
        MethodContext context,
        BloodType? expected)
    {
        var scope = SnapshotScope(context);
        try
        {
            var bindingType = InferComprehensionBindingType(comprehension, context);
            context.Variables[comprehension.Binding] = bindingType;
            if (comprehension.Filter is not null)
            {
                InferExpr(comprehension.Filter, context, BloodType.Bool);
            }

            var elementExpected = IsSetType(expected) ? expected!.Args[0] : null;
            var elementType = InferExpr(comprehension.Element, context, elementExpected);
            return IsSetType(expected) ? expected! : BloodType.Vec(elementType);
        }
        finally
        {
            RestoreScope(context, scope);
        }
    }

    private BloodType EmitComprehension(ComprehensionExpr comprehension, BloodType? expected, MethodContext context)
    {
        var scope = SnapshotScope(context);
        try
        {
            if (comprehension.Iterable is RangeExpr range)
            {
                return EmitRangeComprehension(comprehension, range, expected, context);
            }

            return EmitCollectionComprehension(comprehension, expected, context);
        }
        finally
        {
            RestoreScope(context, scope);
        }
    }

    private BloodType InferComprehensionBindingType(ComprehensionExpr comprehension, MethodContext context)
    {
        if (comprehension.BindingType is not null)
        {
            return ResolveType(comprehension.BindingType, context.Namespace, context.Function.TypeBindings);
        }

        if (comprehension.Iterable is RangeExpr range)
        {
            var start = range.Start ?? new LiteralExpr(null, "0", TokenKind.Int);
            var end = range.End ?? throw new InvalidOperationException("range comprehension requires an end bound");
            return TypeSystem.CommonNumeric(InferExpr(start, context), InferExpr(end, context));
        }

        var iterable = InferExpr(comprehension.Iterable, context);
        if (iterable.Kind == BloodTypeKind.Vec) return iterable.Args[0];
        if (iterable.Kind == BloodTypeKind.Array) return iterable.Element!;
        throw new InvalidOperationException(
            $"comprehension supports ranges, Vec, and arrays; got {TypeSystem.Display(iterable)}");
    }

    private BloodType EmitRangeComprehension(
        ComprehensionExpr comprehension,
        RangeExpr range,
        BloodType? expected,
        MethodContext context)
    {
        var loopType = InferComprehensionBindingType(comprehension, context);
        var rangeStart = range.Start ?? new LiteralExpr(null, "0", TokenKind.Int);
        var rangeEnd = range.End ?? throw new InvalidOperationException("range comprehension requires an end bound");
        var startType = EmitExpr(rangeStart, loopType, context);
        EmitConvert(startType, loopType, context.IL);
        var start = NewTemp(loopType, context);
        context.IL.Emit(OpCodes.Stloc, start);
        var endType = EmitExpr(rangeEnd, loopType, context);
        EmitConvert(endType, loopType, context.IL);
        var end = NewTemp(loopType, context);
        context.IL.Emit(OpCodes.Stloc, end);

        context.Variables[comprehension.Binding] = loopType;
        context.Locals[comprehension.Binding] = start;
        var elementExpected = IsSetType(expected) ? expected!.Args[0] : null;
        var elementType = InferExpr(comprehension.Element, context, elementExpected);
        var resultType = IsSetType(expected) ? expected! : BloodType.Vec(elementType);
        var result = NewTemp(resultType, context);
        EmitNewCollection(resultType, context.IL);
        context.IL.Emit(OpCodes.Stloc, result);

        var condition = Instruction.Create(OpCodes.Nop);
        var increment = Instruction.Create(OpCodes.Nop);
        var after = Instruction.Create(OpCodes.Nop);
        context.Loops.Push(new LoopContext
        {
            BreakTarget = after,
            ContinueTarget = increment,
            ExceptionDepth = context.ExceptionDepth,
        });
        context.IL.Append(condition);
        context.IL.Emit(OpCodes.Ldloc, start);
        context.IL.Emit(OpCodes.Ldloc, end);
        EmitCompare(OpCodes.Clt, OpCodes.Clt_Un, OpCodes.Cgt, OpCodes.Cgt_Un, range.Inclusive ? "<=" : "<", loopType, context.IL);
        context.IL.Emit(OpCodes.Brfalse, after);
        var skip = Instruction.Create(OpCodes.Nop);
        if (comprehension.Filter is not null)
        {
            var filterType = EmitExpr(comprehension.Filter, BloodType.Bool, context);
            EmitConvert(filterType, BloodType.Bool, context.IL);
            context.IL.Emit(OpCodes.Brfalse, skip);
        }

        context.IL.Emit(OpCodes.Ldloc, result);
        var valueType = EmitExpr(comprehension.Element, elementType, context);
        EmitConvert(valueType, elementType, context.IL);
        EmitCollectionAdd(resultType, context.IL);
        context.IL.Append(skip);

        context.IL.Append(increment);
        context.IL.Emit(OpCodes.Ldloc, start);
        EmitNumericConstant(1, loopType, context.IL);
        context.IL.Emit(OpCodes.Add);
        context.IL.Emit(OpCodes.Stloc, start);
        context.IL.Emit(OpCodes.Br, condition);
        context.IL.Append(after);
        context.Loops.Pop();
        context.IL.Emit(OpCodes.Ldloc, result);
        return resultType;
    }

    private BloodType EmitCollectionComprehension(
        ComprehensionExpr comprehension,
        BloodType? expected,
        MethodContext context)
    {
        var iterableType = EmitExpr(comprehension.Iterable, null, context);
        var collection = NewTemp(iterableType, context);
        context.IL.Emit(OpCodes.Stloc, collection);
        var isArray = iterableType.Kind == BloodTypeKind.Array;
        if (!isArray && iterableType.Kind != BloodTypeKind.Vec)
        {
            throw new InvalidOperationException(
                $"comprehension supports ranges, Vec, and arrays; got {TypeSystem.Display(iterableType)}");
        }

        var sourceElement = isArray ? iterableType.Element! : iterableType.Args[0];
        var bindingType = comprehension.BindingType is not null
            ? ResolveType(comprehension.BindingType, context.Namespace, context.Function.TypeBindings)
            : sourceElement;
        var item = NewTemp(bindingType, context);
        context.Variables[comprehension.Binding] = bindingType;
        context.Locals[comprehension.Binding] = item;
        var elementExpected = IsSetType(expected) ? expected!.Args[0] : null;
        var elementType = InferExpr(comprehension.Element, context, elementExpected);
        var resultType = IsSetType(expected) ? expected! : BloodType.Vec(elementType);
        var result = NewTemp(resultType, context);
        EmitNewCollection(resultType, context.IL);
        context.IL.Emit(OpCodes.Stloc, result);

        var index = NewTemp(BloodType.I32, context);
        context.IL.Emit(OpCodes.Ldc_I4_0);
        context.IL.Emit(OpCodes.Stloc, index);
        var condition = Instruction.Create(OpCodes.Nop);
        var increment = Instruction.Create(OpCodes.Nop);
        var after = Instruction.Create(OpCodes.Nop);
        context.Loops.Push(new LoopContext
        {
            BreakTarget = after,
            ContinueTarget = increment,
            ExceptionDepth = context.ExceptionDepth,
        });
        context.IL.Append(condition);
        context.IL.Emit(OpCodes.Ldloc, index);
        if (isArray)
        {
            context.IL.Emit(OpCodes.Ldloc, collection);
            context.IL.Emit(OpCodes.Ldlen);
            context.IL.Emit(OpCodes.Conv_I4);
        }
        else
        {
            context.IL.Emit(OpCodes.Ldloc, collection);
            context.IL.Emit(OpCodes.Callvirt, ListMethodRef(sourceElement, "get_Count", BloodType.I32));
        }

        context.IL.Emit(OpCodes.Clt);
        context.IL.Emit(OpCodes.Brfalse, after);
        var skip = Instruction.Create(OpCodes.Nop);
        context.IL.Emit(OpCodes.Ldloc, collection);
        context.IL.Emit(OpCodes.Ldloc, index);
        if (isArray)
        {
            EmitArrayLoad(sourceElement, context.IL);
        }
        else
        {
            context.IL.Emit(OpCodes.Callvirt, ListMethodRef(sourceElement, "get_Item", sourceElement, BloodType.I32));
        }

        if (!SameType(sourceElement, bindingType))
        {
            EmitConvert(sourceElement, bindingType, context.IL);
        }

        context.IL.Emit(OpCodes.Stloc, item);
        if (comprehension.Filter is not null)
        {
            var filterType = EmitExpr(comprehension.Filter, BloodType.Bool, context);
            EmitConvert(filterType, BloodType.Bool, context.IL);
            context.IL.Emit(OpCodes.Brfalse, skip);
        }

        context.IL.Emit(OpCodes.Ldloc, result);
        var valueType = EmitExpr(comprehension.Element, elementType, context);
        EmitConvert(valueType, elementType, context.IL);
        EmitCollectionAdd(resultType, context.IL);
        context.IL.Append(skip);
        context.IL.Append(increment);
        context.IL.Emit(OpCodes.Ldloc, index);
        context.IL.Emit(OpCodes.Ldc_I4_1);
        context.IL.Emit(OpCodes.Add);
        context.IL.Emit(OpCodes.Stloc, index);
        context.IL.Emit(OpCodes.Br, condition);
        context.IL.Append(after);
        context.Loops.Pop();
        context.IL.Emit(OpCodes.Ldloc, result);
        return resultType;
    }

    private void EmitNewCollection(BloodType collectionType, ILProcessor il)
    {
        var element = collectionType.Args[0];
        il.Emit(OpCodes.Newobj, IsSetType(collectionType)
            ? SetCtorRef(element)
            : ListCtorRef(element));
    }

    private void EmitCollectionAdd(BloodType collectionType, ILProcessor il)
    {
        var element = collectionType.Args[0];
        if (IsSetType(collectionType))
        {
            il.Emit(OpCodes.Callvirt, SetMethodRef(element, "insert", BloodType.Bool, element));
            il.Emit(OpCodes.Pop);
            return;
        }

        EmitGenericHelper(nameof(Blood.Runtime.Helpers.Push), [element], il);
    }
}
