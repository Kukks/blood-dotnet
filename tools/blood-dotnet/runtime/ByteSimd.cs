using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Blood.Runtime;

public static class ByteSimd
{
    public static Vector128<byte> Load128(ByteSlice source, ulong at)
    {
        source.GetSpan(out var buffer);
        return Vector128.Create<byte>(buffer[checked((int)at)..]);
    }

    public static Vector256<byte> Load256(ByteSlice source, ulong at)
    {
        source.GetSpan(out var buffer);
        return Vector256.Create<byte>(buffer[checked((int)at)..]);
    }

    public static void Store(Vector128<byte> value, ByteSlice destination, ulong at)
    {
        destination.GetSpan(out var buffer);
        value.CopyTo(buffer[checked((int)at)..]);
    }

    public static void Store(Vector256<byte> value, ByteSlice destination, ulong at)
    {
        destination.GetSpan(out var buffer);
        value.CopyTo(buffer[checked((int)at)..]);
    }

    public static Vector128<byte> Swizzle(Vector128<byte> table, Vector128<byte> indices) =>
        Vector128.Shuffle(table, indices);

    public static Vector256<byte> Swizzle(Vector256<byte> table, Vector256<byte> indices) =>
        Vector256.Create(
            Swizzle(table.GetLower(), indices.GetLower()),
            Swizzle(table.GetUpper(), indices.GetUpper()));

    public static Vector128<byte> InRange(Vector128<byte> value, byte low, byte high)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(high, low);
        return Vector128.LessThanOrEqual(value - Vector128.Create(low), Vector128.Create((byte)(high - low)));
    }

    public static Vector256<byte> InRange(Vector256<byte> value, byte low, byte high)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(high, low);
        return Vector256.LessThanOrEqual(value - Vector256.Create(low), Vector256.Create((byte)(high - low)));
    }

    public static Vector128<byte> Shift(
        Vector128<byte> value, Vector128<byte> amounts, bool left, bool wrap)
    {
        var lanes = Vector128<byte>.Zero;
        for (var i = 0; i < Vector128<byte>.Count; i++)
        {
            var amount = amounts.GetElement(i);
            if (!wrap && amount >= 8)
            {
                throw new ArgumentOutOfRangeException(nameof(amounts), "byte lane shift exceeds 7");
            }

            var lane = value.GetElement(i);
            lanes = lanes.WithElement(i, left ? (byte)(lane << (amount & 7)) : (byte)(lane >> (amount & 7)));
        }

        return lanes;
    }

    public static Vector256<byte> Shift(
        Vector256<byte> value, Vector256<byte> amounts, bool left, bool wrap) =>
        Vector256.Create(
            Shift(value.GetLower(), amounts.GetLower(), left, wrap),
            Shift(value.GetUpper(), amounts.GetUpper(), left, wrap));

    public static Vector256<short> WidenU8(Vector128<byte> value) =>
        Vector256.WidenLower(Vector256.Create(value, Vector128<byte>.Zero)).AsInt16();

    public static Vector256<int> MultiplyAddAdjacent(Vector256<short> left, Vector256<short> right)
    {
        if (Avx2.IsSupported)
        {
            return Avx2.MultiplyAddAdjacent(left, right);
        }

        var lanes = Vector256<int>.Zero;
        for (var i = 0; i < Vector256<int>.Count; i++)
        {
            var even = i * 2;
            var odd = even + 1;
            lanes = lanes.WithElement(i, unchecked(left.GetElement(even) * right.GetElement(even)
                + left.GetElement(odd) * right.GetElement(odd)));
        }

        return lanes;
    }
}
