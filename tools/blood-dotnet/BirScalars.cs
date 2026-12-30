using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Blood.Dotnet;

internal static class BirScalars
{
    private enum BinaryOp
    {
        IntAddChecked, IntSubChecked, IntMulChecked, IntDivChecked, IntRemChecked,
        IntAddWrap, IntSubWrap, IntMulWrap, IntMulHigh, BitAnd, BitOr, BitXor,
        ShlChecked, ShrChecked, RotateRight, RotateLeft, FloatAdd, FloatSub, FloatMul,
        FloatDiv, FloatRem, Eq, Ne, Lt, Le, Gt, Ge, IntAddNoWrap, IntSubNoWrap,
        IntMulNoWrap, IntDivNonZero, IntRemNonZero, ShlInRange, ShrInRange, ShlWrap, ShrWrap,
    }

    private enum UnaryOp
    {
        IntNegChecked, IntNegWrap, FloatNeg, BoolNot, BitNot, TrailingZeros,
        LeadingZeros, PopCount, SwapBytes, IntNegNoWrap,
    }

    private enum CastKind
    {
        IntExtendSigned, IntExtendUnsigned, IntTrunc, IntToFloatSigned, IntToFloatUnsigned,
        FloatToIntSatSigned, FloatToIntSatUnsigned, FloatExtend, FloatTrunc, Bitcast,
    }

    public static void Literal(ILProcessor il, TypeReference type, ulong bits)
    {
        switch (type.MetadataType)
        {
            case MetadataType.Int64:
            case MetadataType.UInt64:
                il.Emit(OpCodes.Ldc_I8, unchecked((long)bits));
                break;
            case MetadataType.Single:
                il.Emit(OpCodes.Ldc_R4, BitConverter.Int32BitsToSingle(unchecked((int)bits)));
                break;
            case MetadataType.Double:
                il.Emit(OpCodes.Ldc_R8, BitConverter.Int64BitsToDouble(unchecked((long)bits)));
                break;
            case MetadataType.Boolean:
            case MetadataType.SByte:
            case MetadataType.Byte:
            case MetadataType.Int16:
            case MetadataType.UInt16:
            case MetadataType.Int32:
            case MetadataType.UInt32:
                il.Emit(OpCodes.Ldc_I4, unchecked((int)bits));
                Narrow(il, type.MetadataType, check: false);
                break;
            default:
                throw new InvalidOperationException($"unsupported BIR scalar literal type {type.FullName}");
        }
    }

    public static void Binary(ILProcessor il, int op, TypeReference operand)
    {
        var type = operand.MetadataType;
        var unsigned = IsUnsigned(type);
        var unordered = unsigned || type is MetadataType.Single or MetadataType.Double;
        var bin = (BinaryOp)op;
        switch (bin)
        {
            case BinaryOp.Eq:
            case BinaryOp.Ne:
                il.Emit(OpCodes.Ceq);
                if (bin == BinaryOp.Ne) Invert(il);
                return;
            case BinaryOp.Lt:
                il.Emit(unsigned ? OpCodes.Clt_Un : OpCodes.Clt);
                return;
            case BinaryOp.Gt:
                il.Emit(unsigned ? OpCodes.Cgt_Un : OpCodes.Cgt);
                return;
            case BinaryOp.Le:
                il.Emit(unordered ? OpCodes.Cgt_Un : OpCodes.Cgt);
                Invert(il);
                return;
            case BinaryOp.Ge:
                il.Emit(unordered ? OpCodes.Clt_Un : OpCodes.Clt);
                Invert(il);
                return;
            case BinaryOp.ShlChecked:
            case BinaryOp.ShrChecked:
            case BinaryOp.ShlInRange:
            case BinaryOp.ShrInRange:
            case BinaryOp.ShlWrap:
            case BinaryOp.ShrWrap:
                Shift(il, bin, operand);
                return;
        }

        var check = bin is BinaryOp.IntAddChecked or BinaryOp.IntSubChecked or BinaryOp.IntMulChecked;
        if ((bin is BinaryOp.IntDivChecked or BinaryOp.IntRemChecked) && !unsigned)
            GuardSignedDivision(il, operand);

        il.Emit(bin switch
        {
            BinaryOp.IntAddChecked => unsigned ? OpCodes.Add_Ovf_Un : OpCodes.Add_Ovf,
            BinaryOp.IntSubChecked => unsigned ? OpCodes.Sub_Ovf_Un : OpCodes.Sub_Ovf,
            BinaryOp.IntMulChecked => unsigned ? OpCodes.Mul_Ovf_Un : OpCodes.Mul_Ovf,
            BinaryOp.IntAddWrap or BinaryOp.IntAddNoWrap or BinaryOp.FloatAdd => OpCodes.Add,
            BinaryOp.IntSubWrap or BinaryOp.IntSubNoWrap or BinaryOp.FloatSub => OpCodes.Sub,
            BinaryOp.IntMulWrap or BinaryOp.IntMulNoWrap or BinaryOp.FloatMul => OpCodes.Mul,
            BinaryOp.IntDivChecked or BinaryOp.IntDivNonZero => unsigned ? OpCodes.Div_Un : OpCodes.Div,
            BinaryOp.IntRemChecked or BinaryOp.IntRemNonZero => unsigned ? OpCodes.Rem_Un : OpCodes.Rem,
            BinaryOp.FloatDiv => OpCodes.Div,
            BinaryOp.FloatRem => OpCodes.Rem,
            BinaryOp.BitAnd => OpCodes.And,
            BinaryOp.BitOr => OpCodes.Or,
            BinaryOp.BitXor => OpCodes.Xor,
            _ => throw new InvalidOperationException($"unsupported BIR scalar binary operation {bin}"),
        });
        Narrow(il, type, check);
    }

