namespace Blood.Runtime;

public static class Numeric
{
    public static byte SaturatingAdd(byte a, byte b) => (byte)Math.Min(byte.MaxValue, a + b);
    public static byte SaturatingSub(byte a, byte b) => a < b ? (byte)0 : (byte)(a - b);
    public static byte SaturatingMul(byte a, byte b) => (byte)Math.Min(byte.MaxValue, a * b);

    public static sbyte SaturatingAdd(sbyte a, sbyte b) => (sbyte)Math.Clamp((int)a + b, sbyte.MinValue, sbyte.MaxValue);
    public static sbyte SaturatingSub(sbyte a, sbyte b) => (sbyte)Math.Clamp((int)a - b, sbyte.MinValue, sbyte.MaxValue);
    public static sbyte SaturatingMul(sbyte a, sbyte b) => (sbyte)Math.Clamp((int)a * b, sbyte.MinValue, sbyte.MaxValue);

    public static ushort SaturatingAdd(ushort a, ushort b) => (ushort)Math.Min(ushort.MaxValue, a + b);
    public static ushort SaturatingSub(ushort a, ushort b) => a < b ? (ushort)0 : (ushort)(a - b);
    public static ushort SaturatingMul(ushort a, ushort b) => (ushort)Math.Min(ushort.MaxValue, (uint)a * b);

    public static short SaturatingAdd(short a, short b) => (short)Math.Clamp((int)a + b, short.MinValue, short.MaxValue);
    public static short SaturatingSub(short a, short b) => (short)Math.Clamp((int)a - b, short.MinValue, short.MaxValue);
    public static short SaturatingMul(short a, short b) => (short)Math.Clamp((int)a * b, short.MinValue, short.MaxValue);

    public static uint SaturatingAdd(uint a, uint b) => uint.MaxValue - a < b ? uint.MaxValue : a + b;
    public static uint SaturatingSub(uint a, uint b) => a < b ? 0U : a - b;
    public static uint SaturatingMul(uint a, uint b) => b != 0 && a > uint.MaxValue / b ? uint.MaxValue : a * b;

    public static int SaturatingAdd(int a, int b) => (int)Math.Clamp((long)a + b, int.MinValue, int.MaxValue);
    public static int SaturatingSub(int a, int b) => (int)Math.Clamp((long)a - b, int.MinValue, int.MaxValue);
    public static int SaturatingMul(int a, int b) => (int)Math.Clamp((long)a * b, int.MinValue, int.MaxValue);

    public static ulong SaturatingAdd(ulong a, ulong b) => ulong.MaxValue - a < b ? ulong.MaxValue : a + b;
    public static ulong SaturatingSub(ulong a, ulong b) => a < b ? 0UL : a - b;
    public static ulong SaturatingMul(ulong a, ulong b) => b != 0 && a > ulong.MaxValue / b ? ulong.MaxValue : a * b;

    public static long SaturatingAdd(long a, long b)
    {
        try
        {
            return checked(a + b);
        }
        catch (OverflowException)
        {
            return b > 0 ? long.MaxValue : long.MinValue;
        }
    }

    public static long SaturatingSub(long a, long b)
    {
        try
        {
            return checked(a - b);
        }
        catch (OverflowException)
        {
            return b < 0 ? long.MaxValue : long.MinValue;
        }
    }

    public static long SaturatingMul(long a, long b)
    {
        try
        {
            return checked(a * b);
        }
        catch (OverflowException)
        {
            return (a < 0) == (b < 0) ? long.MaxValue : long.MinValue;
        }
    }
}
