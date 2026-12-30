using System.Reflection;
using System.Runtime.Intrinsics;
using Blood.Runtime;
using Mono.Cecil.Cil;

namespace Blood.Dotnet;

internal sealed partial class ManagedCompiler
{
    private bool TryResolveByteSimdType(
        TypeNode node,
        string currentNamespace,
        IReadOnlyDictionary<string, TypeNode>? bindings,
        out BloodType result)
    {
        if (node.TypeArguments is [var element, { IsConstantArgument: true } count])
        {
            result = (ResolveType(element, currentNamespace, bindings).Kind, count.Name) switch
            {
                (BloodTypeKind.U8 or BloodTypeKind.Bool, "16") => SimdVectorType(typeof(Vector128<>), typeof(byte)),
                (BloodTypeKind.U8 or BloodTypeKind.Bool, "32") => SimdVectorType(typeof(Vector256<>), typeof(byte)),
                (BloodTypeKind.I16, "16") => SimdVectorType(typeof(Vector256<>), typeof(short)),
                (BloodTypeKind.I32, "8") => SimdVectorType(typeof(Vector256<>), typeof(int)),
                _ => BloodType.Unit,
            };
            return result.Kind != BloodTypeKind.Unit;
        }

        result = BloodType.Unit;
        return false;
    }

    private static bool TryGetByteSimdBuiltin(
        string name,
        out Type vectorDefinition,
        out Type element,
        out string operation)
    {
        element = typeof(byte);
        if (TrySplitSimdBuiltin(name, out var shape, out operation))
        {
            switch (shape)
            {
                case "u8x16" when operation is not ("all" or "any" or "bitmask"):
                case "boolx16" when operation is "all" or "any" or "bitmask":
                    vectorDefinition = typeof(Vector128<>);
                    return true;
                case "u8x32" when operation is not ("all" or "any" or "bitmask"):
                case "boolx32" when operation is "all" or "any" or "bitmask":
                    vectorDefinition = typeof(Vector256<>);
                    return true;
                case "i16x16" when operation is "splat" or "widen_u8" or "madd":
                    vectorDefinition = typeof(Vector256<>);
                    element = typeof(short);
                    return true;
                case "i32x8" when operation == "reduce_add":
                    vectorDefinition = typeof(Vector256<>);
                    element = typeof(int);
                    return true;
            }
        }

        vectorDefinition = null!;
        return false;
    }

    private static bool TryInferByteSimdBuiltin(string name, CallExpr call, out BloodType result)
    {
        result = BloodType.Unit;
        if (!TryGetByteSimdBuiltin(name, out var definition, out var element, out var operation))
        {
            return false;
        }

        var arity = operation switch
        {
            "splat" or "from_array" or "to_array" or "all" or "any" or "bitmask" or "widen_u8" or "reduce_add" => 1,
            "load" or "load_slice" or "swizzle" or "lane" or "madd" => 2,
            "store" or "store_slice" or "in_range" => 3,
            _ => 0,
        };
        if (arity == 0)
        {
            return false;
        }
        if (call.Arguments.Count != arity)
        {
            throw new InvalidOperationException($"`{name}` expects {arity} arguments");
        }

        result = operation switch
        {
            "store" or "store_slice" => BloodType.Unit,
            "to_array" => BloodType.Array(BloodType.U8),
            "lane" => BloodType.U8,
            "all" or "any" => BloodType.Bool,
            "bitmask" => BloodType.U32,
            "madd" => SimdVectorType(typeof(Vector256<>), typeof(int)),
            "reduce_add" => BloodType.I32,
            _ => SimdVectorType(definition, element),
        };
        return true;
    }