    public static void Unary(ILProcessor il, int op, TypeReference operand)
    {
        var type = operand.MetadataType;
        switch ((UnaryOp)op)
        {
            case UnaryOp.BoolNot:
                Invert(il);
                break;
            case UnaryOp.BitNot:
                il.Emit(OpCodes.Not);
                Narrow(il, type, check: false);
                break;
            case UnaryOp.IntNegChecked:
                var value = Temporary(il, operand);
                il.Emit(OpCodes.Stloc, value);
                Literal(il, operand, 0);
                il.Emit(OpCodes.Ldloc, value);
                il.Emit(IsUnsigned(type) ? OpCodes.Sub_Ovf_Un : OpCodes.Sub_Ovf);
                Narrow(il, type, check: true);
                break;
            case UnaryOp.IntNegWrap:
            case UnaryOp.IntNegNoWrap:
            case UnaryOp.FloatNeg:
                il.Emit(OpCodes.Neg);
                Narrow(il, type, check: false);
                break;
            default:
                throw new InvalidOperationException($"unsupported BIR scalar unary operation {(UnaryOp)op}");
        }
    }

    public static void Cast(ILProcessor il, int kind, TypeReference src, TypeReference dest)
    {
        var conversion = (CastKind)kind;
        switch (conversion)
        {
            case CastKind.IntExtendSigned:
            case CastKind.IntExtendUnsigned:
            case CastKind.IntTrunc:
                var extended = conversion == CastKind.IntExtendUnsigned;
                il.Emit(dest.MetadataType switch
                {
                    MetadataType.SByte => OpCodes.Conv_I1,
                    MetadataType.Byte => OpCodes.Conv_U1,
                    MetadataType.Int16 => OpCodes.Conv_I2,
                    MetadataType.UInt16 => OpCodes.Conv_U2,
                    MetadataType.Int32 => OpCodes.Conv_I4,
                    MetadataType.UInt32 => OpCodes.Conv_U4,
                    MetadataType.Int64 or MetadataType.UInt64 => extended ? OpCodes.Conv_U8 : OpCodes.Conv_I8,
                    _ => throw new InvalidOperationException($"unsupported BIR integer cast target {dest.FullName}"),
                });
                break;
            case CastKind.IntToFloatUnsigned:
                il.Emit(OpCodes.Conv_R_Un);
                goto case CastKind.IntToFloatSigned;
            case CastKind.IntToFloatSigned:
            case CastKind.FloatExtend:
            case CastKind.FloatTrunc:
                il.Emit(dest.MetadataType switch
                {
                    MetadataType.Single => OpCodes.Conv_R4,
                    MetadataType.Double => OpCodes.Conv_R8,
                    _ => throw new InvalidOperationException($"unsupported BIR float cast target {dest.FullName}"),
                });
                break;
            case CastKind.Bitcast:
                Bitcast(il, src, dest);
                break;
            default:
                throw new InvalidOperationException($"unsupported BIR scalar cast {conversion}");
        }
    }

