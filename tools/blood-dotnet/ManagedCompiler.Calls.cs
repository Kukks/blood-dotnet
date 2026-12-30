using System.Reflection;
using System.Numerics;
using System.Runtime.Intrinsics;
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
    private static string CallName(string name) => name switch
    {
        "Option.Some" => ".Some",
        "Option.None" => ".None",
        "Result.Ok" => ".Ok",
        "Result.Err" => ".Err",
        _ => name,
    };

    private BloodType InferCall(CallExpr call, MethodContext context, BloodType? expected)
    {
        if (call.Target is IdentifierExpr identifier)
        {
            var name = CallName(identifier.Name);
            if (name is ".Some" or "Some")
            {
                var expectedElement = expected is { Kind: BloodTypeKind.Option } ? expected.Args[0] : null;
                var arg = call.Arguments.Count > 0
                    ? InferExpr(call.Arguments[0], context, expectedElement)
                    : BloodType.Any;
                return new BloodType(BloodTypeKind.Option, "Option", [arg], arg);
            }

            if (name is ".None" or "None")
            {
                return expected is { Kind: BloodTypeKind.Option }
                    ? expected
                    : new BloodType(BloodTypeKind.Option, "Option", [BloodType.Any], BloodType.Any);
            }

            if (name is ".Ok" or "Ok" or ".Err" or "Err")
            {
                var okType = name.EndsWith("Ok", StringComparison.Ordinal)
                    ? (call.Arguments.Count > 0 ? InferExpr(call.Arguments[0], context) : BloodType.Any)
                    : expected is { Kind: BloodTypeKind.Result } ? expected.Args[0] : BloodType.Any;
                var errType = name.EndsWith("Err", StringComparison.Ordinal)
                    ? (call.Arguments.Count > 0 ? InferExpr(call.Arguments[0], context) : BloodType.Any)
                    : expected is { Kind: BloodTypeKind.Result } ? expected.Args[1] : BloodType.Any;
                return new BloodType(BloodTypeKind.Result, "Result", [okType, errType], okType);
            }

            if (name.StartsWith(".", StringComparison.Ordinal)
                && TryResolveExpectedEnumVariant(name, expected, out var expectedEnum, out _))
            {
                return new BloodType(BloodTypeKind.User, expectedEnum.FullName);
            }

            if (name == "__fail")
            {
                return BloodType.Unit;
            }

            if (TryResolveFunction(name, context.Namespace, out var function))
            {
                return function.ReturnType;
            }

            if (TryResolveGenericFunctionCall(name, call, context, expected, out var genericFunction))
            {
                return genericFunction.ReturnType;
            }

            if (TryResolveTypeDefaultCall(name, context, out var defaultType))
            {
                return defaultType;
            }

            if (TryResolveTraitCall(name, call, context, expected, out var traitFunction))
            {
                return traitFunction.ReturnType;
            }

            if (TryInferBuiltinTrait(name, call, expected, out var builtinTraitType))
            {
                return builtinTraitType;
            }

            if (IsVecFactoryCall(name))
            {
                var element = name.EndsWith("_u8", StringComparison.Ordinal)
                    ? BloodType.U8
                    : ResolveVecElementType(call, context, expected);
                return BloodType.Vec(element);
            }

            if (name is "Vec.filled" or "std.Vec.filled" or "buf.filled" or "std.buf.filled")
            {
                var element = ResolveFilledElementType(call, context, expected);
                return BloodType.Vec(element);
            }

            if (IsStdSetFactoryCall(name, context))
            {
                var element = ResolveSetElementType(call, context, expected);
                return MakeSetType(element);
            }

            if (name is "Map.new" or "std.Map.new")
            {
                if (expected is { Kind: BloodTypeKind.Dotnet, ClrType: not null }
                    && expected.ClrType.IsGenericType
                    && expected.ClrType.GetGenericTypeDefinition() == typeof(BloodMap<,>))
                {
                    return expected;
                }

                if (call.TypeArguments.Count == 2)
                {
                    return MakeMapType(
                        ResolveType(call.TypeArguments[0], context.Namespace, context.Function.TypeBindings),
                        ResolveType(call.TypeArguments[1], context.Namespace, context.Function.TypeBindings));
                }

                throw new InvalidOperationException("Map.new requires two type arguments or an annotated binding");
            }

            if (name is "Box.new" or "std.Box.new")
            {
                if (call.Arguments.Count != 1)
                {
                    throw new InvalidOperationException("Box.new expects one value argument");
                }

                return IsBoxType(expected)
                    ? expected!
                    : MakeBoxType(InferExpr(call.Arguments[0], context));
            }

            if (name.EndsWith(".new", StringComparison.Ordinal))
            {
                var typeName = name[..^4];
                if (TryResolveStructOrEnum(typeName, context.Namespace, out var user))
                {
                    return new BloodType(BloodTypeKind.User, user.FullName);
                }

                var explicitArgs = call.TypeArguments
                    .Select(t => ResolveType(t, context.Namespace, context.Function.TypeBindings).ClrType ?? typeof(object))
                    .ToList();
                var clrType = _resolver.ResolveType(typeName, explicitArgs.Count > 0 ? explicitArgs : null);
                return TypeSystem.FromClrType(clrType);
            }

            if (TryInferBuiltinFunction(name, call, context, out var builtinType))
            {
                return builtinType;
            }

            if (TryBindDotnetStaticCall(name, call, context, out var dotnetReturn))
            {
                return dotnetReturn;
            }

            if (TryBindDotnetChainedCall(name, call, context, out var chainedReturn))
            {
                return chainedReturn;
            }

            if (TryResolveEnumVariantCall(name, context.Namespace, out var enumInfo, out _))
            {
                return new BloodType(BloodTypeKind.User, enumInfo.FullName);
            }

            if (TryDesugarEnumVariantMethodCall(name, context, out var enumMethodTarget))
            {
                return InferCall(call with { Target = enumMethodTarget }, context, expected);
            }

            if (TryDesugarDottedValue(name, context, out var desugared))
            {
                return InferCall(call with { Target = desugared }, context, expected);
            }
        }

        if (call.Target is MemberExpr member)
        {
            var receiverType = InferExpr(member.Target, context);
            if (TryInferSimdInstanceMethod(receiverType, member.MemberName, out var simdMethodResult))
            {
                return simdMethodResult;
            }

            if (receiverType.Kind == BloodTypeKind.User
                && TryResolveUserMethodCall(receiverType, member.MemberName, call, context, expected, out var methodFunction))
            {
                return methodFunction.ReturnType;
            }

            if (TryInferBuiltinMethod(receiverType, member.MemberName, call, context, out var builtinMethodType))
            {
                return builtinMethodType;
            }

            if (receiverType.ClrType is not null)
            {
                var explicitGenerics = call.TypeArguments
                    .Select(t => ResolveType(t, context.Namespace, context.Function.TypeBindings).ClrType ?? typeof(object))
                    .ToList();
                try
                {
                    var bound = BindMethodForCall(
                        receiverType.ClrType,
                        member.MemberName,
                        isStatic: false,
                        call,
                        explicitGenerics.Count > 0 ? explicitGenerics : null,
                        context);
                    return BoxAwareReturnType(receiverType, bound.ReturnType);
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException(
                        $"in `{context.Function.Key}` resolving `{member.MemberName}` on "
                        + $"{TypeSystem.Display(receiverType)} from `{member.Target}`: {ex.Message}",
                        ex);
                }
            }
        }

        var callableType = InferExpr(call.Target, context);
        if (callableType.Kind == BloodTypeKind.Function)
        {
            return callableType.Args[^1];
        }

        throw new InvalidOperationException($"cannot resolve call `{call.Target}` in managed backend");
    }

    private BloodType EmitCall(CallExpr call, BloodType? expected, MethodContext context)
    {
        if (call.Target is IdentifierExpr identifier)
        {
            var name = CallName(identifier.Name);
            if (name is ".Some" or "Some")
            {
                return EmitSome(call.Arguments[0], expected, context);
            }

            if (name is ".None" or "None")
            {
                var optionType = expected is { Kind: BloodTypeKind.Option }
                    ? expected
                    : new BloodType(BloodTypeKind.Option, "Option", [BloodType.Any], BloodType.Any);
                EmitGenericHelper("None", [optionType.Args[0]], context.IL);
                return optionType;
            }

            if (name is ".Ok" or "Ok" or ".Err" or "Err")
            {
                return EmitResultVariant(name.TrimStart('.'), call.Arguments, expected, context);
            }

            if (name.StartsWith(".", StringComparison.Ordinal)
                && TryResolveExpectedEnumVariant(name, expected, out var expectedEnum, out var expectedVariant))
            {
                return EmitPayloadVariantCall(expectedEnum, expectedVariant, call.Arguments, context);
            }

            if (name == "__fail")
            {
                var valueType = EmitExpr(call.Arguments[0], null, context);
                EmitConvert(valueType, BloodType.Any, context.IL);
                context.IL.Emit(OpCodes.Newobj, _module.ImportReference(
                    typeof(BloodException).GetConstructor([typeof(object)])!));
                context.IL.Emit(OpCodes.Throw);
                return BloodType.Unit;
            }

            if (TryResolveFunction(name, context.Namespace, out var function))
            {
                return EmitUserFunctionCall(function, call.Arguments, context);
            }

            if (TryResolveGenericFunctionCall(name, call, context, expected, out var genericFunction))
            {
                return EmitUserFunctionCall(genericFunction, call.Arguments, context);
            }

            if (TryResolveTypeDefaultCall(name, context, out var defaultType, out var defaultImpl))
            {
                if (defaultImpl is not null)
                {
                    return EmitUserFunctionCall(defaultImpl, call.Arguments, context);
                }

                EmitDefault(defaultType, context.IL);
                return defaultType;
            }

            if (TryResolveTraitCall(name, call, context, expected, out var traitFunction))
            {
                return EmitUserFunctionCall(traitFunction, call.Arguments, context);
            }

            if (TryEmitBuiltinTrait(name, call, expected, context, out var builtinTraitType))
            {
                return builtinTraitType;
            }

            if (IsVecFactoryCall(name))
            {
                var element = name.EndsWith("_u8", StringComparison.Ordinal)
                    ? BloodType.U8
                    : ResolveVecElementType(call, context, expected);
                if (name is "Vec.zeroed_u8" or "std.Vec.zeroed_u8" or "buf.zeroed_u8" or "std.buf.zeroed_u8")
                {
                    if (call.Arguments.Count != 1)
                    {
                        throw new InvalidOperationException("Vec.zeroed_u8 expects one length argument");
                    }

                    var count = EmitExpr(call.Arguments[0], BloodType.I64, context);
                    EmitConvert(count, BloodType.I64, context.IL);
                    context.IL.Emit(OpCodes.Ldc_I4_0);
                    context.IL.Emit(OpCodes.Conv_U1);
                    EmitGenericHelper("Filled", [BloodType.U8], context.IL);
                }
                else if (IsVecCapacityCall(name))
                {
                    if (call.Arguments.Count != 1)
                    {
                        throw new InvalidOperationException("Vec.with_capacity expects one capacity argument");
                    }

                    var count = EmitExpr(call.Arguments[0], BloodType.I32, context);
                    EmitConvert(count, BloodType.I32, context.IL);
                    EmitGenericHelper(nameof(Helpers.NewList), [element], context.IL);
                }
                else
                {
                    context.IL.Emit(OpCodes.Newobj, ListCtorRef(element));
                }

                return BloodType.Vec(element);
            }

            if (name is "Vec.filled" or "std.Vec.filled" or "buf.filled" or "std.buf.filled")
            {
                var element = ResolveFilledElementType(call, context, expected);
                if (call.Arguments.Count != 2)
                {
                    throw new InvalidOperationException("Vec.filled expects a count and a fill value");
                }

                var count = EmitExpr(call.Arguments[0], BloodType.I64, context);
                EmitConvert(count, BloodType.I64, context.IL);
                var value = EmitExpr(call.Arguments[1], element, context);
                EmitConvert(value, element, context.IL);
                EmitGenericHelper("Filled", [element], context.IL);
                return BloodType.Vec(element);
            }

            if (IsStdSetFactoryCall(name, context))
            {
                var element = ResolveSetElementType(call, context, expected);
                var setType = MakeSetType(element);
                context.IL.Emit(OpCodes.Newobj, SetCtorRef(element));
                if (name.EndsWith("with_capacity", StringComparison.Ordinal))
                {
                    if (call.Arguments.Count != 1)
                    {
                        throw new InvalidOperationException("Set.with_capacity expects one capacity argument");
                    }

                    context.IL.Emit(OpCodes.Dup);
                    var count = EmitExpr(call.Arguments[0], BloodType.U64, context);
                    EmitConvert(count, BloodType.U64, context.IL);
                    context.IL.Emit(OpCodes.Callvirt, SetMethodRef(
                        element,
                        "reserve",
                        BloodType.Unit,
                        BloodType.U64));
                }

                return setType;
            }

            if (name is "Map.new" or "std.Map.new")
            {
                BloodType mapType;
                if (expected is { Kind: BloodTypeKind.Dotnet, ClrType: not null }
                    && expected.ClrType.IsGenericType
                    && expected.ClrType.GetGenericTypeDefinition() == typeof(BloodMap<,>))
                {
                    mapType = expected;
                }
                else if (call.TypeArguments.Count == 2)
                {
                    mapType = MakeMapType(
                        ResolveType(call.TypeArguments[0], context.Namespace, context.Function.TypeBindings),
                        ResolveType(call.TypeArguments[1], context.Namespace, context.Function.TypeBindings));
                }
                else
                {
                    throw new InvalidOperationException("Map.new requires two type arguments or an annotated binding");
                }

                context.IL.Emit(OpCodes.Newobj, _module.ImportReference(
                    mapType.ClrType!.GetConstructor(Type.EmptyTypes)!));
                return mapType;
            }

            if (name is "Box.new" or "std.Box.new")
            {
                if (call.Arguments.Count != 1)
                {
                    throw new InvalidOperationException("Box.new expects one value argument");
                }

                var boxType = IsBoxType(expected)
                    ? expected!
                    : MakeBoxType(InferExpr(call.Arguments[0], context));
                var physicalElement = TypeSystem.FromClrType(boxType.ClrType!.GetGenericArguments()[0]);
                var valueType = EmitExpr(call.Arguments[0], boxType.Args[0], context);
                EmitConvert(valueType, physicalElement, context.IL);
                context.IL.Emit(OpCodes.Newobj, _module.ImportReference(
                    boxType.ClrType.GetConstructor([boxType.ClrType.GetGenericArguments()[0]])!));
                return boxType;
            }

            if (name.EndsWith(".new", StringComparison.Ordinal))
            {
                return EmitDotnetOrUserConstructor(name[..^4], call, context);
            }

            if (TryEmitBuiltinFunction(name, call, expected, context, out var builtinType))
            {
                return builtinType;
            }

            if (TryEmitDotnetStaticCall(name, call, context, out var dotnetType))
            {
                return dotnetType;
            }

            if (TryEmitDotnetChainedCall(name, call, context, out var chainedType))
            {
                return chainedType;
            }

            if (TryResolveEnumVariantCall(name, context.Namespace, out var enumInfo, out var variant))
            {
                return EmitPayloadVariantCall(enumInfo, variant, call.Arguments, context);
            }

            if (TryDesugarEnumVariantMethodCall(name, context, out var enumMethodTarget))
            {
                return EmitCall(call with { Target = enumMethodTarget }, expected, context);
            }

            if (TryDesugarDottedValue(name, context, out var desugared))
            {
                return EmitCall(call with { Target = desugared }, expected, context);
            }
        }

        if (call.Target is MemberExpr member)
        {
            var receiverType = InferExpr(member.Target, context);
            if (TryInferSimdInstanceMethod(receiverType, member.MemberName, out _))
            {
                return EmitSimdInstanceMethod(member.Target, receiverType, member.MemberName, call, context);
            }

            if (receiverType.Kind == BloodTypeKind.User
                && TryResolveUserMethodCall(receiverType, member.MemberName, call, context, expected, out var methodFunction))
            {
                return EmitUserFunctionCall(methodFunction, [member.Target, ..call.Arguments], context, receiverCount: 1);
            }

            if (TryEmitBuiltinMethod(receiverType, member.MemberName, call with { Target = member.Target }, expected, context, out var builtinMethodType))
            {
                return builtinMethodType;
            }

            if (receiverType.ClrType is not null)
            {
                return EmitDotnetInstanceCall(member.Target, receiverType, member.MemberName, call, context);
            }
        }

        var callableType = InferExpr(call.Target, context);
        if (callableType.Kind == BloodTypeKind.Function)
        {
            return EmitDelegateCall(call, callableType, context);
        }

        throw new InvalidOperationException($"cannot emit call `{call.Target}` in managed backend");
    }

    private bool TryResolveTraitCall(
        string name,
        CallExpr call,
        MethodContext context,
        BloodType? expected,
        out FunctionInfo function)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0)
        {
            function = null!;
            return false;
        }

        if (!_traitImpls.ContainsKey(name))
        {
            name = ComposeKey(context.Namespace, name);
            if (!_traitImpls.ContainsKey(name))
            {
                function = null!;
                return false;
            }
        }

        BloodType? targetType;
        if (call.Arguments.Count > 0)
        {
            targetType = InferExpr(call.Arguments[0], context);
        }
        else
        {
            targetType = expected;
        }

        if (targetType is null)
        {
            function = null!;
            return false;
        }

        return TryResolveTraitMethod(name, targetType, out function);
    }

    private bool TryResolveTraitMethod(string name, BloodType target, out FunctionInfo function)
    {
        function = null!;
        if (!_traitImpls.TryGetValue(name, out var candidates))
        {
            return false;
        }

        var targetKey = TraitTargetKey(target);
        foreach (var candidate in candidates)
        {
            var template = candidate.Method;
            if (candidate.ConcreteKey == targetKey && template.TypeParameters.Count == 0)
            {
                return _functions.TryGetValue(ComposeDeclKey(template.Namespace, template.Name), out function!);
            }
        }

        foreach (var candidate in candidates)
        {
            if (candidate.ConcreteKey is not null)
            {
                continue;
            }
            var template = candidate.Method;
            var bindings = new Dictionary<string, TypeNode>(StringComparer.Ordinal);
            MatchGenericType(candidate.Target, target, template, bindings);
            if (bindings.Count != template.TypeParameters.Count)
            {
                continue;
            }
            var closed = ResolveType(candidate.Target, template.Namespace, bindings);
            if (!SameType(closed, target) || closed.ArrayLength != target.ArrayLength)
            {
                continue;
            }
            if (function is not null)
            {
                throw new InvalidOperationException($"ambiguous trait method `{name}` for {targetKey}");
            }
            function = SpecializeGenericFunction(template, bindings);
        }
        return function is not null;
    }

    private bool TryResolveTypeDefaultCall(string name, MethodContext context, out BloodType type)
    {
        return TryResolveTypeDefaultCall(name, context, out type, out _);
    }

    private bool TryResolveTypeDefaultCall(
        string name,
        MethodContext context,
        out BloodType type,
        out FunctionInfo? implementation)
    {
        if (!name.EndsWith(".default", StringComparison.Ordinal) || name == "std.Default.default")
        {
            type = BloodType.Unit;
            implementation = null;
            return false;
        }

        var typeName = name[..^".default".Length];
        if (TryResolveStructOrEnum(typeName, context.Namespace, out var user))
        {
            type = new BloodType(BloodTypeKind.User, user.FullName);
        }
        else if (!_resolver.TryResolveType(typeName, out var clrType))
        {
            type = BloodType.Unit;
            implementation = null;
            return false;
        }
        else
        {
            type = TypeSystem.FromClrType(clrType);
        }

        implementation = TryResolveTraitMethod("std.Default.default", type, out var function)
            ? function
            : null;
        return true;
    }

    private bool TryInferBuiltinTrait(
        string name,
        CallExpr call,
        BloodType? expected,
        out BloodType result)
    {
        result = BloodType.Unit;
        switch (name)
        {
            case "std.Hash.hash":
                result = BloodType.U64;
                return true;
            case "std.Eq.eq":
            case "std.Ord.unordered":
                result = BloodType.Bool;
                return true;
            case "std.Ord.cmp":
                result = TypeSystem.FromClrType(typeof(Ordering));
                return true;
            case "std.Show.show":
                return call.Arguments.Count >= 2;
            case "std.Default.default":
                if (expected is null)
                {
                    return false;
                }

                result = expected;
                return true;
            default:
                return false;
        }
    }

    private bool TryEmitBuiltinTrait(
        string name,
        CallExpr call,
        BloodType? expected,
        MethodContext context,
        out BloodType result)
    {
        if (!TryInferBuiltinTrait(name, call, expected, out result))
        {
            return false;
        }

        switch (name)
        {
            case "std.Hash.hash":
            {
                var valueType = EmitExpr(call.Arguments[0], null, context);
                EmitGenericHelper("HashValue", [valueType], context.IL);
                return true;
            }
            case "std.Eq.eq":
            case "std.Ord.cmp":
            {
                var leftType = InferExpr(call.Arguments[0], context);
                var rightType = InferExpr(call.Arguments[1], context, leftType);
                var common = leftType.IsNumeric && rightType.IsNumeric
                    ? TypeSystem.CommonNumeric(leftType, rightType)
                    : leftType;
                var actualLeft = EmitExpr(call.Arguments[0], common, context);
                EmitConvert(actualLeft, common, context.IL);
                var actualRight = EmitExpr(call.Arguments[1], common, context);
                EmitConvert(actualRight, common, context.IL);
                EmitGenericHelper(name == "std.Eq.eq" ? "ValueEquals" : "CompareValue", [common], context.IL);
                return true;
            }
            case "std.Ord.unordered":
            {
                var valueType = EmitExpr(call.Arguments[0], null, context);
                EmitGenericHelper("IsUnordered", [valueType], context.IL);
                return true;
            }
            case "std.Show.show":
            {
                EmitMutableStringBuilder(call.Arguments[1], context);
                EmitStringValue(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.PushString))!));
                return true;
            }
            case "std.Default.default":
                EmitDefault(expected!, context.IL);
                return true;
            default:
                return false;
        }
    }

    private BloodType EmitDelegateCall(CallExpr call, BloodType callableType, MethodContext context)
    {
        if (callableType.ClrType is null)
        {
            throw new InvalidOperationException("function value has no .NET delegate type");
        }

        var parameterCount = callableType.Args.Count - 1;
        if (call.Arguments.Count != parameterCount)
        {
            throw new InvalidOperationException(
                $"function value expects {parameterCount} argument(s), got {call.Arguments.Count}");
        }

        var actual = EmitExpr(call.Target, callableType, context);
        EmitConvert(actual, callableType, context.IL);
        for (var i = 0; i < parameterCount; i++)
        {
            var expected = callableType.Args[i];
            var argumentType = EmitExpr(call.Arguments[i], expected, context);
            EmitConvert(argumentType, expected, context.IL);
        }

        var delegateType = callableType.ClrType;
        var openType = delegateType.IsGenericType ? delegateType.GetGenericTypeDefinition() : delegateType;
        var invoke = openType.GetMethod("Invoke")
            ?? throw new InvalidOperationException("delegate type has no Invoke method");
        context.IL.Emit(OpCodes.Callvirt, InstanceMemberRef(TypeRef(callableType), invoke));
        return callableType.Args[^1];
    }

    private BloodType EmitSome(Expr value, BloodType? expected, MethodContext context)
    {
        var expectedElement = expected is { Kind: BloodTypeKind.Option } ? expected.Args[0] : null;
        var inferred = InferExpr(value, context, expectedElement);
        var optionType = expected is { Kind: BloodTypeKind.Option }
            ? expected
            : new BloodType(BloodTypeKind.Option, "Option", [inferred], inferred);
        var element = optionType.Args[0];
        var actual = EmitExpr(value, element, context);
        EmitConvert(actual, element, context.IL);
        EmitGenericHelper("Some", [element], context.IL);
        return optionType;
    }

    private BloodType EmitResultVariant(string kind, IReadOnlyList<Expr> args, BloodType? expected, MethodContext context)
    {
        var valueType = InferExpr(args[0], context, expected is { Kind: BloodTypeKind.Result }
            ? expected.Args[kind == "Ok" ? 0 : 1]
            : null);
        var resultType = expected is { Kind: BloodTypeKind.Result }
            ? expected
            : kind == "Ok"
                ? new BloodType(BloodTypeKind.Result, "Result", [valueType, BloodType.Any], valueType)
                : new BloodType(BloodTypeKind.Result, "Result", [BloodType.Any, valueType], BloodType.Any);
        var target = resultType.Args[kind == "Ok" ? 0 : 1];
        var actual = EmitExpr(args[0], target, context);
        EmitConvert(actual, target, context.IL);
        EmitGenericHelper(kind == "Ok" ? "Ok" : "Err", [resultType.Args[0], resultType.Args[1]], context.IL);
        return resultType;
    }

    private BloodType EmitUserFunctionCall(FunctionInfo function, IReadOnlyList<Expr> args, MethodContext context, int receiverCount = 0)
    {
        CheckUserCallArity(function, args.Count, receiverCount);

        if (args.Any(ExprContainsExceptionRegion))
        {
            var temps = new List<VariableDefinition>(args.Count);
            for (var i = 0; i < args.Count; i++)
            {
                var expected = function.ParameterTypes[i];
                VariableDefinition temp;
                if (function.Decl.Parameters[i].IsMut && RequiresByRefParameter(expected, true))
                {
                    temp = new VariableDefinition(new ByReferenceType(TypeRef(expected)));
                    context.Method.Body.Variables.Add(temp);
                    EmitMutableValueAddress(args[i], expected, context);
                    context.IL.Emit(OpCodes.Stloc, temp);
                }
                else if (function.Decl.Parameters[i].IsMut && expected.Kind == BloodTypeKind.Str)
                {
                    temp = new VariableDefinition(_module.ImportReference(typeof(StringBuilder)));
                    context.Method.Body.Variables.Add(temp);
                    EmitMutableStringBuilder(args[i], context);
                    context.IL.Emit(OpCodes.Stloc, temp);
                }
                else
                {
                    var actual = EmitExpr(args[i], expected, context);
                    EmitConvert(actual, expected, context.IL);
                    temp = new VariableDefinition(TypeRef(expected));
                    context.Method.Body.Variables.Add(temp);
                    context.IL.Emit(OpCodes.Stloc, temp);
                }

                temps.Add(temp);
            }

            foreach (var temp in temps)
            {
                context.IL.Emit(OpCodes.Ldloc, temp);
            }

            EmitDefaultArguments(function, args.Count, context.IL);
            context.IL.Emit(OpCodes.Call, function.Method);
            return function.ReturnType;
        }

        for (var i = 0; i < args.Count; i++)
        {
            var expected = function.ParameterTypes[i];
            if (function.Decl.Parameters[i].IsMut && RequiresByRefParameter(expected, true))
            {
                EmitMutableValueAddress(args[i], expected, context);
                continue;
            }

            if (function.Decl.Parameters[i].IsMut && expected.Kind == BloodTypeKind.Str)
            {
                EmitMutableStringBuilder(args[i], context);
                continue;
            }

            var actual = EmitExpr(args[i], expected, context);
            EmitConvert(actual, expected, context.IL);
        }

        EmitDefaultArguments(function, args.Count, context.IL);
        context.IL.Emit(OpCodes.Call, function.Method);
        return function.ReturnType;
    }

    private static void CheckUserCallArity(FunctionInfo function, int supplied, int receiverCount = 0)
    {
        var parameters = function.Decl.Parameters;
        if (supplied == parameters.Count)
        {
            return;
        }

        var required = Math.Max(receiverCount, parameters.FindLastIndex(p => p.DefaultValue is null || p.IsMut) + 1);
        if (supplied < required || supplied > parameters.Count)
        {
            var arity = required == parameters.Count
                ? (required - receiverCount).ToString()
                : $"{required - receiverCount} to {parameters.Count - receiverCount}";
            throw new InvalidOperationException(
                $"function `{function.Key}` expects {arity} argument(s), got {supplied - receiverCount}");
        }
    }

    private void EmitDefaultArguments(FunctionInfo function, int supplied, ILProcessor il)
    {
        for (var i = supplied; i < function.Decl.Parameters.Count; i++)
        {
            var parameter = function.Decl.Parameters[i];
            var expected = function.ParameterTypes[i];
            try
            {
                var actual = EmitConstantExpr(parameter.DefaultValue!, function.Decl.Namespace, expected, il);
                EmitConvert(actual, expected, il);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException(
                    $"cannot emit default for parameter `{parameter.Name}` of `{function.Key}`: {ex.Message}", ex);
            }
        }
    }

    private static bool ExprContainsExceptionRegion(Expr expression) =>
        expression switch
        {
            TryExpr or TryValueExpr or CatchExpr => true,
            NamedArgExpr named => ExprContainsExceptionRegion(named.Value),
            ReturnExpr ret => ret.Value is not null && ExprContainsExceptionRegion(ret.Value),
            AssertExpr assert => ExprContainsExceptionRegion(assert.Condition),
            UnaryExpr unary => ExprContainsExceptionRegion(unary.Operand),
            BinaryExpr binary => ExprContainsExceptionRegion(binary.Left)
                || ExprContainsExceptionRegion(binary.Right),
            IsPatternExpr isPattern => ExprContainsExceptionRegion(isPattern.Value),
            CastExpr cast => ExprContainsExceptionRegion(cast.Value),
            AssignExpr assign => ExprContainsExceptionRegion(assign.Target)
                || ExprContainsExceptionRegion(assign.Value),
            PostfixExpr postfix => ExprContainsExceptionRegion(postfix.Operand),
            CallExpr call => ExprContainsExceptionRegion(call.Target)
                || call.Arguments.Any(ExprContainsExceptionRegion),
            MemberExpr member => ExprContainsExceptionRegion(member.Target),
            IndexExpr index => ExprContainsExceptionRegion(index.Target)
                || ExprContainsExceptionRegion(index.Index),
            ArrayExpr array => array.Elements.Any(ExprContainsExceptionRegion)
                || (array.RepeatCount is not null && ExprContainsExceptionRegion(array.RepeatCount)),
            TupleExpr tuple => tuple.Elements.Any(ExprContainsExceptionRegion),
            StructLiteralExpr literal => literal.Fields.Any(field => ExprContainsExceptionRegion(field.Value)),
            BlockExpr block => BlockContainsExceptionRegion(block.Block),
            IfExpr ifExpr => ExprContainsExceptionRegion(ifExpr.Condition)
                || BlockContainsExceptionRegion(ifExpr.Then)
                || (ifExpr.ElseBlock is not null && BlockContainsExceptionRegion(ifExpr.ElseBlock))
                || (ifExpr.ElseIf is not null && ExprContainsExceptionRegion(ifExpr.ElseIf)),
            MatchExpr match => ExprContainsExceptionRegion(match.Value)
                || match.Arms.Any(arm =>
                    (arm.Guard is not null && ExprContainsExceptionRegion(arm.Guard))
                    || ExprContainsExceptionRegion(arm.Body)),
            LoopExpr loop => BlockContainsExceptionRegion(loop.Body),
            ForExpr forExpr => ExprContainsExceptionRegion(forExpr.Iterable)
                || BlockContainsExceptionRegion(forExpr.Body)
                || (forExpr.ElseBlock is not null && BlockContainsExceptionRegion(forExpr.ElseBlock)),
            _ => false,
        };

    private static bool BlockContainsExceptionRegion(BlockStmt block) =>
        block.Statements.Any(statement => statement switch
        {
            BlockStmt nested => BlockContainsExceptionRegion(nested),
            ExprStmt exprStmt => ExprContainsExceptionRegion(exprStmt.Expression),
            LetStmt let => ExprContainsExceptionRegion(let.Value),
            LetPatternStmt letPattern => ExprContainsExceptionRegion(letPattern.Value)
                || BlockContainsExceptionRegion(letPattern.ElseBlock),
            ReturnStmt ret => ret.Value is not null && ExprContainsExceptionRegion(ret.Value),
            BreakStmt brk => brk.Value is not null && ExprContainsExceptionRegion(brk.Value),
            ContinueStmt cont => cont.Values?.Any(ExprContainsExceptionRegion) == true,
            WhileStmt loop => ExprContainsExceptionRegion(loop.Condition) || BlockContainsExceptionRegion(loop.Body),
            LoopStmt loop => BlockContainsExceptionRegion(loop.Body),
            WhilePatternStmt loop => ExprContainsExceptionRegion(loop.Value)
                || BlockContainsExceptionRegion(loop.Body),
            ForStmt loop => ExprContainsExceptionRegion(loop.Iterable)
                || BlockContainsExceptionRegion(loop.Body),
            AssertStmt assert => ExprContainsExceptionRegion(assert.Condition),
            FailStmt fail => ExprContainsExceptionRegion(fail.Value),
            DeferStmt defer => defer.ErrorOnly || BlockContainsExceptionRegion(new BlockStmt([defer.Statement])),
            ProvideStmt provide => BlockContainsExceptionRegion(provide.Body),
            TryStmt => true,
            _ => false,
        });

    private void EmitMutableValueAddress(Expr argument, BloodType expected, MethodContext context)
    {
        if (argument is IdentifierExpr dotted && TryDesugarDottedValue(dotted.Name, context, out var fieldAccess))
        {
            argument = fieldAccess;
        }

        switch (argument)
        {
            case IdentifierExpr id:
                if (context.Locals.TryGetValue(id.Name, out var local))
                {
                    context.IL.Emit(OpCodes.Ldloca, local);
                    return;
                }

                if (context.Parameters.TryGetValue(id.Name, out var parameterIndex))
                {
                    if (!IsByRefParameter(context.Function, parameterIndex))
                    {
                        throw new InvalidOperationException(
                            $"mutable argument `{id.Name}` has no stable storage in `{context.Function.Key}`");
                    }

                    context.IL.Emit(OpCodes.Ldarg, context.Method.Parameters[parameterIndex]);
                    return;
                }

                throw new InvalidOperationException(
                    $"mutable argument `{id.Name}` must refer to a local variable or mutable parameter");
            case IndexExpr item when item.Index is not RangeExpr:
            {
                var collection = InferExpr(item.Target, context);
                if (collection.Kind is not (BloodTypeKind.Vec or BloodTypeKind.Array)
                    || collection.Element is null || !SameType(collection.Element, expected))
                {
                    throw new InvalidOperationException("mutable index must refer to an array or Vec element of the expected type");
                }

                EmitExpr(item.Target, collection, context);
                EmitScalarArgument(item.Index, BloodType.I32, context);
                if (collection.Kind == BloodTypeKind.Array)
                {
                    context.IL.Emit(OpCodes.Ldelema, TypeRef(expected));
                }
                else
                {
                    EmitGenericHelper(nameof(Helpers.MutableItem), [expected], context.IL);
                }
                return;
            }
            case MemberExpr member:
            {
                var receiverType = InferExpr(member.Target, context);
                if (receiverType.Kind == BloodTypeKind.User
                    && _types.TryGetValue(receiverType.Name, out var user)
                    && user.Struct is not null
                    && user.Fields.TryGetValue(member.MemberName, out var field)
                    && SameType(field.Type, expected))
                {
                    var actual = EmitExpr(member.Target, receiverType, context);
                    EmitConvert(actual, receiverType, context.IL);
                    context.IL.Emit(OpCodes.Ldflda, field.Definition);
                    return;
                }

                throw new InvalidOperationException(
                    $"mutable argument `{member}` must refer to a stored Blood struct field");
            }
            default:
                throw new InvalidOperationException(
                    $"mutable argument `{argument}` must refer to local storage");
        }
    }

    private BloodType ResolveBoundArgumentType(CallExpr call, MethodContext context, BloodType? expected)
    {
        if (call.TypeArguments.Count > 0)
        {
            return ResolveType(call.TypeArguments[0], context.Namespace, context.Function.TypeBindings);
        }

        var inferred = InferExpr(call.Arguments[0], context, expected);
        return inferred.Kind == BloodTypeKind.Any && expected is not null ? expected : inferred;
    }

    private static readonly Dictionary<string, string> ScalarUnaryMath = new(StringComparer.Ordinal)
    {
        ["abs"] = "Abs",
        ["sqrt"] = "Sqrt",
        ["sin"] = "Sin",
        ["cos"] = "Cos",
        ["tan"] = "Tan",
        ["asin"] = "Asin",
        ["acos"] = "Acos",
        ["atan"] = "Atan",
        ["sinh"] = "Sinh",
        ["cosh"] = "Cosh",
        ["tanh"] = "Tanh",
        ["exp"] = "Exp",
        ["exp2"] = "Pow",
        ["ln"] = "Log",
        ["log2"] = "Log2",
        ["log10"] = "Log10",
        ["floor"] = "Floor",
        ["ceil"] = "Ceiling",
        ["round"] = "Round",
        ["trunc"] = "Truncate",
        ["cbrt"] = "Cbrt",
        ["erf"] = "Erf",
        ["erfc"] = "Erfc",
    };

    private static readonly Dictionary<string, string> ScalarBinaryMath = new(StringComparer.Ordinal)
    {
        ["atan2"] = "Atan2",
        ["pow"] = "Pow",
        ["copysign"] = "CopySign",
        ["hypot"] = "Hypot",
    };

    private static bool TrySplitScalarBuiltin(string name, out bool isSingle, out string operation)
    {
        if (name.StartsWith("std.f32.", StringComparison.Ordinal))
        {
            isSingle = true;
            operation = name[8..];
            return true;
        }

        if (name.StartsWith("std.f64.", StringComparison.Ordinal))
        {
            isSingle = false;
            operation = name[8..];
            return true;
        }

        isSingle = false;
        operation = "";
        return false;
    }

    private static bool TryInferScalarBuiltin(bool isSingle, string operation, out BloodType result)
    {
        var scalar = isSingle ? BloodType.F32 : BloodType.F64;
        if (operation == "sin_cos")
        {
            result = MakeTupleType([scalar, scalar]);
            return true;
        }

        if (ScalarUnaryMath.ContainsKey(operation)
            || ScalarBinaryMath.ContainsKey(operation)
            || operation is "clamp" or "fma" or "fract" or "min" or "max"
                or "rem_euclid" or "from_bits" or "black_box")
        {
            result = scalar;
            return true;
        }

        if (operation is "is_finite" or "is_nan" or "is_infinite")
        {
            result = BloodType.Bool;
            return true;
        }

        if (operation == "to_bits")
        {
            result = isSingle ? BloodType.U32 : BloodType.U64;
            return true;
        }

        result = BloodType.Unit;
        return false;
    }

    private bool TryEmitScalarBuiltin(
        bool isSingle,
        string operation,
        IReadOnlyList<Expr> arguments,
        MethodContext context,
        out BloodType result)
    {
        result = BloodType.Unit;
        if (!TryInferScalarBuiltin(isSingle, operation, out result))
        {
            return false;
        }

        var scalar = isSingle ? BloodType.F32 : BloodType.F64;
        var clr = isSingle ? typeof(float) : typeof(double);
        var math = isSingle ? typeof(MathF) : typeof(Math);
        if (isSingle && operation is "exp" or "exp2"
            && _functions.TryGetValue("std.f32." + operation, out var source))
        {
            result = EmitUserFunctionCall(source, arguments, context);
            return true;
        }

        switch (operation)
        {
            case "sin_cos":
                RequireScalarArity(operation, arguments.Count, 1);
                EmitScalarArgument(arguments[0], scalar, context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    ScalarRuntimeMethod(math, nameof(Math.SinCos), clr)));
                return true;
            case "rem_euclid":
                RequireScalarArity(operation, arguments.Count, 2);
                EmitScalarArgument(arguments[0], scalar, context);
                EmitScalarArgument(arguments[1], scalar, context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.RemEuclid), [clr, clr])!));
                return true;
            case "from_bits":
            {
                RequireScalarArity(operation, arguments.Count, 1);
                var bitsType = isSingle ? BloodType.U32 : BloodType.U64;
                EmitScalarArgument(arguments[0], bitsType, context);
                if (isSingle)
                {
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        ScalarRuntimeMethod(typeof(BitConverter), nameof(BitConverter.UInt32BitsToSingle), typeof(uint))));
                }
                else
                {
                    EmitConvert(BloodType.U64, BloodType.I64, context.IL);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        ScalarRuntimeMethod(typeof(BitConverter), nameof(BitConverter.Int64BitsToDouble), typeof(long))));
                }

                return true;
            }
            case "to_bits":
            {
                RequireScalarArity(operation, arguments.Count, 1);
                EmitScalarArgument(arguments[0], scalar, context);
                if (isSingle)
                {
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        ScalarRuntimeMethod(typeof(BitConverter), nameof(BitConverter.SingleToUInt32Bits), typeof(float))));
                }
                else
                {
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        ScalarRuntimeMethod(typeof(BitConverter), nameof(BitConverter.DoubleToInt64Bits), typeof(double))));
                }

                return true;
            }
            case "black_box":
                RequireScalarArity(operation, arguments.Count, 1);
                EmitScalarArgument(arguments[0], scalar, context);
                return true;
            case "is_finite":
            case "is_nan":
            case "is_infinite":
            {
                RequireScalarArity(operation, arguments.Count, 1);
                EmitScalarArgument(arguments[0], scalar, context);
                var method = operation switch
                {
                    "is_finite" => nameof(float.IsFinite),
                    "is_nan" => nameof(float.IsNaN),
                    _ => nameof(float.IsInfinity),
                };
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    ScalarRuntimeMethod(clr, method, clr)));
                return true;
            }
            case "clamp":
                RequireScalarArity(operation, arguments.Count, 3);
                for (var i = 0; i < 3; i++)
                {
                    EmitScalarArgument(arguments[i], scalar, context);
                }

                EmitGenericHelper("Clamp", [scalar], context.IL);
                return true;
            case "min":
            case "max":
                RequireScalarArity(operation, arguments.Count, 2);
                EmitScalarArgument(arguments[0], scalar, context);
                EmitScalarArgument(arguments[1], scalar, context);
                EmitGenericHelper(operation == "min" ? "Min" : "Max", [scalar], context.IL);
                return true;
            case "fract":
            {
                RequireScalarArity(operation, arguments.Count, 1);
                EmitScalarArgument(arguments[0], scalar, context);
                var value = NewTemp(scalar, context);
                context.IL.Emit(OpCodes.Stloc, value);
                context.IL.Emit(OpCodes.Ldloc, value);
                context.IL.Emit(OpCodes.Ldloc, value);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    ScalarRuntimeMethod(math, nameof(MathF.Floor), clr)));
                context.IL.Emit(OpCodes.Sub);
                return true;
            }
            case "fma":
                RequireScalarArity(operation, arguments.Count, 3);
                for (var i = 0; i < 3; i++)
                {
                    EmitScalarArgument(arguments[i], scalar, context);
                }

                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    ScalarRuntimeMethod(math, nameof(MathF.FusedMultiplyAdd), clr, clr, clr)));
                return true;
        }

        if (ScalarUnaryMath.TryGetValue(operation, out var unary))
        {
            RequireScalarArity(operation, arguments.Count, 1);
            EmitScalarArgument(arguments[0], scalar, context);
            if (operation == "exp2")
            {
                var exponent = NewTemp(scalar, context);
                context.IL.Emit(OpCodes.Stloc, exponent);
                if (isSingle)
                {
                    context.IL.Emit(OpCodes.Ldc_R4, 2.0f);
                }
                else
                {
                    context.IL.Emit(OpCodes.Ldc_R8, 2.0);
                }

                context.IL.Emit(OpCodes.Ldloc, exponent);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    ScalarRuntimeMethod(math, "Pow", clr, clr)));
                return true;
            }

            if (operation == "round")
            {
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.RoundAway), [clr])!));
                return true;
            }

            context.IL.Emit(OpCodes.Call, _module.ImportReference(
                ScalarRuntimeMethod(math, unary, clr)));
            return true;
        }

        if (ScalarBinaryMath.TryGetValue(operation, out var binary))
        {
            RequireScalarArity(operation, arguments.Count, 2);
            EmitScalarArgument(arguments[0], scalar, context);
            EmitScalarArgument(arguments[1], scalar, context);
            context.IL.Emit(OpCodes.Call, _module.ImportReference(
                ScalarRuntimeMethod(operation == "hypot" ? clr : math, binary, clr, clr)));
            return true;
        }

        result = BloodType.Unit;
        return false;
    }

    private void EmitScalarArgument(Expr expr, BloodType expected, MethodContext context)
    {
        var actual = EmitExpr(expr, expected, context);
        EmitConvert(actual, expected, context.IL);
    }

    private static MethodInfo ScalarRuntimeMethod(Type owner, string name, params Type[] parameters) =>
        owner.GetMethod(name, parameters)
        ?? throw new InvalidOperationException($"runtime method `{owner.Name}.{name}` was not found");

    private static void RequireScalarArity(string operation, int actual, int expected)
    {
        if (actual != expected)
        {
            throw new InvalidOperationException(
                $"scalar operation `{operation}` expects {expected} argument(s), got {actual}");
        }
    }

    private static bool TrySplitSimdBuiltin(string name, out string vectorName, out string operation)
    {
        const string prefix = "std.simd.";
        if (name.StartsWith(prefix, StringComparison.Ordinal))
        {
            var rest = name[prefix.Length..];
            var dot = rest.IndexOf('.');
            if (dot > 0)
            {
                vectorName = rest[..dot];
                operation = rest[(dot + 1)..];
                return true;
            }
        }

        vectorName = "";
        operation = "";
        return false;
    }

    private static bool TryGetSimdShape(
        string vectorName,
        out BloodType bloodElement,
        out Type clrElement,
        out Type vectorDefinition)
    {
        switch (vectorName)
        {
            case "f32x4":
                bloodElement = BloodType.F32;
                clrElement = typeof(float);
                vectorDefinition = typeof(Vector128<>);
                return true;
            case "f32x8":
                bloodElement = BloodType.F32;
                clrElement = typeof(float);
                vectorDefinition = typeof(Vector256<>);
                return true;
            case "f64x2":
                bloodElement = BloodType.F64;
                clrElement = typeof(double);
                vectorDefinition = typeof(Vector128<>);
                return true;
            case "f64x4":
                bloodElement = BloodType.F64;
                clrElement = typeof(double);
                vectorDefinition = typeof(Vector256<>);
                return true;
            default:
                bloodElement = BloodType.Unit;
                clrElement = null!;
                vectorDefinition = null!;
                return false;
        }
    }

    private static bool TryGetSimdVector(Type? vectorType, out Type vectorDefinition, out Type element)
    {
        if (vectorType is not null && vectorType.IsGenericType)
        {
            var definition = vectorType.GetGenericTypeDefinition();
            if (definition == typeof(Vector128<>) || definition == typeof(Vector256<>))
            {
                vectorDefinition = definition;
                element = vectorType.GetGenericArguments()[0];
                return true;
            }
        }

        vectorDefinition = null!;
        element = null!;
        return false;
    }

    private static BloodType SimdVectorType(Type vectorDefinition, Type element) =>
        TypeSystem.FromClrType(vectorDefinition.MakeGenericType(element));

    private static MethodInfo VectorGenericMethod(
        Type vectorDefinition,
        string name,
        Type element,
        int parameterCount,
        bool? arrayArgument = null) =>
        (vectorDefinition == typeof(Vector256<>) ? typeof(Vector256) : typeof(Vector128))
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == name
                && m.IsGenericMethodDefinition
                && m.GetGenericArguments().Length == 1
                && m.GetParameters().Length == parameterCount
                && (arrayArgument is null || m.GetParameters()[0].ParameterType.IsArray == arrayArgument))
            .MakeGenericMethod(element);

    private static MethodInfo SimdToArrayMethod(Type vectorDefinition, Type element) =>
        typeof(Helpers)
            .GetMethod(
                vectorDefinition == typeof(Vector256<>) ? nameof(Helpers.SimdToArray256) : nameof(Helpers.SimdToArray128))!
            .MakeGenericMethod(element);

    private static bool TryInferSimdInstanceMethod(
        BloodType receiverType,
        string methodName,
        out BloodType result)
    {
        if (TryGetSimdVector(receiverType.ClrType, out _, out var element))
        {
            switch (methodName)
            {
                case "all" or "any" when element == typeof(byte):
                    result = BloodType.Bool;
                    return true;
                case "bitmask":
                    result = BloodType.U32;
                    return true;
                case "to_array":
                    result = BloodType.Array(TypeSystem.FromClrType(element));
                    return true;
                case "lane":
                    result = TypeSystem.FromClrType(element);
                    return true;
            }
        }

        result = BloodType.Unit;
        return false;
    }

    private BloodType EmitSimdInstanceMethod(
        Expr target,
        BloodType receiverType,
        string methodName,
        CallExpr call,
        MethodContext context)
    {
        TryGetSimdVector(receiverType.ClrType, out var vectorDefinition, out var element);
        var actual = EmitExpr(target, receiverType, context);
        EmitConvert(actual, receiverType, context.IL);
        switch (methodName)
        {
            case "all" or "any" when element == typeof(byte):
                RequireScalarArity(methodName, call.Arguments.Count, 0);
                return EmitByteSimdMaskReduction(methodName, vectorDefinition, context);
            case "bitmask":
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    VectorGenericMethod(vectorDefinition, "ExtractMostSignificantBits", element, 1)));
                return BloodType.U32;
            case "to_array":
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    SimdToArrayMethod(vectorDefinition, element)));
                return BloodType.Array(TypeSystem.FromClrType(element));
            case "lane":
            {
                var index = EmitExpr(call.Arguments[0], BloodType.I32, context);
                EmitConvert(index, BloodType.I32, context.IL);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    VectorGenericMethod(vectorDefinition, "GetElement", element, 2)));
                return TypeSystem.FromClrType(element);
            }
            default:
                throw new InvalidOperationException($"unsupported SIMD method `{methodName}`");
        }
    }

    private static bool TryIntegerUnary(string name, BloodType? receiver, out BloodType type, out string method)
    {
        type = receiver ?? BloodType.Unit;
        method = "";
        if (receiver is null)
        {
            var dot = name.LastIndexOf('.');
            if (dot <= 4 || !name.StartsWith("std.", StringComparison.Ordinal)
                || !TypeSystem.TryPrimitive(name[4..dot], out type))
            {
                return false;
            }
            name = name[(dot + 1)..];
        }

        method = type.Kind switch
        {
            BloodTypeKind.I8 or BloodTypeKind.I16 or BloodTypeKind.I32 or BloodTypeKind.I64
                when name == "abs" => nameof(Math.Abs),
            BloodTypeKind.U8 or BloodTypeKind.U16 or BloodTypeKind.U32 or BloodTypeKind.U64 => name switch
            {
                "popcount" => nameof(ulong.PopCount),
                "leading_zeros" => nameof(ulong.LeadingZeroCount),
                "trailing_zeros" => nameof(ulong.TrailingZeroCount),
                _ => "",
            },
            _ => "",
        };
        return method.Length != 0;
    }

    private void EmitIntegerUnary(Expr value, BloodType type, string method, MethodContext context)
    {
        EmitScalarArgument(value, type, context);
        var owner = type.IsSignedInteger ? typeof(Math) : type.ClrType!;
        context.IL.Emit(OpCodes.Call, _module.ImportReference(ScalarRuntimeMethod(owner, method, type.ClrType!)));
    }

    private bool TryInferBuiltinFunction(string name, CallExpr call, MethodContext context, out BloodType result)
    {
        result = BloodType.Unit;
        if (name == "std.mem.replace")
        {
            if (call.Arguments.Count != 2 || call.TypeArguments.Count > 1)
            {
                throw new InvalidOperationException("std.mem.replace expects a mutable place and a replacement");
            }

            result = InferExpr(call.Arguments[0], context);
            if (call.TypeArguments.Count == 1 && !SameType(result, ResolveBoundArgumentType(call, context, null)))
            {
                throw new InvalidOperationException("std.mem.replace type argument must match the mutable place");
            }

            return true;
        }

        if (TryIntegerUnary(name, null, out result, out _)
            || TryInferSaturatingBuiltin(name, call, out result)
            || TryInferByteSimdBuiltin(name, call, out result))
        {
            return true;
        }

        if (TrySplitScalarBuiltin(name, out var isSingle, out var scalarOperation)
            && TryInferScalarBuiltin(isSingle, scalarOperation, out result))
        {
            return true;
        }

        if (TrySplitSimdBuiltin(name, out var vectorName, out var simdOperation)
            && TryGetSimdShape(vectorName, out var simdElement, out var simdClr, out var simdDefinition))
        {
            switch (simdOperation)
            {
                case "splat":
                case "from_array":
                    result = SimdVectorType(simdDefinition, simdClr);
                    return true;
                case "to_array":
                    result = BloodType.Array(simdElement);
                    return true;
            }
        }

        switch (name)
        {
            case "std.num.min":
            case "std.num.max":
            case "std.num.clamp":
                result = ResolveBoundArgumentType(call, context, null);
                return true;
            case "std.num.parse_u64":
            case "std.text.parse_u64":
                result = BloodType.U64;
                return true;
            case "std.num.parse_i64":
            case "std.text.parse_i64":
                result = BloodType.I64;
                return true;
            case "std.num.parse_f64":
                result = BloodType.F64;
                return true;
            case "std.num.parse_f32":
                result = BloodType.F32;
                return true;
            case "std.text.join":
            case "std.text.concat":
            case "std.text.repeat":
            case "std.text.from_scalar":
            case "std.text.from_utf8_slice":
            case "std.text.from_utf8_lossy":
            case "std.text.trim_start":
            case "std.text.trim_start_view":
            case "std.text.trim_end":
            case "std.text.trim_end_view":
            case "std.text.trim":
            case "std.text.trim_view":
            case "std.text.replace":
                result = BloodType.Str;
                return true;
            case "std.text.len":
            case "std.text.count":
            case "std.text.char_count":
            case "std.text.decimal_len":
            case "std.text.write_decimal":
            case "std.bytes.encode_utf8_at":
            case "std.slice.copy_bytes":
                result = BloodType.U64;
                return true;
            case "std.text.byte":
                result = BloodType.U8;
                return true;
            case "std.text.contains":
            case "std.text.starts_with":
            case "std.text.ends_with":
            case "std.text.matches_at":
            case "std.text.is_ascii":
            case "std.text.is_ascii_alpha":
            case "std.text.is_ascii_digit":
            case "std.bytes.eq_ignore_ascii_case":
            case "std.bytes.eq":
            case "std.bytes.starts_with":
            case "std.bytes.ends_with":
            case "std.bytes.is_ascii":
            case "std.bytes.is_valid_utf8":
                result = BloodType.Bool;
                return true;
            case "std.bytes.validate_utf8":
                result = BloodType.Unit;
                return true;
            case "std.bytes.count_byte":
            case "std.bytes.common_prefix_len":
            case "std.bytes.find":
            case "std.bytes.find_stop_nibble":
            case "std.bytes.find_stop_nibble_not":
            case "std.bytes.find_stop_nibble_or2":
            case "std.bytes.parse_u64":
                result = BloodType.U64;
                return true;
            case "std.bytes.parse_i64":
                result = BloodType.I64;
                return true;
            case "std.num.parse_i64_bytes":
                result = BloodType.I64;
                return true;
            case "std.num.parse_f64_bytes":
                result = BloodType.F64;
                return true;
            case "std.bytes.rfind_byte":
                result = new BloodType(BloodTypeKind.Option, "Option", [BloodType.U64], BloodType.U64);
                return true;
            case "std.bytes.cmp":
                result = TypeSystem.FromClrType(typeof(Ordering));
                return true;
            case "std.bytes.load_u16_le":
            case "std.bytes.load_u16_be":
                result = BloodType.U16;
                return true;
            case "std.bytes.load_u24_be":
            case "std.bytes.load_u24_le":
            case "std.bytes.load_u32_le":
            case "std.bytes.load_u32_be":
                result = BloodType.U32;
                return true;
            case "std.bytes.load_i16_le":
            case "std.bytes.load_i16_be":
                result = BloodType.I16;
                return true;
            case "std.bytes.load_i32_le":
                result = BloodType.I32;
                return true;
            case "std.bytes.load_i64_le":
                result = BloodType.I64;
                return true;
            case "std.bytes.store_u16_le":
            case "std.bytes.store_u16_le_slice":
            case "std.bytes.store_u16_be_slice":
            case "std.bytes.store_u32_le":
            case "std.bytes.store_u32_le_slice":
            case "std.bytes.store_u32_be_slice":
            case "std.bytes.store_u64_le":
            case "std.bytes.store_u64_le_slice":
            case "std.bytes.store_u64_be_slice":
                result = BloodType.Unit;
                return true;
            case "std.bytes.find_byte":
            case "std.bytes.find_byte2":
            case "std.bytes.load_u64_le":
            case "std.bytes.load_u64_be":
                result = BloodType.U64;
                return true;
            case "std.bytes.Bytes.into_str_lossy":
                result = BloodType.Str;
                return true;
            case "std.text.split":
                result = BloodType.Vec(BloodType.Str);
                return true;
            case "std.sync.next_unique_id":
            case "std.hash.fnv1a":
            case "std.hash.fnv1a_from":
            case "std.perf.heap_bytes":
            case "std.perf.heap_allocs":
            case "std.perf.steps":
                result = BloodType.U64;
                return true;
            case "std.test.assert_msg":
            case "std.test.fail_msg":
                result = BloodType.Unit;
                return true;
            case "std.bytes.of_str":
            case "std.sys.Fs.read":
                result = BloodType.Vec(BloodType.U8);
                return true;
            case "std.bytes.to_str":
                result = BloodType.Str;
                return true;
            case "std.sys.Stdio.write_out":
            case "std.sys.Stdio.eprintln":
            case "std.sys.Fs.write_text":
            case "std.sys.Fs.write":
            case "std.sys.Fs.write_atomic":
            case "std.sys.Fs.read_into":
            case "std.sys.Fs.make_dir_all":
            case "std.sys.Fs.create_dir":
            case "std.sys.Fs.remove":
            case "std.sys.Fs.rename":
            case "dbg":
            case "print":
            case "std.text.clear":
            case "std.text.push_u64":
            case "std.text.reserve":
                result = BloodType.Unit;
                return true;
            case "std.os.args":
                result = BloodType.Vec(BloodType.Str);
                return true;
            case "std.slice.sort":
            case "std.slice.sort_unstable":
            case "std.slice.sort_unstable_by":
                result = BloodType.Unit;
                return true;
            case "std.text.show":
            case "std.sys.Fs.read_text":
                result = BloodType.Str;
                return true;
            case "std.sys.Fs.exists":
                result = BloodType.Bool;
                return true;
            case "std.sys.Fs.copy_file":
                result = BloodType.U64;
                return true;
            default:
                return false;
        }
    }

    private bool TryEmitBuiltinFunction(
        string name,
        CallExpr call,
        BloodType? expected,
        MethodContext context,
        out BloodType result)
    {
        result = BloodType.Unit;
        if (name == "std.mem.replace")
        {
            TryInferBuiltinFunction(name, call, context, out result);
            if (result.Kind == BloodTypeKind.Str && call.Arguments[0] is IdentifierExpr id
                && context.MutableStringLocals.Contains(id.Name))
            {
                var replacement = EmitExpr(call.Arguments[1], BloodType.Str, context);
                EmitConvert(replacement, BloodType.Str, context.IL);
                EmitMutableStringBuilder(id, context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.ReplaceString))!));
                return true;
            }

            var address = new VariableDefinition(new ByReferenceType(TypeRef(result)));
            context.Method.Body.Variables.Add(address);
            EmitMutableValueAddress(call.Arguments[0], result, context);
            context.IL.Emit(OpCodes.Stloc, address);
            var value = NewTemp(result, context);
            var actual = EmitExpr(call.Arguments[1], result, context);
            EmitConvert(actual, result, context.IL);
            context.IL.Emit(OpCodes.Stloc, value);
            context.IL.Emit(OpCodes.Ldloc, address);
            context.IL.Emit(OpCodes.Ldloc, value);
            EmitGenericHelper(nameof(Helpers.Replace), [result], context.IL);
            return true;
        }

        if (TryIntegerUnary(name, null, out result, out var integerMethod))
        {
            RequireScalarArity(name, call.Arguments.Count, 1);
            EmitIntegerUnary(call.Arguments[0], result, integerMethod, context);
            return true;
        }

        if (TryEmitSaturatingBuiltin(name, call, context, out result)
            || TryEmitByteSimdBuiltin(name, call, context, out result))
        {
            return true;
        }

        if (TrySplitScalarBuiltin(name, out var isSingle, out var scalarOperation)
            && TryEmitScalarBuiltin(isSingle, scalarOperation, call.Arguments, context, out result))
        {
            return true;
        }

        if (TrySplitSimdBuiltin(name, out var vectorName, out var simdOperation)
            && TryGetSimdShape(vectorName, out var simdElement, out var simdClr, out var simdDefinition))
        {
            var vectorType = SimdVectorType(simdDefinition, simdClr);
            switch (simdOperation)
            {
                case "splat":
                    EmitScalarArgument(call.Arguments[0], simdElement, context);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        VectorGenericMethod(simdDefinition, "Create", simdClr, 1, arrayArgument: false)));
                    result = vectorType;
                    return true;
                case "from_array":
                {
                    var arrayType = BloodType.Array(simdElement);
                    var actual = EmitExpr(call.Arguments[0], arrayType, context);
                    EmitConvert(actual, arrayType, context.IL);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        VectorGenericMethod(simdDefinition, "Create", simdClr, 1, arrayArgument: true)));
                    result = vectorType;
                    return true;
                }
                case "to_array":
                {
                    var actual = EmitExpr(call.Arguments[0], vectorType, context);
                    EmitConvert(actual, vectorType, context.IL);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        SimdToArrayMethod(simdDefinition, simdClr)));
                    result = BloodType.Array(simdElement);
                    return true;
                }
            }
        }

        switch (name)
        {
            case "std.slice.sort":
            case "std.slice.sort_unstable":
                EmitSortVec(call, context);
                result = BloodType.Unit;
                return true;
            case "std.slice.sort_unstable_by":
                EmitSortRangeBy(call, context);
                result = BloodType.Unit;
                return true;
            case "std.bytes.Bytes.into_str_lossy":
                RequireScalarArity(name, call.Arguments.Count, 1);
                var bytes = TypeSystem.FromClrType(typeof(Bytes));
                EmitConvert(EmitExpr(call.Arguments[0], bytes, context), bytes, context.IL);
                context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(typeof(Bytes).GetMethod(nameof(Bytes.into_str_lossy))!));
                result = BloodType.Str;
                return true;
            case "std.sync.next_unique_id":
                RequireScalarArity(name, call.Arguments.Count, 0);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.NextUniqueId))!));
                result = BloodType.U64;
                return true;
            case "std.hash.fnv1a":
            case "std.hash.fnv1a_from":
            {
                var isContinuation = name.EndsWith("_from", StringComparison.Ordinal);
                if (isContinuation)
                {
                    var startType = EmitExpr(call.Arguments[0], BloodType.U64, context);
                    EmitConvert(startType, BloodType.U64, context.IL);
                }

                var bytesType = EmitExpr(call.Arguments[isContinuation ? 1 : 0], null, context);
                if (bytesType.Kind == BloodTypeKind.Vec
                    && bytesType.Args[0].Kind == BloodTypeKind.U8)
                {
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(
                            isContinuation ? nameof(Helpers.Fnv1aFrom) : nameof(Helpers.Fnv1a),
                            isContinuation ? [typeof(ulong), typeof(List<byte>)] : [typeof(List<byte>)])!));
                }
                else if (IsByteSequenceType(bytesType))
                {
                    EmitConvert(bytesType, BloodType.Array(BloodType.U8), context.IL);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(
                            isContinuation ? nameof(Helpers.Fnv1aFrom) : nameof(Helpers.Fnv1a),
                            isContinuation ? [typeof(ulong), typeof(byte[])] : [typeof(byte[])])!));
                }
                else
                {
                    throw new InvalidOperationException("std.hash.fnv1a expects [u8] or Vec<u8>");
                }

                result = BloodType.U64;
                return true;
            }
            case "std.perf.heap_bytes":
            case "std.perf.heap_allocs":
            case "std.perf.steps":
            {
                var helper = name switch
                {
                    "std.perf.heap_bytes" => nameof(Helpers.HeapBytes),
                    "std.perf.heap_allocs" => nameof(Helpers.HeapAllocs),
                    _ => nameof(Helpers.PerfSteps),
                };
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(helper)!));
                result = BloodType.U64;
                return true;
            }
            case "std.test.assert_msg":
            {
                var condition = EmitExpr(call.Arguments[0], BloodType.Bool, context);
                EmitConvert(condition, BloodType.Bool, context.IL);
                EmitStringArgument(call.Arguments[1], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.Assert))!));
                result = BloodType.Unit;
                return true;
            }
            case "std.test.fail_msg":
            {
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.Fail))!));
                result = BloodType.Unit;
                return true;
            }
            case "std.text.decimal_len":
            {
                var valueType = EmitExpr(call.Arguments[0], BloodType.U64, context);
                EmitConvert(valueType, BloodType.U64, context.IL);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.DecimalLen))!));
                result = BloodType.U64;
                return true;
            }
            case "std.text.write_decimal":
            {
                EmitByteSliceArgument(call.Arguments[0], context);

                var positionType = EmitExpr(call.Arguments[1], BloodType.U64, context);
                EmitConvert(positionType, BloodType.U64, context.IL);
                var numberType = EmitExpr(call.Arguments[2], BloodType.U64, context);
                EmitConvert(numberType, BloodType.U64, context.IL);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.WriteDecimal))!));
                result = BloodType.U64;
                return true;
            }
            case "std.slice.copy_bytes":
            {
                EmitByteSliceArgument(call.Arguments[0], context);
                EmitByteSliceArgument(call.Arguments[1], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.CopyBytes), [typeof(ByteSlice), typeof(ByteSlice)])!));
                result = BloodType.U64;
                return true;
            }
            case "std.text.clear":
                RequireScalarArity(name, call.Arguments.Count, 1);
                EmitStringClear(call.Arguments[0], context);
                result = BloodType.Unit;
                return true;
            case "std.text.push_u64":
            {
                EmitStringMutation(call.Arguments[0], "push_u64", call.Arguments[1], context);
                result = BloodType.Unit;
                return true;
            }
            case "std.text.reserve":
            {
                EmitMutableStringBuilder(call.Arguments[0], context);
                var capacityType = EmitExpr(call.Arguments[1], BloodType.I32, context);
                EmitConvert(capacityType, BloodType.I32, context.IL);
                context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(
                    typeof(StringBuilder).GetMethod(nameof(StringBuilder.EnsureCapacity), [typeof(int)])!));
                context.IL.Emit(OpCodes.Pop);
                result = BloodType.Unit;
                return true;
            }
            case "std.num.min":
            case "std.num.max":
            case "std.num.clamp":
            {
                var boundType = ResolveBoundArgumentType(call, context, expected);
                foreach (var argument in call.Arguments)
                {
                    var actual = EmitExpr(argument, boundType, context);
                    EmitConvert(actual, boundType, context.IL);
                }

                var helper = name.EndsWith(".min", StringComparison.Ordinal) ? "Min"
                    : name.EndsWith(".max", StringComparison.Ordinal) ? "Max"
                    : "Clamp";
                EmitGenericHelper(helper, [boundType], context.IL);
                result = boundType;
                return true;
            }
            case "std.num.parse_u64":
            case "std.text.parse_u64":
                result = EmitBloodIntegerParse(call.Arguments[0], signed: false, context);
                return true;
            case "std.num.parse_i64":
            case "std.text.parse_i64":
                result = EmitBloodIntegerParse(call.Arguments[0], signed: true, context);
                return true;
            case "std.num.parse_f64":
                result = EmitBloodFloatParse(call.Arguments[0], BloodType.F64, context);
                return true;
            case "std.num.parse_f32":
                result = EmitBloodFloatParse(call.Arguments[0], BloodType.F32, context);
                return true;
            case "std.text.join":
            {
                EmitStringArgument(call.Arguments[1], context);
                var values = EmitExpr(call.Arguments[0], BloodType.Vec(BloodType.Str), context);
                EmitConvert(values, BloodType.Vec(BloodType.Str), context.IL);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(string).GetMethod(
                    nameof(string.Join),
                    [typeof(string), typeof(IEnumerable<string>)])!));
                result = BloodType.Str;
                return true;
            }
            case "std.text.concat":
                EmitStringArgument(call.Arguments[0], context);
                EmitStringArgument(call.Arguments[1], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(string).GetMethod(
                    nameof(string.Concat),
                    [typeof(string), typeof(string)])!));
                result = BloodType.Str;
                return true;
            case "std.text.len":
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.Utf8Len))!));
                result = BloodType.U64;
                return true;
            case "std.text.byte":
            {
                EmitStringArgument(call.Arguments[0], context);
                var index = EmitExpr(call.Arguments[1], BloodType.U64, context);
                EmitConvert(index, BloodType.U64, context.IL);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.Utf8Byte))!));
                result = BloodType.U8;
                return true;
            }
            case "std.text.contains":
            case "std.text.starts_with":
            case "std.text.ends_with":
            {
                EmitStringArgument(call.Arguments[0], context);
                EmitStringArgument(call.Arguments[1], context);
                var helper = name.EndsWith(".contains", StringComparison.Ordinal) ? nameof(Helpers.StringContains)
                    : name.EndsWith(".starts_with", StringComparison.Ordinal) ? nameof(Helpers.StringStartsWith)
                    : nameof(Helpers.StringEndsWith);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(helper)!));
                result = BloodType.Bool;
                return true;
            }
            case "std.text.count":
                EmitStringArgument(call.Arguments[0], context);
                EmitStringArgument(call.Arguments[1], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.StringCount))!));
                result = BloodType.U64;
                return true;
            case "std.text.split":
                EmitStringArgument(call.Arguments[0], context);
                EmitStringArgument(call.Arguments[1], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.SplitString))!));
                result = BloodType.Vec(BloodType.Str);
                return true;
            case "std.text.repeat":
            {
                EmitStringArgument(call.Arguments[0], context);
                var count = EmitExpr(call.Arguments[1], BloodType.U64, context);
                EmitConvert(count, BloodType.U64, context.IL);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.StringRepeat))!));
                result = BloodType.Str;
                return true;
            }
            case "std.text.from_scalar":
            {
                var scalar = EmitExpr(call.Arguments[0], BloodType.U32, context);
                EmitConvert(scalar, BloodType.U32, context.IL);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.StringFromScalar))!));
                result = BloodType.Str;
                return true;
            }
            case "std.text.from_utf8_slice":
            case "std.text.from_utf8_lossy":
            {
                var inputType = EmitExpr(call.Arguments[0], null, context);
                if (name.EndsWith(".from_utf8_slice", StringComparison.Ordinal))
                {
                    EmitValidatedUtf8StringFromStack(inputType, context);
                }
                else
                {
                    var parameterType = Utf8InputParameterType(inputType);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.StringFromUtf8Lossy), [parameterType])!));
                }

                result = BloodType.Str;
                return true;
            }
            case "std.text.trim_start":
            case "std.text.trim_start_view":
            case "std.text.trim_end":
            case "std.text.trim_end_view":
            case "std.text.trim":
            case "std.text.trim_view":
            {
                EmitStringArgument(call.Arguments[0], context);
                if (name is "std.text.trim" or "std.text.trim_view")
                {
                    context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(
                        typeof(string).GetMethod(nameof(string.Trim), Type.EmptyTypes)!));
                }
                else
                {
                    var helper = name.StartsWith("std.text.trim_start", StringComparison.Ordinal)
                        ? nameof(Helpers.StringTrimStart)
                        : nameof(Helpers.StringTrimEnd);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(helper)!));
                }

                result = BloodType.Str;
                return true;
            }
            case "std.text.replace":
                EmitStringArgument(call.Arguments[0], context);
                EmitStringArgument(call.Arguments[1], context);
                EmitStringArgument(call.Arguments[2], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.StringReplace))!));
                result = BloodType.Str;
                return true;
            case "std.text.matches_at":
            {
                EmitStringArgument(call.Arguments[0], context);
                var at = EmitExpr(call.Arguments[1], BloodType.U64, context);
                EmitConvert(at, BloodType.U64, context.IL);
                EmitStringArgument(call.Arguments[2], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.StringMatchesAt))!));
                result = BloodType.Bool;
                return true;
            }
            case "std.text.is_ascii":
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.StringIsAscii))!));
                result = BloodType.Bool;
                return true;
            case "std.text.is_ascii_alpha":
            case "std.text.is_ascii_digit":
            {
                var argument = EmitExpr(call.Arguments[0], BloodType.U8, context);
                EmitConvert(argument, BloodType.U8, context.IL);
                var helper = name.EndsWith("alpha", StringComparison.Ordinal)
                    ? nameof(Helpers.IsAsciiAlpha)
                    : nameof(Helpers.IsAsciiDigit);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(helper)!));
                result = BloodType.Bool;
                return true;
            }
            case "std.text.char_count":
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.StringCharCount))!));
                result = BloodType.U64;
                return true;
            case "std.bytes.of_str":
                context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(System.Text.Encoding).GetProperty(
                    nameof(System.Text.Encoding.UTF8))!.GetMethod!));
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(typeof(System.Text.Encoding).GetMethod(
                    nameof(System.Text.Encoding.GetBytes),
                    [typeof(string)])!));
                context.IL.Emit(OpCodes.Newobj, _module.ImportReference(typeof(List<byte>).GetConstructor([typeof(IEnumerable<byte>)])!));
                result = BloodType.Vec(BloodType.U8);
                return true;
            case "std.bytes.find_byte":
            case "std.bytes.find_byte2":
            {
                EmitByteArrayArgument(call.Arguments[0], context);
                var start = EmitExpr(call.Arguments[1], BloodType.U64, context);
                EmitConvert(start, BloodType.U64, context.IL);
                var end = EmitExpr(call.Arguments[2], BloodType.U64, context);
                EmitConvert(end, BloodType.U64, context.IL);
                var first = EmitExpr(call.Arguments[3], BloodType.U8, context);
                EmitConvert(first, BloodType.U8, context.IL);
                if (name.EndsWith("find_byte2", StringComparison.Ordinal))
                {
                    var second = EmitExpr(call.Arguments[4], BloodType.U8, context);
                    EmitConvert(second, BloodType.U8, context.IL);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.FindByte2))!));
                }
                else
                {
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.FindByte))!));
                }

                result = BloodType.U64;
                return true;
            }
            case "std.bytes.eq_ignore_ascii_case":
            {
                EmitByteArrayArgument(call.Arguments[0], context);
                var start = EmitExpr(call.Arguments[1], BloodType.U64, context);
                EmitConvert(start, BloodType.U64, context.IL);
                var length = EmitExpr(call.Arguments[2], BloodType.U64, context);
                EmitConvert(length, BloodType.U64, context.IL);
                EmitStringArgument(call.Arguments[3], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.BytesEqualIgnoreAsciiCase))!));
                result = BloodType.Bool;
                return true;
            }
            case "std.bytes.eq":
            case "std.bytes.starts_with":
            case "std.bytes.ends_with":
            {
                EmitByteArrayArgument(call.Arguments[0], context);
                EmitByteArrayArgument(call.Arguments[1], context);
                var helper = name switch
                {
                    "std.bytes.eq" => nameof(Helpers.BytesEqual),
                    "std.bytes.starts_with" => nameof(Helpers.BytesStartsWith),
                    _ => nameof(Helpers.BytesEndsWith),
                };
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(helper, [typeof(byte[]), typeof(byte[])])!));
                result = BloodType.Bool;
                return true;
            }
            case "std.bytes.is_ascii":
                EmitByteArrayArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.BytesIsAscii))!));
                result = BloodType.Bool;
                return true;
            case "std.bytes.encode_utf8_at":
            {
                RequireScalarArity(name, call.Arguments.Count, 3);
                EmitByteSliceArgument(call.Arguments[0], context);
                var at = NewTemp(BloodType.U64, context);
                EmitScalarArgument(call.Arguments[1], BloodType.U64, context);
                context.IL.Emit(OpCodes.Dup);
                context.IL.Emit(OpCodes.Stloc, at);
                EmitScalarArgument(call.Arguments[2], BloodType.U32, context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.EncodeUtf8At))!));
                var success = Instruction.Create(OpCodes.Nop);
                context.IL.Emit(OpCodes.Dup);
                context.IL.Emit(OpCodes.Brtrue, success);
                context.IL.Emit(OpCodes.Pop);
                EmitThrowMalformed(at, context);
                context.IL.Append(success);
                result = BloodType.U64;
                return true;
            }
            case "std.bytes.validate_utf8":
            {
                EmitByteSliceArgument(call.Arguments[0], context);
                var errorAtLocal = NewTemp(BloodType.U64, context);
                context.IL.Emit(OpCodes.Ldloca, errorAtLocal);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(
                        nameof(Helpers.TryValidateUtf8),
                        [typeof(ByteSlice), typeof(ulong).MakeByRefType()])!));
                var success = Instruction.Create(OpCodes.Nop);
                context.IL.Emit(OpCodes.Brtrue, success);
                EmitThrowMalformed(errorAtLocal, context);
                context.IL.Append(success);
                result = BloodType.Unit;
                return true;
            }
            case "std.bytes.is_valid_utf8":
            {
                var inputType = EmitExpr(call.Arguments[0], null, context);
                var parameterType = Utf8InputParameterType(inputType);
                var errorAtLocal = NewTemp(BloodType.U64, context);
                context.IL.Emit(OpCodes.Ldloca, errorAtLocal);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(
                        nameof(Helpers.TryValidateUtf8),
                        [parameterType, typeof(ulong).MakeByRefType()])!));
                result = BloodType.Bool;
                return true;
            }
            case "std.bytes.to_str":
            {
                var inputType = EmitExpr(call.Arguments[0], null, context);
                EmitValidatedUtf8StringFromStack(inputType, context);
                result = BloodType.Str;
                return true;
            }
            case "std.bytes.count_byte":
            case "std.bytes.rfind_byte":
            {
                EmitByteArrayArgument(call.Arguments[0], context);
                var needle = EmitExpr(call.Arguments[1], BloodType.U8, context);
                EmitConvert(needle, BloodType.U8, context.IL);
                var helper = name.EndsWith("rfind_byte", StringComparison.Ordinal)
                    ? nameof(Helpers.RFindByte)
                    : nameof(Helpers.CountByte);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(helper, [typeof(byte[]), typeof(byte)])!));
                result = name.EndsWith("rfind_byte", StringComparison.Ordinal)
                    ? new BloodType(BloodTypeKind.Option, "Option", [BloodType.U64], BloodType.U64)
                    : BloodType.U64;
                return true;
            }
            case "std.bytes.common_prefix_len":
            case "std.bytes.cmp":
            {
                EmitByteArrayArgument(call.Arguments[0], context);
                EmitByteArrayArgument(call.Arguments[1], context);
                var compare = name.EndsWith(".cmp", StringComparison.Ordinal);
                var helper = compare ? nameof(Helpers.CompareBytes) : nameof(Helpers.CommonPrefixLen);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(helper, [typeof(byte[]), typeof(byte[])])!));
                result = compare
                    ? TypeSystem.FromClrType(typeof(Ordering))
                    : BloodType.U64;
                return true;
            }
            case "std.bytes.find":
            {
                EmitByteArrayArgument(call.Arguments[0], context);
                var start = EmitExpr(call.Arguments[1], BloodType.U64, context);
                EmitConvert(start, BloodType.U64, context.IL);
                var end = EmitExpr(call.Arguments[2], BloodType.U64, context);
                EmitConvert(end, BloodType.U64, context.IL);
                EmitByteArrayArgument(call.Arguments[3], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.FindBytes))!));
                result = BloodType.U64;
                return true;
            }
            case "std.bytes.parse_u64":
            case "std.bytes.parse_i64":
            {
                var signed = name.EndsWith("parse_i64", StringComparison.Ordinal);
                var resultType = signed ? BloodType.I64 : BloodType.U64;
                EmitByteArrayArgument(call.Arguments[0], context);
                var radix = EmitExpr(call.Arguments[1], BloodType.U8, context);
                EmitConvert(radix, BloodType.U8, context.IL);
                EmitMutableValueAddress(call.Arguments[2], BloodType.U64, context);
                var valueLocal = NewTemp(resultType, context);
                var statusLocal = NewTemp(BloodType.I32, context);
                var errorAtLocal = NewTemp(BloodType.U64, context);
                context.IL.Emit(OpCodes.Ldloca, statusLocal);
                context.IL.Emit(OpCodes.Ldloca, errorAtLocal);
                var helper = signed ? nameof(Helpers.ParseI64Bytes) : nameof(Helpers.ParseU64Bytes);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(helper)!));
                context.IL.Emit(OpCodes.Stloc, valueLocal);
                var overflowTarget = Instruction.Create(OpCodes.Nop);
                var successTarget = Instruction.Create(OpCodes.Nop);
                context.IL.Emit(OpCodes.Ldloc, statusLocal);
                context.IL.Emit(OpCodes.Ldc_I4_2);
                context.IL.Emit(OpCodes.Beq, overflowTarget);
                context.IL.Emit(OpCodes.Ldloc, statusLocal);
                context.IL.Emit(OpCodes.Brfalse, successTarget);
                EmitThrowMalformed(errorAtLocal, context);
                context.IL.Append(overflowTarget);
                EmitThrowOverflow(context);
                context.IL.Append(successTarget);
                context.IL.Emit(OpCodes.Ldloc, valueLocal);
                result = resultType;
                return true;
            }
            case "std.num.parse_i64_bytes":
            case "std.num.parse_f64_bytes":
            {
                var floating = name.EndsWith("parse_f64_bytes", StringComparison.Ordinal);
                var resultType = floating ? BloodType.F64 : BloodType.I64;
                EmitByteArrayArgument(call.Arguments[0], context);
                var valueLocal = NewTemp(resultType, context);
                var statusLocal = NewTemp(BloodType.I32, context);
                var errorAtLocal = NewTemp(BloodType.U64, context);
                context.IL.Emit(OpCodes.Ldloca, statusLocal);
                context.IL.Emit(OpCodes.Ldloca, errorAtLocal);
                var helper = floating ? nameof(Helpers.ParseF64Whole) : nameof(Helpers.ParseI64Whole);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(helper)!));
                context.IL.Emit(OpCodes.Stloc, valueLocal);
                var overflowTarget = Instruction.Create(OpCodes.Nop);
                var successTarget = Instruction.Create(OpCodes.Nop);
                context.IL.Emit(OpCodes.Ldloc, statusLocal);
                context.IL.Emit(OpCodes.Ldc_I4_2);
                context.IL.Emit(OpCodes.Beq, overflowTarget);
                context.IL.Emit(OpCodes.Ldloc, statusLocal);
                context.IL.Emit(OpCodes.Brfalse, successTarget);
                EmitThrowMalformed(errorAtLocal, context);
                context.IL.Append(overflowTarget);
                EmitThrowOverflow(context);
                context.IL.Append(successTarget);
                context.IL.Emit(OpCodes.Ldloc, valueLocal);
                result = resultType;
                return true;
            }
            case "std.bytes.find_stop_nibble":
            case "std.bytes.find_stop_nibble_not":
            case "std.bytes.find_stop_nibble_or2":
            {
                EmitByteArrayArgument(call.Arguments[0], context);
                var start = EmitExpr(call.Arguments[1], BloodType.U64, context);
                EmitConvert(start, BloodType.U64, context.IL);
                var end = EmitExpr(call.Arguments[2], BloodType.U64, context);
                EmitConvert(end, BloodType.U64, context.IL);
                EmitByteArrayArgument(call.Arguments[3], context);
                EmitByteArrayArgument(call.Arguments[4], context);
                var helper = name switch
                {
                    "std.bytes.find_stop_nibble" => nameof(Helpers.FindStopNibble),
                    "std.bytes.find_stop_nibble_not" => nameof(Helpers.FindStopNibbleNot),
                    _ => nameof(Helpers.FindStopNibbleOr2),
                };
                if (name.EndsWith("find_stop_nibble_or2", StringComparison.Ordinal))
                {
                    var first = EmitExpr(call.Arguments[5], BloodType.U8, context);
                    EmitConvert(first, BloodType.U8, context.IL);
                    var second = EmitExpr(call.Arguments[6], BloodType.U8, context);
                    EmitConvert(second, BloodType.U8, context.IL);
                }

                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(helper)!));
                result = BloodType.U64;
                return true;
            }
            case "std.bytes.load_u16_le":
            case "std.bytes.load_u16_be":
            case "std.bytes.load_u24_le":
            case "std.bytes.load_u24_be":
            case "std.bytes.load_u32_le":
            case "std.bytes.load_u32_be":
            case "std.bytes.load_u64_be":
            case "std.bytes.load_i16_le":
            case "std.bytes.load_i16_be":
            case "std.bytes.load_i32_le":
            case "std.bytes.load_i64_le":
            case "std.bytes.load_u64_le":
            {
                EmitByteSliceArgument(call.Arguments[0], context);
                var at = EmitExpr(call.Arguments[1], BloodType.U64, context);
                EmitConvert(at, BloodType.U64, context.IL);
                var helper = name switch
                {
                    "std.bytes.load_u16_le" => nameof(Helpers.LoadU16Le),
                    "std.bytes.load_u16_be" => nameof(Helpers.LoadU16Be),
                    "std.bytes.load_u24_le" => nameof(Helpers.LoadU24Le),
                    "std.bytes.load_u24_be" => nameof(Helpers.LoadU24Be),
                    "std.bytes.load_u32_le" => nameof(Helpers.LoadU32Le),
                    "std.bytes.load_u32_be" => nameof(Helpers.LoadU32Be),
                    "std.bytes.load_u64_be" => nameof(Helpers.LoadU64Be),
                    "std.bytes.load_u64_le" => nameof(Helpers.LoadU64Le),
                    "std.bytes.load_i16_le" => nameof(Helpers.LoadI16Le),
                    "std.bytes.load_i16_be" => nameof(Helpers.LoadI16Be),
                    "std.bytes.load_i32_le" => nameof(Helpers.LoadI32Le),
                    _ => nameof(Helpers.LoadI64Le),
                };
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(helper, [typeof(ByteSlice), typeof(ulong)])!));
                TryInferBuiltinFunction(name, call, context, out result);
                return true;
            }
            case "std.bytes.store_u16_le":
            case "std.bytes.store_u16_le_slice":
            case "std.bytes.store_u16_be_slice":
            case "std.bytes.store_u32_le":
            case "std.bytes.store_u32_le_slice":
            case "std.bytes.store_u32_be_slice":
            case "std.bytes.store_u64_le":
            case "std.bytes.store_u64_le_slice":
            case "std.bytes.store_u64_be_slice":
                EmitByteStore(name, call, context);
                result = BloodType.Unit;
                return true;
            case "std.sys.Stdio.write_out":
            {
                var argType = InferExpr(call.Arguments[0], context);
                if (argType.Kind == BloodTypeKind.Str)
                {
                    EmitStringArgument(call.Arguments[0], context);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.WriteOut))!));
                }
                else if (argType.Kind == BloodTypeKind.Vec && argType.Args[0].Kind == BloodTypeKind.U8)
                {
                    var actual = EmitExpr(call.Arguments[0], argType, context);
                    EmitConvert(actual, argType, context.IL);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.WriteOutBytes))!));
                }
                else if (IsByteSequenceType(argType))
                {
                    EmitByteArrayArgument(call.Arguments[0], context);
                    context.IL.Emit(OpCodes.Newobj, _module.ImportReference(
                        typeof(List<byte>).GetConstructor([typeof(byte[])])!));
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.WriteOutBytes))!));
                }
                else
                {
                    throw new InvalidOperationException("std.sys.Stdio.write_out expects str or [u8]");
                }

                result = BloodType.Unit;
                return true;
            }
            case "std.sys.Stdio.eprintln":
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.Eprintln))!));
                result = BloodType.Unit;
                return true;
            case "std.os.args":
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.Args))!));
                result = BloodType.Vec(BloodType.Str);
                return true;
            case "std.text.show":
            {
                var valueType = EmitExpr(call.Arguments[0], null, context);
                if (IsValueType(valueType))
                {
                    context.IL.Emit(OpCodes.Box, TypeRef(valueType));
                }

                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.ToStr))!));
                result = BloodType.Str;
                return true;
            }
            case "std.sys.Fs.read_text":
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.ReadText))!));
                result = BloodType.Str;
                return true;
            case "std.sys.Fs.read":
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.ReadBytes))!));
                result = BloodType.Vec(BloodType.U8);
                return true;
            case "std.sys.Fs.write":
            case "std.sys.Fs.write_atomic":
            {
                EmitStringArgument(call.Arguments[0], context);
                var dataType = EmitExpr(call.Arguments[1], null, context);
                if (dataType.ClrType == typeof(ByteSlice))
                {
                    EmitConvert(dataType, BloodType.Array(BloodType.U8), context.IL);
                }
                var parameterType = dataType.Kind == BloodTypeKind.Vec ? typeof(List<byte>) : typeof(byte[]);
                var write = typeof(Helpers).GetMethod(nameof(Helpers.WriteBytes), [typeof(string), parameterType])
                    ?? throw new InvalidOperationException("std.sys.Fs.write expects Vec<u8> or [u8]");
                context.IL.Emit(OpCodes.Call, _module.ImportReference(write));
                result = BloodType.Unit;
                return true;
            }
            case "std.sys.Fs.read_into":
            {
                var targetType = EmitExpr(call.Arguments[1], null, context);
                EmitConvert(targetType, TypeSystem.FromClrType(typeof(Bytes)), context.IL);
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.ReadBytesInto))!));
                result = BloodType.Unit;
                return true;
            }
            case "std.sys.Fs.make_dir_all":
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.MakeDirAll))!));
                result = BloodType.Unit;
                return true;
            case "std.sys.Fs.create_dir":
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.CreateDir))!));
                result = BloodType.Unit;
                return true;
            case "std.sys.Fs.remove":
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.RemovePath))!));
                result = BloodType.Unit;
                return true;
            case "std.sys.Fs.rename":
                EmitStringArgument(call.Arguments[0], context);
                EmitStringArgument(call.Arguments[1], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.RenamePath))!));
                result = BloodType.Unit;
                return true;
            case "std.sys.Fs.copy_file":
                EmitStringArgument(call.Arguments[0], context);
                EmitStringArgument(call.Arguments[1], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.CopyFile))!));
                result = BloodType.U64;
                return true;
            case "std.sys.Fs.write_text":
                EmitStringArgument(call.Arguments[0], context);
                EmitStringArgument(call.Arguments[1], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.WriteText))!));
                result = BloodType.Unit;
                return true;
            case "std.sys.Fs.exists":
                EmitStringArgument(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(Helpers).GetMethod(nameof(Helpers.Exists))!));
                result = BloodType.Bool;
                return true;
            case "dbg":
            case "print":
                EmitStringValue(call.Arguments[0], context);
                context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Console).GetMethod(nameof(Console.Error.WriteLine), [typeof(string)])!));
                result = BloodType.Unit;
                return true;
            default:
                return false;
        }
    }

    private void EmitStringArgument(Expr expr, MethodContext context)
    {
        var type = EmitExpr(expr, BloodType.Str, context);
        EmitConvert(type, BloodType.Str, context.IL);
    }

    private BloodType EmitBloodIntegerParse(Expr argument, bool signed, MethodContext context)
    {
        EmitStringArgument(argument, context);
        var type = signed ? BloodType.I64 : BloodType.U64;
        var valueLocal = NewTemp(type, context);
        var atLocal = NewTemp(BloodType.U64, context);
        var statusLocal = NewTemp(BloodType.I32, context);
        context.IL.Emit(OpCodes.Ldloca, valueLocal);
        context.IL.Emit(OpCodes.Ldloca, atLocal);
        var method = signed ? nameof(Helpers.TryParseI64) : nameof(Helpers.TryParseU64);
        context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(method)!));
        context.IL.Emit(OpCodes.Stloc, statusLocal);

        var overflow = Instruction.Create(OpCodes.Nop);
        var success = Instruction.Create(OpCodes.Nop);
        context.IL.Emit(OpCodes.Ldloc, statusLocal);
        context.IL.Emit(OpCodes.Brfalse, success);
        context.IL.Emit(OpCodes.Ldloc, statusLocal);
        context.IL.Emit(OpCodes.Ldc_I4_2);
        context.IL.Emit(OpCodes.Ceq);
        context.IL.Emit(OpCodes.Brtrue, overflow);
        EmitThrowMalformed(atLocal, context);
        context.IL.Append(overflow);
        EmitThrowOverflow(context);
        context.IL.Append(success);
        context.IL.Emit(OpCodes.Ldloc, valueLocal);
        return type;
    }

    private BloodType EmitBloodFloatParse(Expr argument, BloodType type, MethodContext context)
    {
        EmitStringArgument(argument, context);
        var valueLocal = NewTemp(type, context);
        context.IL.Emit(OpCodes.Ldloca, valueLocal);
        var method = type.Kind == BloodTypeKind.F32 ? nameof(Helpers.TryParseF32) : nameof(Helpers.TryParseF64);
        context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(method)!));
        var success = Instruction.Create(OpCodes.Nop);
        context.IL.Emit(OpCodes.Brtrue, success);
        var atLocal = NewTemp(BloodType.U64, context);
        context.IL.Emit(OpCodes.Ldc_I4_0);
        context.IL.Emit(OpCodes.Conv_U8);
        context.IL.Emit(OpCodes.Stloc, atLocal);
        EmitThrowMalformed(atLocal, context);
        context.IL.Append(success);
        context.IL.Emit(OpCodes.Ldloc, valueLocal);
        return type;
    }

    private void EmitThrowMalformed(VariableDefinition atLocal, MethodContext context)
    {
        var malformed = _types["std.Malformed"];
        context.IL.Emit(OpCodes.Newobj, malformed.Constructor!);
        context.IL.Emit(OpCodes.Dup);
        context.IL.Emit(OpCodes.Ldloc, atLocal);
        context.IL.Emit(OpCodes.Stfld, malformed.Fields["at"].Definition);
        context.IL.Emit(OpCodes.Newobj, _module.ImportReference(
            typeof(BloodException).GetConstructor([typeof(object)])!));
        context.IL.Emit(OpCodes.Throw);
    }

    private void EmitThrowOverflow(MethodContext context)
    {
        var overflow = _types["std.Overflow"];
        context.IL.Emit(OpCodes.Newobj, overflow.Constructor!);
        context.IL.Emit(OpCodes.Newobj, _module.ImportReference(
            typeof(BloodException).GetConstructor([typeof(object)])!));
        context.IL.Emit(OpCodes.Throw);
    }

    private static Type Utf8InputParameterType(BloodType inputType) =>
        inputType.Kind == BloodTypeKind.Vec
            ? typeof(List<byte>)
            : inputType.ClrType == typeof(ByteSlice) ? typeof(ByteSlice) : typeof(byte[]);

    private static BloodType MakeListSliceType(BloodType element) =>
        TypeSystem.FromClrType(typeof(ListSlice<>).MakeGenericType(element.ClrType ?? typeof(object)))
            with { Arguments = [element] };

    private void EmitValidatedUtf8StringFromStack(BloodType inputType, MethodContext context)
    {
        var parameterType = Utf8InputParameterType(inputType);
        var inputLocal = NewTemp(inputType, context);
        context.IL.Emit(OpCodes.Stloc, inputLocal);
        var errorAtLocal = NewTemp(BloodType.U64, context);
        context.IL.Emit(OpCodes.Ldloc, inputLocal);
        context.IL.Emit(OpCodes.Ldloca, errorAtLocal);
        context.IL.Emit(OpCodes.Call, _module.ImportReference(
            typeof(Helpers).GetMethod(
                nameof(Helpers.TryValidateUtf8),
                [parameterType, typeof(ulong).MakeByRefType()])!));
        var success = Instruction.Create(OpCodes.Nop);
        context.IL.Emit(OpCodes.Brtrue, success);
        EmitThrowMalformed(errorAtLocal, context);
        context.IL.Append(success);
        context.IL.Emit(OpCodes.Ldloc, inputLocal);
        context.IL.Emit(OpCodes.Call, _module.ImportReference(
            typeof(Helpers).GetMethod(nameof(Helpers.StringFromUtf8), [parameterType])!));
    }

    private void EmitByteSliceArgument(Expr expr, MethodContext context)
    {
        var target = TypeSystem.FromClrType(typeof(ByteSlice));
        var actual = EmitExpr(expr, target, context);
        EmitConvert(actual, target, context.IL);
    }

    private void EmitByteArrayArgument(Expr expr, MethodContext context)
    {
        var expected = BloodType.Array(BloodType.U8);
        var type = EmitExpr(expr, null, context);
        if (type.ClrType == typeof(ByteSlice))
        {
            context.IL.Emit(OpCodes.Call, _module.ImportReference(
                typeof(Helpers).GetMethod(nameof(Helpers.ByteSliceToArray))!));
            return;
        }

        EmitConvert(type, expected, context.IL);
    }

    private void EmitByteStore(string name, CallExpr call, MethodContext context)
    {
        var bits = name.Contains("u16", StringComparison.Ordinal) ? 16
            : name.Contains("u32", StringComparison.Ordinal) ? 32
            : 64;
        var endian = name.Contains("_be_", StringComparison.Ordinal) ? "Be" : "Le";
        var valueType = bits switch
        {
            16 => BloodType.U16,
            32 => BloodType.U32,
            _ => BloodType.U64,
        };
        var valueClrType = bits switch
        {
            16 => typeof(ushort),
            32 => typeof(uint),
            _ => typeof(ulong),
        };
        var receiverType = InferExpr(call.Arguments[0], context);
        var useSlice = receiverType.ClrType == typeof(ByteSlice);
        var useList = !useSlice && (receiverType.Kind == BloodTypeKind.Vec
            || name is "std.bytes.store_u16_le" or "std.bytes.store_u32_le" or "std.bytes.store_u64_le");
        if (useSlice)
        {
            var actual = EmitExpr(call.Arguments[0], receiverType, context);
            EmitConvert(actual, receiverType, context.IL);
        }
        else if (useList)
        {
            var actual = EmitExpr(call.Arguments[0], BloodType.Vec(BloodType.U8), context);
            EmitConvert(actual, BloodType.Vec(BloodType.U8), context.IL);
        }
        else
        {
            EmitByteArrayArgument(call.Arguments[0], context);
        }

        var at = EmitExpr(call.Arguments[1], BloodType.U64, context);
        EmitConvert(at, BloodType.U64, context.IL);
        var value = EmitExpr(call.Arguments[2], valueType, context);
        EmitConvert(value, valueType, context.IL);
        var targetType = useSlice ? typeof(ByteSlice) : useList ? typeof(List<byte>) : typeof(byte[]);
        var helper = $"StoreU{bits}{endian}";
        context.IL.Emit(OpCodes.Call, _module.ImportReference(
            typeof(Helpers).GetMethod(helper, [targetType, typeof(ulong), valueClrType])!));
    }

    private bool TryInferBuiltinMethod(
        BloodType receiverType,
        string methodName,
        CallExpr call,
        MethodContext context,
        out BloodType result)
    {
        result = BloodType.Unit;
        if (TryInferSaturatingMethod(receiverType, methodName, call, out result))
        {
            return true;
        }

        if (TryIntegerUnary(methodName, receiverType, out _, out _))
        {
            RequireScalarArity(methodName, call.Arguments.Count, 0);
            result = receiverType;
            return true;
        }

        if (methodName == "clone"
            && receiverType.Kind is BloodTypeKind.User or BloodTypeKind.Vec or BloodTypeKind.Array
                or BloodTypeKind.Option or BloodTypeKind.Result)
        {
            if (call.Arguments.Count != 0)
            {
                throw new InvalidOperationException("`clone` takes no arguments");
            }

            result = receiverType;
            return true;
        }

        if (receiverType.ClrType == typeof(Bytes) && methodName is "to_str" or "into_str")
        {
            if (call.Arguments.Count != 0)
            {
                throw new InvalidOperationException($"`{methodName}` takes no arguments");
            }

            result = BloodType.Str;
            return true;
        }

        if (receiverType.Kind == BloodTypeKind.Str)
        {
            switch (methodName)
            {
                case "len":
                case "to_u64":
                case "to_i64":
                    result = methodName == "len" ? BloodType.U64 : BloodType.I64;
                    return true;
                case "find_byte_in":
                    result = BloodType.U64;
                    return true;
                case "byte":
                    result = BloodType.U8;
                    return true;
                case "next_word":
                    result = MakeTupleType([BloodType.U64, BloodType.U64]);
                    return true;
                case "is_empty":
                case "contains":
                case "starts_with":
                case "ends_with":
                case "eq_ignore_ascii_case":
                    result = BloodType.Bool;
                    return true;
                case "trim":
                case "trim_view":
                case "replace":
                case "concat":
                case "to_str":
                case "clone":
                    result = BloodType.Str;
                    return true;
                case "split":
                    result = BloodType.Vec(BloodType.Str);
                    return true;
                case "clear":
                case "push":
                case "push_byte":
                case "push_u64":
                    result = BloodType.Unit;
                    return true;
            }
        }

        if (receiverType.Kind == BloodTypeKind.Vec)
        {
            var element = receiverType.Args[0];
            if (element.Kind == BloodTypeKind.U8 && methodName is "to_str" or "into_str" or "into_str_lossy")
            {
                if (call.Arguments.Count != 0)
                {
                    throw new InvalidOperationException($"`{methodName}` takes no arguments");
                }

                result = BloodType.Str;
                return true;
            }

            switch (methodName)
            {
                case "len":
                    result = BloodType.U64;
                    return true;
                case "cap":
                    result = BloodType.U64;
                    return true;
                case "is_empty":
                case "contains":
                    result = BloodType.Bool;
                    return true;
                case "push":
                case "push_byte":
                case "push_u64":
                case "push_u16_le":
                case "push_u16_be":
                case "push_u24_le":
                case "push_u24_be":
                case "push_u32_le":
                case "push_u32_be":
                case "push_u64_le":
                case "push_u64_be":
                case "push_bytes":
                case "push_str":
                case "clear":
                case "reserve":
                case "reserve_u8":
                case "truncate":
                case "consume":
                case "copy_within":
                case "resize":
                case "resize_u8":
                case "set":
                    result = BloodType.Unit;
                    return true;
                case "push_hex_decoded":
                    result = BloodType.U64;
                    return true;
                case "pop":
                    result = element;
                    return true;
                case "try_pop":
                    result = new BloodType(BloodTypeKind.Option, "Option", [element], element);
                    return true;
                case "get":
                    result = element;
                    return true;
                case "get_cloned":
                case "get_view":
                    result = new BloodType(BloodTypeKind.Option, "Option", [element], element);
                    return true;
                case "slice":
                    result = receiverType;
                    return true;
                case "slice_u8_mut" when element.Kind == BloodTypeKind.U8:
                case "slice_u8" when element.Kind == BloodTypeKind.U8:
                case "slice_mut":
                    result = element.Kind == BloodTypeKind.U8
                        ? TypeSystem.FromClrType(typeof(ByteSlice))
                        : MakeListSliceType(element);
                    return true;
                case "view_range":
                    result = element.Kind == BloodTypeKind.U8
                        ? TypeSystem.FromClrType(typeof(ByteSlice))
                        : BloodType.Array(element);
                    return true;
                case "view_of_mut" when element.Kind == BloodTypeKind.U8:
                case "view_of":
                    result = element.Kind == BloodTypeKind.U8
                        ? TypeSystem.FromClrType(typeof(ByteSlice))
                        : BloodType.Array(element);
                    return true;
            }
        }

        if (receiverType.Kind == BloodTypeKind.Array && methodName == "len")
        {
            result = BloodType.U64;
            return true;
        }

        if (receiverType.ClrType == typeof(ByteSlice) && methodName == "len")
        {
            result = BloodType.U64;
            return true;
        }

        if (receiverType.Kind == BloodTypeKind.Option)
        {
            var element = receiverType.Args[0];
            switch (methodName)
            {
                case "is_some":
                case "is_none":
                    result = BloodType.Bool;
                    return true;
                case "unwrap":
                case "unwrap_or":
                    result = element;
                    return true;
            }
        }

        if (receiverType.Kind == BloodTypeKind.Result && methodName is "is_ok" or "is_err")
        {
            result = BloodType.Bool;
            return true;
        }

        if (receiverType.Kind == BloodTypeKind.Result && methodName is "ok" or "err")
        {
            var ok = methodName == "ok";
            var optionElement = receiverType.Args[ok ? 0 : 1];
            result = new BloodType(BloodTypeKind.Option, "Option", [optionElement], optionElement);
            return true;
        }

        if (receiverType.IsNumeric)
        {
            if (methodName == "cmp")
            {
                if (call.Arguments.Count != 1)
                {
                    throw new InvalidOperationException("`cmp` expects one argument");
                }

                result = TypeSystem.FromClrType(typeof(Ordering));
                return true;
            }

            if (receiverType.Kind is BloodTypeKind.F32 or BloodTypeKind.F64
                && TryInferScalarBuiltin(receiverType.Kind == BloodTypeKind.F32, methodName, out result))
            {
                return true;
            }

            if (methodName is "wrapping_add" or "wrapping_sub" or "wrapping_mul")
            {
                result = receiverType;
                return true;
            }

            if (methodName is "trailing_zeros" or "leading_zeros" or "count_ones")
            {
                result = receiverType;
                return true;
            }

            if (methodName is "to_u8" or "to_u16" or "to_u32" or "to_u64" or "to_i8" or "to_i16"
                or "to_i32" or "to_i64" or "to_f32" or "to_f64" or "to_str")
            {
                result = methodName switch
                {
                    "to_u8" => BloodType.U8,
                    "to_u16" => BloodType.U16,
                    "to_u32" => BloodType.U32,
                    "to_u64" => BloodType.U64,
                    "to_i8" => BloodType.I8,
                    "to_i16" => BloodType.I16,
                    "to_i32" => BloodType.I32,
                    "to_i64" => BloodType.I64,
                    "to_f32" => BloodType.F32,
                    "to_f64" => BloodType.F64,
                    _ => BloodType.Str,
                };
                return true;
            }
        }

        return false;
    }

    private bool TryEmitBuiltinMethod(
        BloodType receiverType,
        string methodName,
        CallExpr call,
        BloodType? expected,
        MethodContext context,
        out BloodType result)
    {
        if (TryEmitSaturatingMethod(receiverType, methodName, call, context, out result))
        {
            return true;
        }

        if (!TryInferBuiltinMethod(receiverType, methodName, call, context, out result))
        {
            return false;
        }

        if (TryIntegerUnary(methodName, receiverType, out _, out var integerMethod))
        {
            EmitIntegerUnary(call.Target, receiverType, integerMethod, context);
            return true;
        }

        if (methodName == "clone"
            && receiverType.Kind is BloodTypeKind.User or BloodTypeKind.Vec or BloodTypeKind.Array
                or BloodTypeKind.Option or BloodTypeKind.Result)
        {
            var actual = EmitExpr(call.Target, receiverType, context);
            EmitConvert(actual, receiverType, context.IL);
            EmitGenericHelper("Clone", [receiverType], context.IL);
            return true;
        }

        if (receiverType.ClrType == typeof(Bytes) && methodName is "to_str" or "into_str")
        {
            var actual = EmitExpr(call.Target, receiverType, context);
            EmitConvert(actual, receiverType, context.IL);
            var bridge = methodName == "into_str"
                ? typeof(Bytes).GetMethod(nameof(Bytes.into_vec))!
                : typeof(Bytes).GetMethod(nameof(Bytes.view_of))!;
            context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(bridge));
            EmitValidatedUtf8StringFromStack(
                methodName == "into_str" ? BloodType.Vec(BloodType.U8) : BloodType.Array(BloodType.U8),
                context);
            return true;
        }

        if (receiverType.Kind == BloodTypeKind.Str)
        {
            if (methodName == "clear")
            {
                RequireScalarArity(methodName, call.Arguments.Count, 0);
                EmitStringClear(call.Target, context);
                return true;
            }

            if (methodName is "push" or "push_byte" or "push_u64")
            {
                RequireScalarArity(methodName, call.Arguments.Count, 1);
                EmitStringMutation(call.Target, methodName, call.Arguments[0], context);
                return true;
            }

            EmitStringReceiver(call.Target, context);
            switch (methodName)
            {
                case "len":
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.Utf8Len))!));
                    return true;
                case "next_word":
                {
                    var at = EmitExpr(call.Arguments[0], BloodType.U64, context);
                    EmitConvert(at, BloodType.U64, context.IL);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.NextWord))!));
                    return true;
                }
                case "byte":
                {
                    var index = EmitExpr(call.Arguments[0], BloodType.U64, context);
                    EmitConvert(index, BloodType.U64, context.IL);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.Utf8Byte))!));
                    return true;
                }
                case "find_byte_in":
                {
                    var start = EmitExpr(call.Arguments[0], BloodType.U64, context);
                    EmitConvert(start, BloodType.U64, context.IL);
                    var end = EmitExpr(call.Arguments[1], BloodType.U64, context);
                    EmitConvert(end, BloodType.U64, context.IL);
                    var needle = EmitExpr(call.Arguments[2], BloodType.U8, context);
                    EmitConvert(needle, BloodType.U8, context.IL);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.FindByteIn))!));
                    return true;
                }
                case "is_empty":
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(string).GetMethod(nameof(string.IsNullOrEmpty), [typeof(string)])!));
                    return true;
                case "trim":
                case "trim_view":
                    context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(typeof(string).GetMethod(nameof(string.Trim), Type.EmptyTypes)!));
                    return true;
                case "eq_ignore_ascii_case":
                    EmitStringArgument(call.Arguments[0], context);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.StringEqIgnoreAsciiCase))!));
                    return true;
                case "contains":
                    EmitStringArgument(call.Arguments[0], context);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.StringContains))!));
                    return true;
                case "starts_with":
                    EmitStringArgument(call.Arguments[0], context);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.StringStartsWith))!));
                    return true;
                case "ends_with":
                    EmitStringArgument(call.Arguments[0], context);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.StringEndsWith))!));
                    return true;
                case "replace":
                    EmitStringArgument(call.Arguments[0], context);
                    EmitStringArgument(call.Arguments[1], context);
                    context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(typeof(string).GetMethod(nameof(string.Replace), [typeof(string), typeof(string)])!));
                    return true;
                case "concat":
                    EmitStringArgument(call.Arguments[0], context);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string)])!));
                    return true;
                case "split":
                    EmitStringArgument(call.Arguments[0], context);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.SplitString))!));
                    return true;
                case "to_str":
                case "clone":
                    return true;
                default:
                    EmitNumericStringCast(methodName, context.IL);
                    return true;
            }
        }

        if (receiverType.Kind == BloodTypeKind.Vec)
        {
            var element = receiverType.Args[0];
            EmitExpr(call.Target, null, context);
            switch (methodName)
            {
                case "to_str":
                case "into_str":
                    if (element.Kind != BloodTypeKind.U8)
                    {
                        throw new InvalidOperationException($"Vec.{methodName} requires Vec<u8>");
                    }

                    EmitValidatedUtf8StringFromStack(receiverType, context);
                    return true;
                case "into_str_lossy":
                    if (element.Kind != BloodTypeKind.U8)
                    {
                        throw new InvalidOperationException("Vec.into_str_lossy requires Vec<u8>");
                    }

                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.StringFromUtf8Lossy), [typeof(List<byte>)])!));
                    return true;
                case "len":
                    context.IL.Emit(OpCodes.Callvirt, ListMethodRef(element, "get_Count", BloodType.I32));
                    context.IL.Emit(OpCodes.Conv_U8);
                    return true;
                case "cap":
                    context.IL.Emit(OpCodes.Callvirt, ListMethodRef(element, "get_Capacity", BloodType.I32));
                    context.IL.Emit(OpCodes.Conv_U8);
                    return true;
                case "is_empty":
                    context.IL.Emit(OpCodes.Callvirt, ListMethodRef(element, "get_Count", BloodType.I32));
                    context.IL.Emit(OpCodes.Ldc_I4_0);
                    context.IL.Emit(OpCodes.Ceq);
                    return true;
                case "push":
                case "push_byte":
                case "push_u64":
                {
                    var actual = EmitExpr(call.Arguments[0], element, context);
                    EmitConvert(actual, element, context.IL);
                    EmitGenericHelper(nameof(Helpers.Push), [element], context.IL);
                    return true;
                }
                case "push_u16_le":
                case "push_u16_be":
                case "push_u24_le":
                case "push_u24_be":
                case "push_u32_le":
                case "push_u32_be":
                case "push_u64_le":
                case "push_u64_be":
                {
                    if (element.Kind != BloodTypeKind.U8)
                    {
                        throw new InvalidOperationException($"Vec.{methodName} requires Vec<u8>");
                    }

                    var valueType = methodName.Contains("u16", StringComparison.Ordinal)
                        ? BloodType.U16
                        : methodName.Contains("u24", StringComparison.Ordinal)
                            || methodName.Contains("u32", StringComparison.Ordinal) ? BloodType.U32 : BloodType.U64;
                    var actual = EmitExpr(call.Arguments[0], valueType, context);
                    EmitConvert(actual, valueType, context.IL);
                    var helper = methodName switch
                    {
                        "push_u16_le" => nameof(Helpers.PushU16Le),
                        "push_u16_be" => nameof(Helpers.PushU16Be),
                        "push_u24_le" => nameof(Helpers.PushU24Le),
                        "push_u24_be" => nameof(Helpers.PushU24Be),
                        "push_u32_le" => nameof(Helpers.PushU32Le),
                        "push_u32_be" => nameof(Helpers.PushU32Be),
                        "push_u64_le" => nameof(Helpers.PushU64Le),
                        _ => nameof(Helpers.PushU64Be),
                    };
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(helper, [typeof(List<byte>), valueType.ClrType!])!));
                    return true;
                }
                case "set":
                {
                    var index = EmitExpr(call.Arguments[0], BloodType.I32, context);
                    EmitConvert(index, BloodType.I32, context.IL);
                    var actual = EmitExpr(call.Arguments[1], element, context);
                    EmitConvert(actual, element, context.IL);
                    context.IL.Emit(OpCodes.Callvirt, ListMethodRef(
                        element, "set_Item", BloodType.Unit, BloodType.I32, element));
                    return true;
                }
                case "push_bytes":
                {
                    if (element.Kind != BloodTypeKind.U8)
                    {
                        throw new InvalidOperationException("Vec.push_bytes requires Vec<u8>");
                    }

                    var argumentType = InferExpr(call.Arguments[0], context, BloodType.Vec(BloodType.U8));
                    if (argumentType.Kind == BloodTypeKind.Vec)
                    {
                        var actual = EmitExpr(call.Arguments[0], argumentType, context);
                        EmitConvert(actual, argumentType, context.IL);
                        context.IL.Emit(OpCodes.Call, _module.ImportReference(
                            typeof(Helpers).GetMethod(nameof(Helpers.PushBytes), [typeof(List<byte>), typeof(List<byte>)])!));
                    }
                    else
                    {
                        EmitByteArrayArgument(call.Arguments[0], context);
                        context.IL.Emit(OpCodes.Call, _module.ImportReference(
                            typeof(Helpers).GetMethod(nameof(Helpers.PushBytes), [typeof(List<byte>), typeof(byte[])])!));
                    }

                    return true;
                }
                case "push_hex_decoded":
                {
                    if (element.Kind != BloodTypeKind.U8)
                    {
                        throw new InvalidOperationException("Vec.push_hex_decoded requires Vec<u8>");
                    }

                    var textType = EmitExpr(call.Arguments[0], BloodType.Str, context);
                    EmitConvert(textType, BloodType.Str, context.IL);
                    var errorAtLocal = NewTemp(BloodType.U64, context);
                    context.IL.Emit(OpCodes.Ldloca, errorAtLocal);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Enc).GetMethod(nameof(Enc.PushHexDecoded))!));
                    var countLocal = NewTemp(BloodType.I64, context);
                    context.IL.Emit(OpCodes.Stloc, countLocal);
                    var success = Instruction.Create(OpCodes.Nop);
                    context.IL.Emit(OpCodes.Ldloc, countLocal);
                    context.IL.Emit(OpCodes.Ldc_I4_0);
                    context.IL.Emit(OpCodes.Conv_I8);
                    context.IL.Emit(OpCodes.Bge, success);
                    EmitThrowMalformed(errorAtLocal, context);
                    context.IL.Append(success);
                    context.IL.Emit(OpCodes.Ldloc, countLocal);
                    context.IL.Emit(OpCodes.Conv_U8);
                    return true;
                }
                case "push_str":
                {
                    if (element.Kind != BloodTypeKind.U8)
                    {
                        throw new InvalidOperationException("Vec.push_str requires Vec<u8>");
                    }

                    EmitStringArgument(call.Arguments[0], context);
                    context.IL.Emit(OpCodes.Call, _module.ImportReference(
                        typeof(Helpers).GetMethod(nameof(Helpers.PushStr), [typeof(List<byte>), typeof(string)])!));
                    return true;
                }
                case "pop":
                    EmitGenericHelper("Pop", [element], context.IL);
                    return true;
                case "try_pop":
                    EmitGenericHelper("TryPop", [element], context.IL);
                    return true;
                case "get":
                {
                    var index = EmitExpr(call.Arguments[0], BloodType.I64, context);
                    EmitConvert(index, BloodType.I64, context.IL);
                    EmitGenericHelper("Index", [element], context.IL);
                    return true;
                }
                case "get_cloned":
                case "get_view":
                {
                    var index = EmitExpr(call.Arguments[0], BloodType.I64, context);
                    EmitConvert(index, BloodType.I64, context.IL);
                    EmitGenericHelper("Get", [element], context.IL);
                    return true;
                }
                case "contains":
                {
                    var actual = EmitExpr(call.Arguments[0], element, context);
                    EmitConvert(actual, element, context.IL);
                    context.IL.Emit(OpCodes.Callvirt, ListMethodRef(element, "Contains", BloodType.Bool, element));
                    return true;
                }
                case "clear":
                    context.IL.Emit(OpCodes.Callvirt, ListMethodRef(element, "Clear", BloodType.Unit));
                    return true;
                case "reserve":
                case "reserve_u8":
                {
                    var capacity = EmitExpr(call.Arguments[0], BloodType.I32, context);
                    EmitConvert(capacity, BloodType.I32, context.IL);
                    context.IL.Emit(OpCodes.Callvirt, ListMethodRef(
                        element,
                        "EnsureCapacity",
                        BloodType.I32,
                        BloodType.I32));
                    context.IL.Emit(OpCodes.Pop);
                    return true;
                }
                case "truncate":
                {
                    var length = EmitExpr(call.Arguments[0], BloodType.I64, context);
                    EmitConvert(length, BloodType.I64, context.IL);
                    EmitGenericHelper("TruncateList", [element], context.IL);
                    return true;
                }
                case "consume":
                {
                    var count = EmitExpr(call.Arguments[0], BloodType.I64, context);
                    EmitConvert(count, BloodType.I64, context.IL);
                    EmitGenericHelper("ConsumeList", [element], context.IL);
                    return true;
                }
                case "copy_within":
                {
                    var destination = EmitExpr(call.Arguments[0], BloodType.I64, context);
                    EmitConvert(destination, BloodType.I64, context.IL);
                    var source = EmitExpr(call.Arguments[1], BloodType.I64, context);
                    EmitConvert(source, BloodType.I64, context.IL);
                    var count = EmitExpr(call.Arguments[2], BloodType.I64, context);
                    EmitConvert(count, BloodType.I64, context.IL);
                    EmitGenericHelper("CopyWithinList", [element], context.IL);
                    return true;
                }
                case "resize":
                case "resize_u8":
                {
                    var length = EmitExpr(call.Arguments[0], BloodType.I64, context);
                    EmitConvert(length, BloodType.I64, context.IL);
                    var fill = EmitExpr(call.Arguments[1], element, context);
                    EmitConvert(fill, element, context.IL);
                    EmitGenericHelper("ResizeList", [element], context.IL);
                    return true;
                }
                case "slice":
                {
                    var start = EmitExpr(call.Arguments[0], BloodType.I64, context);
                    EmitConvert(start, BloodType.I64, context.IL);
                    var end = EmitExpr(call.Arguments[1], BloodType.I64, context);
                    EmitConvert(end, BloodType.I64, context.IL);
                    EmitGenericHelper("Slice", [element], context.IL);
                    return true;
                }
                case "slice_u8_mut":
                case "slice_u8":
                case "slice_mut":
                {
                    var start = EmitExpr(call.Arguments[0], BloodType.I64, context);
                    EmitConvert(start, BloodType.I64, context.IL);
                    var end = EmitExpr(call.Arguments[1], BloodType.I64, context);
                    EmitConvert(end, BloodType.I64, context.IL);
                    if (element.Kind == BloodTypeKind.U8)
                    {
                        context.IL.Emit(OpCodes.Call, _module.ImportReference(
                            typeof(Helpers).GetMethod(nameof(Helpers.SliceByteView), [typeof(List<byte>), typeof(long), typeof(long)])!));
                    }
                    else
                    {
                        EmitGenericHelper("ListSlice", [element], context.IL);
                    }

                    return true;
                }
                case "view_range":
                {
                    var start = EmitExpr(call.Arguments[0], BloodType.I64, context);
                    EmitConvert(start, BloodType.I64, context.IL);
                    var end = EmitExpr(call.Arguments[1], BloodType.I64, context);
                    EmitConvert(end, BloodType.I64, context.IL);
                    if (element.Kind == BloodTypeKind.U8)
                    {
                        context.IL.Emit(OpCodes.Call, _module.ImportReference(
                            typeof(Helpers).GetMethod(nameof(Helpers.SliceByteView), [typeof(List<byte>), typeof(long), typeof(long)])!));
                    }
                    else
                    {
                        EmitGenericHelper("ViewRange", [element], context.IL);
                    }

                    return true;
                }
                case "view_of_mut":
                case "view_of":
                    if (element.Kind == BloodTypeKind.U8)
                    {
                        context.IL.Emit(OpCodes.Call, _module.ImportReference(
                            typeof(Helpers).GetMethod(nameof(Helpers.AsByteSlice), [typeof(List<byte>)])!));
                        return true;
                    }
                    context.IL.Emit(OpCodes.Callvirt, ListMethodRef(
                        element,
                        "ToArray",
                        BloodType.Array(element)));
                    return true;
            }
        }

        if (receiverType.Kind == BloodTypeKind.Array && methodName == "len")
        {
            EmitExpr(call.Target, null, context);
            context.IL.Emit(OpCodes.Ldlen);
            context.IL.Emit(OpCodes.Conv_U8);
            return true;
        }

        if (receiverType.ClrType == typeof(ByteSlice) && methodName == "len")
        {
            EmitExpr(call.Target, null, context);
            context.IL.Emit(OpCodes.Call, _module.ImportReference(
                typeof(Helpers).GetMethod(nameof(Helpers.ByteSliceLength))!));
            return true;
        }

        if (receiverType.Kind == BloodTypeKind.Option)
        {
            EmitExpr(call.Target, null, context);
            var local = NewTemp(receiverType, context);
            context.IL.Emit(OpCodes.Stloc, local);
            switch (methodName)
            {
                case "is_some":
                case "is_none":
                    context.IL.Emit(OpCodes.Ldloca, local);
                    context.IL.Emit(OpCodes.Call, RuntimePropertyGetterRef(receiverType, nameof(Option<int>.IsSome)));
                    if (methodName == "is_none")
                    {
                        context.IL.Emit(OpCodes.Ldc_I4_0);
                        context.IL.Emit(OpCodes.Ceq);
                    }

                    return true;
                case "unwrap":
                    context.IL.Emit(OpCodes.Ldloc, local);
                    EmitGenericHelper("UnwrapOption", [receiverType.Args[0]], context.IL);
                    return true;
                case "unwrap_or":
                {
                    context.IL.Emit(OpCodes.Ldloc, local);
                    var fallback = EmitExpr(call.Arguments[0], receiverType.Args[0], context);
                    EmitConvert(fallback, receiverType.Args[0], context.IL);
                    EmitGenericHelper("UnwrapOr", [receiverType.Args[0]], context.IL);
                    return true;
                }
            }
        }

        if (receiverType.Kind == BloodTypeKind.Result && methodName is "is_ok" or "is_err")
        {
            EmitExpr(call.Target, null, context);
            var local = NewTemp(receiverType, context);
            context.IL.Emit(OpCodes.Stloc, local);
            context.IL.Emit(OpCodes.Ldloca, local);
            context.IL.Emit(OpCodes.Call, RuntimePropertyGetterRef(receiverType, nameof(Result<int, int>.IsOk)));
            if (methodName == "is_err")
            {
                context.IL.Emit(OpCodes.Ldc_I4_0);
                context.IL.Emit(OpCodes.Ceq);
            }

            return true;
        }

        if (receiverType.Kind == BloodTypeKind.Result && methodName is "ok" or "err")
        {
            EmitExpr(call.Target, null, context);
            EmitGenericHelper(methodName == "ok" ? "ResultOk" : "ResultErr", receiverType.Args, context.IL);
            return true;
        }

        if (receiverType.IsNumeric)
        {
            if (methodName == "cmp")
            {
                var leftType = EmitExpr(call.Target, receiverType, context);
                EmitConvert(leftType, receiverType, context.IL);
                var leftLocal = NewTemp(receiverType, context);
                context.IL.Emit(OpCodes.Stloc, leftLocal);
                var rightType = EmitExpr(call.Arguments[0], receiverType, context);
                EmitConvert(rightType, receiverType, context.IL);
                var rightLocal = NewTemp(receiverType, context);
                context.IL.Emit(OpCodes.Stloc, rightLocal);
                var less = Instruction.Create(OpCodes.Nop);
                var greater = Instruction.Create(OpCodes.Nop);
                var done = Instruction.Create(OpCodes.Nop);
                context.IL.Emit(OpCodes.Ldloc, leftLocal);
                context.IL.Emit(OpCodes.Ldloc, rightLocal);
                EmitComparison("<", receiverType, context.IL);
                context.IL.Emit(OpCodes.Brtrue, less);
                context.IL.Emit(OpCodes.Ldloc, leftLocal);
                context.IL.Emit(OpCodes.Ldloc, rightLocal);
                EmitComparison(">", receiverType, context.IL);
                context.IL.Emit(OpCodes.Brtrue, greater);
                context.IL.Emit(OpCodes.Ldc_I4, (int)Ordering.Equal);
                context.IL.Emit(OpCodes.Br, done);
                context.IL.Append(less);
                context.IL.Emit(OpCodes.Ldc_I4, (int)Ordering.Less);
                context.IL.Emit(OpCodes.Br, done);
                context.IL.Append(greater);
                context.IL.Emit(OpCodes.Ldc_I4, (int)Ordering.Greater);
                context.IL.Append(done);
                return true;
            }

            if (receiverType.Kind is BloodTypeKind.F32 or BloodTypeKind.F64)
            {
                var scalarArguments = new List<Expr>(call.Arguments.Count + 1) { call.Target };
                scalarArguments.AddRange(call.Arguments);
                if (TryEmitScalarBuiltin(
                        receiverType.Kind == BloodTypeKind.F32,
                        methodName,
                        scalarArguments,
                        context,
                        out var scalarResult))
                {
                    result = scalarResult;
                    return true;
                }
            }

            EmitExpr(call.Target, null, context);
            if (methodName is "wrapping_add" or "wrapping_sub" or "wrapping_mul")
            {
                var argumentType = EmitExpr(call.Arguments[0], receiverType, context);
                EmitConvert(argumentType, receiverType, context.IL);
                context.IL.Emit(methodName switch
                {
                    "wrapping_add" => OpCodes.Add,
                    "wrapping_sub" => OpCodes.Sub,
                    _ => OpCodes.Mul,
                });
                return true;
            }

            if (methodName is "trailing_zeros" or "leading_zeros" or "count_ones")
            {
                var wide = receiverType.Kind is BloodTypeKind.I64 or BloodTypeKind.U64
                    or BloodTypeKind.ISize or BloodTypeKind.USize;
                if (!wide)
                {
                    context.IL.Emit(OpCodes.Conv_U4);
                }

                var method = methodName switch
                {
                    "trailing_zeros" => nameof(BitOperations.TrailingZeroCount),
                    "leading_zeros" => nameof(BitOperations.LeadingZeroCount),
                    _ => nameof(BitOperations.PopCount),
                };
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    typeof(BitOperations).GetMethod(method, [wide ? typeof(ulong) : typeof(uint)])!));
                EmitConvert(BloodType.I32, receiverType, context.IL);
                return true;
            }

            if (methodName == "to_str")
            {
                if (IsValueType(receiverType))
                {
                    context.IL.Emit(OpCodes.Box, TypeRef(receiverType));
                }

                context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(nameof(Helpers.ToStr))!));
                return true;
            }

            EmitConvert(receiverType, result, context.IL);
            return true;
        }

        return false;
    }

    private void EmitSortVec(CallExpr call, MethodContext context)
    {
        var listType = EmitExpr(call.Arguments[0], null, context);
        if (listType.Kind != BloodTypeKind.Vec)
        {
            throw new InvalidOperationException("std.slice.sort expects Vec<T>");
        }

        var element = listType.Args[0];
        var listLocal = NewTemp(listType, context);
        var countLocal = NewTemp(BloodType.I32, context);
        var outerLocal = NewTemp(BloodType.I32, context);
        var innerLocal = NewTemp(BloodType.I32, context);
        var keyLocal = NewTemp(element, context);
        var shiftLocal = NewTemp(element, context);
        context.IL.Emit(OpCodes.Stloc, listLocal);
        context.IL.Emit(OpCodes.Ldloc, listLocal);
        context.IL.Emit(OpCodes.Callvirt, ListMethodRef(element, "get_Count", BloodType.I32));
        context.IL.Emit(OpCodes.Stloc, countLocal);
        context.IL.Emit(OpCodes.Ldc_I4_1);
        context.IL.Emit(OpCodes.Stloc, outerLocal);
        var outerCondition = Instruction.Create(OpCodes.Nop);
        var outerEnd = Instruction.Create(OpCodes.Nop);
        var innerCondition = Instruction.Create(OpCodes.Nop);
        var innerEnd = Instruction.Create(OpCodes.Nop);
        context.IL.Emit(OpCodes.Br, outerCondition);
        context.IL.Append(outerCondition);
        context.IL.Emit(OpCodes.Ldloc, outerLocal);
        context.IL.Emit(OpCodes.Ldloc, countLocal);
        context.IL.Emit(OpCodes.Clt);
        context.IL.Emit(OpCodes.Brfalse, outerEnd);
        context.IL.Emit(OpCodes.Ldloc, listLocal);
        context.IL.Emit(OpCodes.Ldloc, outerLocal);
        context.IL.Emit(OpCodes.Callvirt, ListMethodRef(element, "get_Item", element, BloodType.I32));
        context.IL.Emit(OpCodes.Stloc, keyLocal);
        context.IL.Emit(OpCodes.Ldloc, outerLocal);
        context.IL.Emit(OpCodes.Ldc_I4_1);
        context.IL.Emit(OpCodes.Sub);
        context.IL.Emit(OpCodes.Stloc, innerLocal);
        context.IL.Emit(OpCodes.Br, innerCondition);
        context.IL.Append(innerCondition);
        context.IL.Emit(OpCodes.Ldloc, innerLocal);
        context.IL.Emit(OpCodes.Ldc_I4_0);
        context.IL.Emit(OpCodes.Clt);
        context.IL.Emit(OpCodes.Brtrue, innerEnd);
        context.IL.Emit(OpCodes.Ldloc, listLocal);
        context.IL.Emit(OpCodes.Ldloc, innerLocal);
        context.IL.Emit(OpCodes.Callvirt, ListMethodRef(element, "get_Item", element, BloodType.I32));
        context.IL.Emit(OpCodes.Ldloc, keyLocal);
        EmitTraitCompareValues(element, context);
        context.IL.Emit(OpCodes.Ldc_I4, 2);
        context.IL.Emit(OpCodes.Ceq);
        context.IL.Emit(OpCodes.Brfalse, innerEnd);
        context.IL.Emit(OpCodes.Ldloc, listLocal);
        context.IL.Emit(OpCodes.Ldloc, innerLocal);
        context.IL.Emit(OpCodes.Callvirt, ListMethodRef(element, "get_Item", element, BloodType.I32));
        context.IL.Emit(OpCodes.Stloc, shiftLocal);
        context.IL.Emit(OpCodes.Ldloc, listLocal);
        context.IL.Emit(OpCodes.Ldloc, innerLocal);
        context.IL.Emit(OpCodes.Ldc_I4_1);
        context.IL.Emit(OpCodes.Add);
        context.IL.Emit(OpCodes.Ldloc, shiftLocal);
        context.IL.Emit(OpCodes.Callvirt, ListMethodRef(
            element, "set_Item", BloodType.Unit, BloodType.I32, element));
        context.IL.Emit(OpCodes.Ldloc, innerLocal);
        context.IL.Emit(OpCodes.Ldc_I4_1);
        context.IL.Emit(OpCodes.Sub);
        context.IL.Emit(OpCodes.Stloc, innerLocal);
        context.IL.Emit(OpCodes.Br, innerCondition);
        context.IL.Append(innerEnd);
        context.IL.Emit(OpCodes.Ldloc, listLocal);
        context.IL.Emit(OpCodes.Ldloc, innerLocal);
        context.IL.Emit(OpCodes.Ldc_I4_1);
        context.IL.Emit(OpCodes.Add);
        context.IL.Emit(OpCodes.Ldloc, keyLocal);
        context.IL.Emit(OpCodes.Callvirt, ListMethodRef(
            element, "set_Item", BloodType.Unit, BloodType.I32, element));
        context.IL.Emit(OpCodes.Ldloc, outerLocal);
        context.IL.Emit(OpCodes.Ldc_I4_1);
        context.IL.Emit(OpCodes.Add);
        context.IL.Emit(OpCodes.Stloc, outerLocal);
        context.IL.Emit(OpCodes.Br, outerCondition);
        context.IL.Append(outerEnd);
    }

    private void EmitSortRangeBy(CallExpr call, MethodContext context)
    {
        if (call.Arguments.Count != 2)
        {
            throw new InvalidOperationException("std.slice.sort_unstable_by expects a slice and a comparator");
        }

        var rangeType = EmitExpr(call.Arguments[0], null, context);
        var rangeLocal = NewTemp(rangeType, context);
        context.IL.Emit(OpCodes.Stloc, rangeLocal);
        if (rangeType.Kind == BloodTypeKind.Vec)
        {
            var element = rangeType.Args[0];
            context.IL.Emit(OpCodes.Ldloc, rangeLocal);
            context.IL.Emit(OpCodes.Ldc_I4_0);
            context.IL.Emit(OpCodes.Ldloc, rangeLocal);
            context.IL.Emit(OpCodes.Callvirt, ListMethodRef(element, "get_Count", BloodType.I32));
            EmitSortComparator(call.Arguments[1], element, context);
            EmitGenericHelper("SortRange", [element], context.IL);
            return;
        }

        if (rangeType.ClrType is { IsGenericType: true } clr
            && clr.GetGenericTypeDefinition() == typeof(ListSlice<>))
        {
            var element = rangeType.Args.Count == 1
                ? rangeType.Args[0]
                : TypeSystem.FromClrType(clr.GetGenericArguments()[0]);
            context.IL.Emit(OpCodes.Ldloc, rangeLocal);
            EmitSortComparator(call.Arguments[1], element, context);
            EmitGenericHelper("SortSlice", [element], context.IL);
            return;
        }

        throw new InvalidOperationException("std.slice.sort_unstable_by expects a Vec<T> or mutable slice");
    }

    private void EmitSortComparator(Expr expression, BloodType element, MethodContext context)
    {
        var ordering = TypeSystem.FromClrType(typeof(Ordering));
        var functionType = MakeFunctionBloodType([element, element], ordering);
        var actual = EmitExpr(expression, functionType, context);
        EmitConvert(actual, functionType, context.IL);
    }

    private void EmitTraitCompareValues(BloodType type, MethodContext context)
    {
        if (TryResolveTraitMethod("std.Ord.cmp", type, out var function))
        {
            context.IL.Emit(OpCodes.Call, function.Method);
            return;
        }

        EmitGenericHelper("CompareValue", [type], context.IL);
    }

    private void EmitStringReceiver(Expr target, MethodContext context)
    {
        var type = EmitExpr(target, BloodType.Str, context);
        EmitConvert(type, BloodType.Str, context.IL);
    }

    private void EmitStringBuilderToString(ILProcessor il)
    {
        il.Emit(OpCodes.Callvirt, _module.ImportReference(
            typeof(StringBuilder).GetMethod(nameof(StringBuilder.ToString), Type.EmptyTypes)!));
    }

    private void EmitStringClear(Expr expr, MethodContext context)
    {
        if (expr is not IdentifierExpr local || !context.MutableStringLocals.Contains(local.Name))
        {
            EmitMutableValueAddress(expr, BloodType.Str, context);
            context.IL.Emit(OpCodes.Ldstr, "");
            context.IL.Emit(OpCodes.Stind_Ref);
            return;
        }

        EmitMutableStringBuilder(expr, context);
        context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(typeof(StringBuilder).GetMethod(nameof(StringBuilder.Clear))!));
        context.IL.Emit(OpCodes.Pop);
    }

    private void EmitStringMutation(Expr target, string operation, Expr argument, MethodContext context)
    {
        var stored = target is not IdentifierExpr id || !context.MutableStringLocals.Contains(id.Name);
        var il = context.IL;
        if (stored)
        {
            EmitMutableValueAddress(target, BloodType.Str, context);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldind_Ref);
            il.Emit(OpCodes.Newobj, _module.ImportReference(typeof(StringBuilder).GetConstructor([typeof(string)])!));
            il.Emit(OpCodes.Dup);
        }
        else
        {
            EmitMutableStringBuilder(target, context);
        }

        var helper = operation switch
        {
            "push_byte" => nameof(Helpers.PushByte),
            "push_u64" => nameof(Helpers.PushU64),
            _ => nameof(Helpers.PushString),
        };
        if (operation == "push")
        {
            EmitStringArgument(argument, context);
        }
        else
        {
            EmitScalarArgument(argument, operation == "push_byte" ? BloodType.U8 : BloodType.U64, context);
        }
        il.Emit(OpCodes.Call, _module.ImportReference(typeof(Helpers).GetMethod(helper)!));
        if (stored)
        {
            il.Emit(OpCodes.Callvirt, _module.ImportReference(typeof(StringBuilder).GetMethod(nameof(StringBuilder.ToString), Type.EmptyTypes)!));
            il.Emit(OpCodes.Stind_Ref);
        }
    }

    private void EmitMutableStringBuilder(Expr expr, MethodContext context)
    {
        if (expr is IdentifierExpr identifier && context.MutableStringLocals.Contains(identifier.Name))
        {
            if (context.Locals.TryGetValue(identifier.Name, out var local))
            {
                context.IL.Emit(OpCodes.Ldloc, local);
                return;
            }

            if (context.Parameters.TryGetValue(identifier.Name, out var parameterIndex))
            {
                context.IL.Emit(OpCodes.Ldarg, context.Method.Parameters[parameterIndex]);
                return;
            }
        }

        var type = EmitExpr(expr, BloodType.Str, context);
        EmitConvert(type, BloodType.Str, context.IL);
        context.IL.Emit(OpCodes.Newobj, _module.ImportReference(
            typeof(StringBuilder).GetConstructor([typeof(string)])!));
    }

    private void EmitNumericStringCast(string methodName, ILProcessor il)
    {
        var type = methodName switch
        {
            "to_u8" => BloodType.U8,
            "to_u16" => BloodType.U16,
            "to_u32" => BloodType.U32,
            "to_u64" => BloodType.U64,
            "to_i64" => BloodType.I64,
            _ => BloodType.I64,
        };
        EmitConvert(BloodType.Str, type, il);
    }

    private static bool IsVecFactoryCall(string name) =>
        name is "Vec.new" or "std.Vec.new" or "buf.new" or "std.buf.new"
            or "Vec.with_capacity" or "std.Vec.with_capacity"
            or "buf.with_capacity" or "std.buf.with_capacity"
            or "Vec.with_capacity_u8" or "std.Vec.with_capacity_u8"
            or "Vec.zeroed_u8" or "std.Vec.zeroed_u8"
            or "buf.zeroed_u8" or "std.buf.zeroed_u8";

    private static bool IsVecCapacityCall(string name) =>
        name.Contains("with_capacity", StringComparison.Ordinal);

    private BloodType ResolveVecElementType(CallExpr call, MethodContext context, BloodType? expected)
    {
        if (call.TypeArguments.Count > 0)
        {
            return ResolveType(call.TypeArguments[0], context.Namespace, context.Function.TypeBindings);
        }

        if (expected is { Kind: BloodTypeKind.Vec })
        {
            return expected.Args[0];
        }

        throw new InvalidOperationException("Vec.new requires an element type or an expected Vec<T> type");
    }

    private BloodType ResolveFilledElementType(CallExpr call, MethodContext context, BloodType? expected)
    {
        if (call.TypeArguments.Count > 0)
        {
            return ResolveType(call.TypeArguments[0], context.Namespace, context.Function.TypeBindings);
        }

        if (expected is { Kind: BloodTypeKind.Vec })
        {
            return expected.Args[0];
        }

        if (call.Arguments.Count > 1)
        {
            return InferExpr(call.Arguments[1], context);
        }

        throw new InvalidOperationException("Vec.filled requires an element type, value, or expected Vec<T>");
    }

    private BloodType ResolveSetElementType(CallExpr call, MethodContext context, BloodType? expected)
    {
        if (call.TypeArguments.Count > 0)
        {
            return ResolveType(call.TypeArguments[0], context.Namespace, context.Function.TypeBindings);
        }

        if (IsSetType(expected))
        {
            return expected!.Args[0];
        }

        throw new InvalidOperationException("Set.new requires an element type or an expected Set<T> type");
    }

    private BloodType InferCallArgumentType(Expr argument, MethodContext context)
    {
        if (argument is ClosureExpr closure && closure.Parameters.Any(p => p.Type is null))
        {
            var wildcardParameters = Enumerable.Repeat(BloodType.Any, closure.Parameters.Count).ToList();
            return MakeFunctionBloodType(wildcardParameters, BloodType.Any);
        }

        return InferExpr(argument, context);
    }

    private static bool HasContextualArgument(CallExpr call) =>
        call.Arguments.Any(argument =>
            argument is ArrayExpr or ComprehensionExpr
            || argument is ClosureExpr closure && closure.Parameters.Any(p => p.Type is null));

    private BoundMethod BindMethodForCall(
        Type receiverType,
        string methodName,
        bool isStatic,
        CallExpr call,
        IReadOnlyList<Type>? explicitGenerics,
        MethodContext context)
    {
        if (!HasContextualArgument(call))
        {
            var argumentTypes = call.Arguments.Select(argument => InferExpr(argument, context)).ToList();
            return _resolver.BindMethod(receiverType, methodName, isStatic, argumentTypes, explicitGenerics);
        }

        var flags = BindingFlags.Public
            | (isStatic ? BindingFlags.Static : BindingFlags.Instance)
            | BindingFlags.FlattenHierarchy;
        var candidates = receiverType.GetMethods(flags)
            .Where(method => method.Name == methodName && !method.IsGenericMethodDefinition)
            .ToList();
        foreach (var candidate in candidates)
        {
            var parameters = candidate.GetParameters();
            if (parameters.Length < call.Arguments.Count)
            {
                continue;
            }

            var argumentTypes = new List<BloodType>(call.Arguments.Count);
            var compatible = true;
            for (var i = 0; i < parameters.Length; i++)
            {
                if (i >= call.Arguments.Count)
                {
                    if (!parameters[i].IsOptional && !parameters[i].HasDefaultValue)
                    {
                        compatible = false;
                        break;
                    }

                    continue;
                }

                argumentTypes.Add(InferExpr(
                    call.Arguments[i],
                    context,
                    TypeSystem.FromClrType(parameters[i].ParameterType)));
            }

            if (!compatible)
            {
                continue;
            }

            try
            {
                return _resolver.BindMethod(receiverType, methodName, isStatic, argumentTypes, explicitGenerics);
            }
            catch (InvalidOperationException)
            {
            }
        }

        var fallback = call.Arguments.Select(argument => InferCallArgumentType(argument, context)).ToList();
        return _resolver.BindMethod(receiverType, methodName, isStatic, fallback, explicitGenerics);
    }

    private bool IsStdSetFactoryCall(string name, MethodContext context)
    {
        if (name is "std.Set.new" or "std.Set.with_capacity")
        {
            return true;
        }

        if (name != "Set.new" && name != "Set.with_capacity")
        {
            return false;
        }

        return !TryResolveStructOrEnum("Set", context.Namespace, out _);
    }

    private bool TryResolveFunction(string name, string currentNamespace, out FunctionInfo function)
    {
        if (_functions.TryGetValue(name, out function!))
        {
            return true;
        }

        if (_functions.TryGetValue(ComposeKey(currentNamespace, name), out function!))
        {
            return true;
        }

        var suffix = "." + name;
        var matches = _functions.Values.Where(f => f.Key.EndsWith(suffix, StringComparison.Ordinal)).ToList();
        if (matches.Count == 1)
        {
            function = matches[0];
            return true;
        }

        function = null!;
        return false;
    }

    private bool TryResolveUserMethod(string receiverFullName, string methodName, out FunctionInfo function)
    {
        var leaf = receiverFullName.Split('.').Last();
        var targetName = leaf + "." + methodName;
        var matches = _functions.Values.Where(f =>
            f.Decl.Name == targetName || f.Decl.Name.EndsWith("." + targetName, StringComparison.Ordinal)).ToList();
        if (matches.Count == 1)
        {
            function = matches[0];
            return true;
        }

        function = null!;
        return false;
    }

    private bool TryResolveEnumVariantCall(
        string name,
        string currentNamespace,
        out BloodTypeInfo info,
        out VariantInfo variant)
    {
        if (TryResolveEnumVariantPath(name, currentNamespace, out info, out variant))
        {
            return true;
        }

        info = null!;
        variant = null!;
        return false;
    }

    private bool TryDesugarEnumVariantMethodCall(string name, MethodContext context, out Expr target)
    {
        var dot = name.LastIndexOf('.');
        if (dot > 0 && TryResolveEnumVariantPath(name[..dot], context.Namespace, out _, out _))
        {
            target = new MemberExpr(new IdentifierExpr(name[..dot]), name[(dot + 1)..]);
            return true;
        }

        target = null!;
        return false;
    }

    private bool TrySplitDotnetTypeMember(string path, out Type type, out string member)
    {
        var dot = path.LastIndexOf('.');
        if (dot > 0)
        {
            var typePart = path[..dot];
            var memberPart = path[(dot + 1)..];
            if (memberPart.Length > 0 && _resolver.TryResolveType(typePart, out type))
            {
                member = memberPart;
                return true;
            }
        }

        type = null!;
        member = "";
        return false;
    }

    private bool TryResolveDotnetMemberChain(
        string path,
        out List<DotnetMemberStep> steps,
        out Type valueType)
    {
        steps = [];
        valueType = null!;
        var parts = path.Split('.');
        for (var typeCount = parts.Length - 1; typeCount >= 1; typeCount--)
        {
            var typeName = string.Join('.', parts, 0, typeCount);
            if (string.IsNullOrWhiteSpace(typeName) || typeName.StartsWith('.') || typeName.EndsWith('.'))
            {
                continue;
            }

            if (!_resolver.TryResolveType(typeName, out var current))
            {
                continue;
            }

            var candidate = new List<DotnetMemberStep>();
            var isStatic = true;
            var ok = true;
            for (var i = typeCount; i < parts.Length; i++)
            {
                if (!isStatic && current.IsValueType)
                {
                    ok = false;
                    break;
                }

                var memberName = parts[i];
                var property = _resolver.ResolveProperty(current, memberName, isStatic);
                if (property?.GetMethod is not null && property.GetIndexParameters().Length == 0)
                {
                    candidate.Add(new DotnetMemberStep(property, isStatic, current, property.PropertyType));
                    current = property.PropertyType;
                    isStatic = false;
                    continue;
                }

                var field = _resolver.ResolveField(current, memberName, isStatic);
                if (field is not null)
                {
                    candidate.Add(new DotnetMemberStep(field, isStatic, current, field.FieldType));
                    current = field.FieldType;
                    isStatic = false;
                    continue;
                }

                ok = false;
                break;
            }

            if (ok && candidate.Count > 0)
            {
                steps = candidate;
                valueType = current;
                return true;
            }
        }

        return false;
    }

    private void EmitDotnetMemberChain(IReadOnlyList<DotnetMemberStep> steps, MethodContext context)
    {
        foreach (var step in steps)
        {
            if (step.Member is PropertyInfo property)
            {
                var getter = _module.ImportReference(property.GetMethod!);
                context.IL.Emit(step.IsStatic ? OpCodes.Call : OpCodes.Callvirt, getter);
            }
            else if (step.Member is FieldInfo field)
            {
                var imported = _module.ImportReference(field);
                context.IL.Emit(step.IsStatic ? OpCodes.Ldsfld : OpCodes.Ldfld, imported);
            }
            else
            {
                throw new InvalidOperationException($"unsupported .NET member `{step.Member.Name}` in value chain");
            }
        }
    }

    private bool TryBindDotnetChainedCall(string path, CallExpr call, MethodContext context, out BloodType result)
    {
        result = BloodType.Unit;
        var lastDot = path.LastIndexOf('.');
        if (lastDot <= 0
            || !TryResolveDotnetMemberChain(path[..lastDot], out _, out var receiverType))
        {
            return false;
        }

        var explicitGenerics = call.TypeArguments
            .Select(t => ResolveType(t, context.Namespace, context.Function.TypeBindings).ClrType ?? typeof(object))
            .ToList();
        var method = BindMethodForCall(
            receiverType,
            path[(lastDot + 1)..],
            isStatic: false,
            call,
            explicitGenerics.Count > 0 ? explicitGenerics : null,
            context);
        result = TypeSystem.FromClrType(method.ReturnType);
        return true;
    }

    private bool TryEmitDotnetChainedCall(string path, CallExpr call, MethodContext context, out BloodType result)
    {
        result = BloodType.Unit;
        var lastDot = path.LastIndexOf('.');
        if (lastDot <= 0
            || !TryResolveDotnetMemberChain(path[..lastDot], out var steps, out var receiverType))
        {
            return false;
        }

        var explicitGenerics = call.TypeArguments
            .Select(t => ResolveType(t, context.Namespace, context.Function.TypeBindings).ClrType ?? typeof(object))
            .ToList();
        var bound = BindMethodForCall(
            receiverType,
            path[(lastDot + 1)..],
            isStatic: false,
            call,
            explicitGenerics.Count > 0 ? explicitGenerics : null,
            context);
        EmitDotnetMemberChain(steps, context);
        if (receiverType.IsValueType)
        {
            var receiver = NewTemp(TypeSystem.FromClrType(receiverType), context);
            context.IL.Emit(OpCodes.Stloc, receiver);
            context.IL.Emit(OpCodes.Ldloca, receiver);
            EmitMethodArguments(bound, call.Arguments, context);
            context.IL.Emit(OpCodes.Call, _module.ImportReference(bound.Member));
        }
        else
        {
            EmitMethodArguments(bound, call.Arguments, context);
            context.IL.Emit(OpCodes.Callvirt, _module.ImportReference(bound.Member));
        }

        result = TypeSystem.FromClrType(bound.ReturnType);
        return true;
    }

    private bool TryBindDotnetStaticCall(string path, CallExpr call, MethodContext context, out BloodType result)
    {
        result = BloodType.Unit;
        if (!TrySplitDotnetTypeMember(path, out var type, out var member))
        {
            return false;
        }

        var explicitGenerics = call.TypeArguments
            .Select(t => ResolveType(t, context.Namespace, context.Function.TypeBindings).ClrType ?? typeof(object))
            .ToList();
        if (member == "new")
        {
            var args = call.Arguments.Select(a => InferCallArgumentType(a, context)).ToList();
            _ = _resolver.BindConstructor(type, args);
            result = TypeSystem.FromClrType(type);
            return true;
        }

        var method = BindMethodForCall(
            type,
            member,
            isStatic: true,
            call,
            explicitGenerics.Count > 0 ? explicitGenerics : null,
            context);
        result = TypeSystem.FromClrType(method.ReturnType);
        return true;
    }

    private bool TryEmitDotnetStaticCall(string path, CallExpr call, MethodContext context, out BloodType result)
    {
        result = BloodType.Unit;
        if (!TrySplitDotnetTypeMember(path, out var type, out var member))
        {
            return false;
        }

        if (member == "new")
        {
            result = EmitDotnetConstructor(type, call, context);
            return true;
        }

        var explicitGenerics = call.TypeArguments
            .Select(t => ResolveType(t, context.Namespace, context.Function.TypeBindings).ClrType ?? typeof(object))
            .ToList();
        var bound = BindMethodForCall(
            type,
            member,
            isStatic: true,
            call,
            explicitGenerics.Count > 0 ? explicitGenerics : null,
            context);
        EmitMethodArguments(bound, call.Arguments, context);

        context.IL.Emit(OpCodes.Call, _module.ImportReference(bound.Member));
        result = TypeSystem.FromClrType(bound.ReturnType);
        return true;
    }

    private BloodType EmitDotnetInstanceCall(
        Expr receiver,
        BloodType receiverType,
        string methodName,
        CallExpr call,
        MethodContext context)
    {
        var explicitGenerics = call.TypeArguments
            .Select(t => ResolveType(t, context.Namespace, context.Function.TypeBindings).ClrType ?? typeof(object))
            .ToList();
        var bound = BindMethodForCall(
            receiverType.ClrType!,
            methodName,
            isStatic: false,
            call,
            explicitGenerics.Count > 0 ? explicitGenerics : null,
            context);
        var valueReceiver = receiverType.ClrType!.IsValueType;
        if (valueReceiver)
        {
            EmitInstanceReceiverAddress(receiver, receiverType, context);
        }
        else
        {
            var actualReceiver = EmitExpr(receiver, receiverType, context);
            EmitConvert(actualReceiver, receiverType, context.IL);
        }

        EmitMethodArguments(bound, call.Arguments, context);

        var opcode = valueReceiver ? OpCodes.Call : OpCodes.Callvirt;
        context.IL.Emit(opcode, _module.ImportReference(bound.Member));
        if (IsBoxType(receiverType)
            && bound.ReturnType == typeof(object)
            && receiverType.Args[0].Kind == BloodTypeKind.User)
        {
            context.IL.Emit(OpCodes.Castclass, TypeRef(receiverType.Args[0]));
            return receiverType.Args[0];
        }

        return TypeSystem.FromClrType(bound.ReturnType);
    }

    private BloodType BoxAwareReturnType(BloodType receiverType, Type returnType) =>
        IsBoxType(receiverType) && returnType == typeof(object)
            ? receiverType.Args[0]
            : TypeSystem.FromClrType(returnType);

    private void EmitInstanceReceiverAddress(Expr receiver, BloodType receiverType, MethodContext context)
    {
        if (receiver is IdentifierExpr id)
        {
            if (context.Locals.TryGetValue(id.Name, out var local))
            {
                context.IL.Emit(OpCodes.Ldloca, local);
                return;
            }

            if (context.Parameters.TryGetValue(id.Name, out var index))
            {
                context.IL.Emit(OpCodes.Ldarga, context.Method.Parameters[index]);
                return;
            }
        }

        var actual = EmitExpr(receiver, receiverType, context);
        EmitConvert(actual, receiverType, context.IL);
        var temp = NewTemp(receiverType, context);
        context.IL.Emit(OpCodes.Stloc, temp);
        context.IL.Emit(OpCodes.Ldloca, temp);
    }

    private BloodType EmitDotnetOrUserConstructor(string typeName, CallExpr call, MethodContext context)
    {
        if (TryResolveStructOrEnum(typeName, context.Namespace, out var user))
        {
            if (user.Enum is not null)
            {
                throw new InvalidOperationException("construct enum variants with `Enum.Variant { .. }` or `Enum.Variant(...)`");
            }

            if (call.Arguments.Count != 0)
            {
                throw new InvalidOperationException(
                    $"Blood struct `{user.FullName}` uses default construction; assign fields with `Struct {{ field: value }}`");
            }

            context.IL.Emit(OpCodes.Newobj, user.Constructor!);
            return new BloodType(BloodTypeKind.User, user.FullName);
        }

        var explicitGenerics = call.TypeArguments
            .Select(t => ResolveType(t, context.Namespace, context.Function.TypeBindings).ClrType ?? typeof(object))
            .ToList();
        var type = _resolver.ResolveType(typeName, explicitGenerics.Count > 0 ? explicitGenerics : null);
        return EmitDotnetConstructor(type, call, context);
    }

    private BloodType EmitDotnetConstructor(Type type, CallExpr call, MethodContext context)
    {
        var argTypes = call.Arguments.Select(a => InferCallArgumentType(a, context)).ToList();
        var bound = _resolver.BindConstructor(type, argTypes);
        EmitMethodArguments(bound, call.Arguments, context);

        context.IL.Emit(OpCodes.Newobj, _module.ImportReference(bound.Member));
        return TypeSystem.FromClrType(type);
    }

    private void EmitMethodArguments(BoundMethod bound, IReadOnlyList<Expr> arguments, MethodContext context)
    {
        for (var i = 0; i < bound.ParameterTypes.Length; i++)
        {
            var paramType = TypeSystem.FromClrType(bound.ParameterTypes[i]);
            if (i < arguments.Count)
            {
                var actual = EmitExpr(arguments[i], paramType, context);
                EmitConvert(actual, paramType, context.IL);
            }
            else
            {
                EmitOptionalArgument(bound.ParameterTypes[i], bound.DefaultValues![i], context);
            }
        }
    }

    private void EmitOptionalArgument(Type parameterType, object? defaultValue, MethodContext context)
    {
        if (defaultValue is null || defaultValue is DBNull || ReferenceEquals(defaultValue, Type.Missing))
        {
            if (parameterType.IsValueType)
            {
                EmitDefault(TypeSystem.FromClrType(parameterType), context.IL);
            }
            else
            {
                context.IL.Emit(OpCodes.Ldnull);
            }

            return;
        }

        EmitClrConstant(defaultValue, parameterType, context.IL);
    }

    private BloodType EmitPayloadVariantCall(
        BloodTypeInfo info,
        VariantInfo variant,
        IReadOnlyList<Expr> args,
        MethodContext context)
    {
        if (info.IsSimpleEnum)
        {
            if (args.Count != 0)
            {
                throw new InvalidOperationException($"simple enum variant `{variant.Node.Name}` takes no fields");
            }

            context.IL.Emit(OpCodes.Ldc_I4, variant.Tag);
            return new BloodType(BloodTypeKind.User, info.FullName);
        }

        var fields = variant.Fields.Values.ToList();
        if (fields.Count != args.Count)
        {
            throw new InvalidOperationException(
                $"variant `{info.FullName}.{variant.Node.Name}` expects {fields.Count} argument(s), got {args.Count}");
        }

        for (var i = 0; i < args.Count; i++)
        {
            var actual = EmitExpr(args[i], fields[i].Type, context);
            EmitConvert(actual, fields[i].Type, context.IL);
        }

        context.IL.Emit(OpCodes.Call, variant.Factory!);
        return new BloodType(BloodTypeKind.User, info.FullName);
    }

    private BloodType EmitPayloadVariantLiteral(
        BloodTypeInfo info,
        string variantName,
        List<(string Name, Expr Value)> fields,
        MethodContext context)
    {
        if (!info.Variants.TryGetValue(variantName, out var variant))
        {
            throw new InvalidOperationException($"unknown variant `{info.FullName}.{variantName}`");
        }

        if (info.IsSimpleEnum)
        {
            context.IL.Emit(OpCodes.Ldc_I4, variant.Tag);
            return new BloodType(BloodTypeKind.User, info.FullName);
        }

        var ordered = new List<Expr>();
        foreach (var (fieldName, _) in variant.Fields)
        {
            var found = fields.FirstOrDefault(f => f.Name == fieldName);
            if (found.Value is null)
            {
                throw new InvalidOperationException($"missing field `{fieldName}` for `{info.FullName}.{variantName}`");
            }

            ordered.Add(found.Value);
        }

        return EmitPayloadVariantCall(info, variant, ordered, context);
    }
}