    private bool TryEmitByteSimdBuiltin(
        string name,
        CallExpr call,
        MethodContext context,
        out BloodType result)
    {
        if (!TryInferByteSimdBuiltin(name, call, out result))
        {
            return false;
        }

        TryGetByteSimdBuiltin(name, out var definition, out var element, out var operation);
        var vector = SimdVectorType(definition, element);
        var clr = vector.ClrType!;
        var arguments = call.Arguments;
        MethodInfo method;
        switch (operation)
        {
            case "splat":
                EmitScalarArgument(arguments[0], TypeSystem.FromClrType(element), context);
                method = VectorGenericMethod(definition, "Create", element, 1, arrayArgument: false);
                break;
            case "from_array":
            {
                var array = BloodType.Array(BloodType.U8);
                var actual = EmitExpr(arguments[0], array, context);
                EmitConvert(actual, array, context.IL);
                method = VectorGenericMethod(definition, "Create", typeof(byte), 1, arrayArgument: true);
                break;
            }
            case "load":
            case "load_slice":
                EmitByteSliceArgument(arguments[0], context);
                EmitScalarArgument(arguments[1], BloodType.U64, context);
                method = typeof(ByteSimd).GetMethod(definition == typeof(Vector128<>)
                    ? nameof(ByteSimd.Load128) : nameof(ByteSimd.Load256))!;
                break;
            case "store":
            case "store_slice":
                EmitScalarArgument(arguments[0], vector, context);
                EmitByteSliceArgument(arguments[1], context);
                EmitScalarArgument(arguments[2], BloodType.U64, context);
                method = typeof(ByteSimd).GetMethod(nameof(ByteSimd.Store), [clr, typeof(ByteSlice), typeof(ulong)])!;
                break;
            case "swizzle":
                EmitScalarArgument(arguments[0], vector, context);
                EmitScalarArgument(arguments[1], vector, context);
                method = typeof(ByteSimd).GetMethod(nameof(ByteSimd.Swizzle), [clr, clr])!;
                break;
            case "in_range":
                EmitScalarArgument(arguments[0], vector, context);
                EmitScalarArgument(arguments[1], BloodType.U8, context);
                EmitScalarArgument(arguments[2], BloodType.U8, context);
                method = typeof(ByteSimd).GetMethod(nameof(ByteSimd.InRange), [clr, typeof(byte), typeof(byte)])!;
                break;
            case "widen_u8":
                EmitScalarArgument(arguments[0], SimdVectorType(typeof(Vector128<>), typeof(byte)), context);
                method = typeof(ByteSimd).GetMethod(nameof(ByteSimd.WidenU8))!;
                break;
            case "madd":
                EmitScalarArgument(arguments[0], vector, context);
                EmitScalarArgument(arguments[1], vector, context);
                method = typeof(ByteSimd).GetMethod(nameof(ByteSimd.MultiplyAddAdjacent))!;
                break;
            case "reduce_add":
                EmitScalarArgument(arguments[0], vector, context);
                method = VectorGenericMethod(definition, "Sum", element, 1);
                break;
            default:
                result = EmitSimdInstanceMethod(arguments[0], vector, operation,
                    call with { Arguments = arguments.GetRange(1, arguments.Count - 1) }, context);
                return true;
        }

        context.IL.Emit(OpCodes.Call, _module.ImportReference(method));
        return true;
    }

    private BloodType EmitByteSimdMaskReduction(string methodName, Type definition, MethodContext context)
    {
        context.IL.Emit(OpCodes.Call, _module.ImportReference(
            VectorGenericMethod(definition, "ExtractMostSignificantBits", typeof(byte), 1)));
        if (methodName == "all")
        {
            context.IL.Emit(OpCodes.Ldc_I4, definition == typeof(Vector128<>) ? 0xffff : -1);
            context.IL.Emit(OpCodes.Ceq);
        }
        else
        {
            context.IL.Emit(OpCodes.Ldc_I4_0);
            context.IL.Emit(OpCodes.Cgt_Un);
        }

        return BloodType.Bool;
    }

    private bool TryEmitByteSimdBinary(
        BinaryExpr binary, BloodType left, BloodType right, MethodContext context, out BloodType result)
    {
        result = BloodType.Unit;
        var operation = binary.Operator switch
        {
            "&" => "BitwiseAnd",
            "|" => "BitwiseOr",
            "^" => "Xor",
            "==" or "!=" => "Equals",
            ">>" or "<<" => nameof(ByteSimd.Shift),
            _ => null,
        };
        if (operation is null)
        {
            return false;
        }

        if (left.ClrType != right.ClrType
            || !TryGetSimdVector(left.ClrType, out var definition, out var element)
            || element != typeof(byte))
        {
            return false;
        }

        var clr = left.ClrType!;
        EmitScalarArgument(binary.Left, left, context);
        EmitScalarArgument(binary.Right, left, context);
        if (operation == nameof(ByteSimd.Shift))
        {
            var wrap = context.Function.Decl.Attributes.Any(attribute =>
                attribute.Name == "overflow" && attribute.RawArguments.Trim() == "wrap");
            context.IL.Emit(binary.Operator == "<<" ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            context.IL.Emit(wrap ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            context.IL.Emit(OpCodes.Call, _module.ImportReference(typeof(ByteSimd)
                .GetMethod(nameof(ByteSimd.Shift), [clr, clr, typeof(bool), typeof(bool)])!));
        }
        else
        {
            context.IL.Emit(OpCodes.Call, _module.ImportReference(
                VectorGenericMethod(definition, operation, element, 2)));
            if (binary.Operator == "!=")
            {
                context.IL.Emit(OpCodes.Call, _module.ImportReference(
                    VectorGenericMethod(definition, "OnesComplement", element, 1)));
            }
        }

        result = left;
        return true;
    }
}