    private static void Bitcast(ILProcessor il, TypeReference src, TypeReference dest)
    {
        var method = (src.MetadataType, dest.MetadataType) switch
        {
            (MetadataType.Int32 or MetadataType.UInt32, MetadataType.Single) => nameof(BitConverter.Int32BitsToSingle),
            (MetadataType.Int64 or MetadataType.UInt64, MetadataType.Double) => nameof(BitConverter.Int64BitsToDouble),
            (MetadataType.Single, MetadataType.Int32 or MetadataType.UInt32) => nameof(BitConverter.SingleToInt32Bits),
            (MetadataType.Double, MetadataType.Int64 or MetadataType.UInt64) => nameof(BitConverter.DoubleToInt64Bits),
            _ => null,
        };
        if (method is not null)
        {
            il.Emit(OpCodes.Call, il.Body.Method.Module.ImportReference(typeof(BitConverter).GetMethod(method)!));
            return;
        }

        if (src.MetadataType == dest.MetadataType) return;
        if (Width(src.MetadataType) != Width(dest.MetadataType))
            throw new InvalidOperationException($"unsupported BIR bitcast {src.FullName} to {dest.FullName}");
        Narrow(il, dest.MetadataType, check: false);
    }

    private static void Shift(ILProcessor il, BinaryOp op, TypeReference operand)
    {
        var type = operand.MetadataType;
        var width = Width(type);
        var wrap = op is BinaryOp.ShlWrap or BinaryOp.ShrWrap;
        if (op is BinaryOp.ShlChecked or BinaryOp.ShrChecked)
        {
            var valid = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Dup);
            Literal(il, operand, (ulong)width);
            il.Emit(OpCodes.Blt_Un, valid);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Pop);
            ThrowOverflow(il);
            il.Append(valid);
        }

        il.Emit(OpCodes.Conv_I4);
        if (wrap && width < 32)
        {
            il.Emit(OpCodes.Ldc_I4, width - 1);
            il.Emit(OpCodes.And);
        }
        il.Emit(op is BinaryOp.ShlChecked or BinaryOp.ShlInRange or BinaryOp.ShlWrap
            ? OpCodes.Shl
            : IsUnsigned(type) ? OpCodes.Shr_Un : OpCodes.Shr);
        Narrow(il, type, check: false);
    }

    private static void GuardSignedDivision(ILProcessor il, TypeReference operand)
    {
        var rhs = Temporary(il, operand);
        var valid = il.Create(OpCodes.Ldloc, rhs);
        il.Emit(OpCodes.Stloc, rhs);
        il.Emit(OpCodes.Ldloc, rhs);
        Literal(il, operand, ulong.MaxValue);
        il.Emit(OpCodes.Bne_Un, valid);
        il.Emit(OpCodes.Dup);
        var min = long.MinValue >> (64 - Width(operand.MetadataType));
        Literal(il, operand, unchecked((ulong)min));
        il.Emit(OpCodes.Bne_Un, valid);
        il.Emit(OpCodes.Pop);
        ThrowOverflow(il);
        il.Append(valid);
    }

    private static VariableDefinition Temporary(ILProcessor il, TypeReference type)
    {
        var local = new VariableDefinition(type);
        il.Body.Variables.Add(local);
        return local;
    }

    private static void ThrowOverflow(ILProcessor il)
    {
        var ctor = typeof(OverflowException).GetConstructor(Type.EmptyTypes)!;
        il.Emit(OpCodes.Newobj, il.Body.Method.Module.ImportReference(ctor));
        il.Emit(OpCodes.Throw);
    }

    private static bool IsUnsigned(MetadataType type) =>
        type is MetadataType.Byte or MetadataType.UInt16 or MetadataType.UInt32 or MetadataType.UInt64;

    private static int Width(MetadataType type) => type switch
    {
        MetadataType.SByte or MetadataType.Byte => 8,
        MetadataType.Int16 or MetadataType.UInt16 => 16,
        MetadataType.Int32 or MetadataType.UInt32 => 32,
        MetadataType.Int64 or MetadataType.UInt64 => 64,
        _ => throw new InvalidOperationException($"unsupported BIR integer type {type}"),
    };

    private static void Narrow(ILProcessor il, MetadataType type, bool check)
    {
        OpCode? opcode = type switch
        {
            MetadataType.SByte => check ? OpCodes.Conv_Ovf_I1 : OpCodes.Conv_I1,
            MetadataType.Byte => check ? OpCodes.Conv_Ovf_U1_Un : OpCodes.Conv_U1,
            MetadataType.Int16 => check ? OpCodes.Conv_Ovf_I2 : OpCodes.Conv_I2,
            MetadataType.UInt16 => check ? OpCodes.Conv_Ovf_U2_Un : OpCodes.Conv_U2,
            _ => null,
        };
        if (opcode is { } instruction) il.Emit(instruction);
    }

    private static void Invert(ILProcessor il)
    {
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ceq);
    }
}
