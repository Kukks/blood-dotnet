using System.Buffers.Binary;
using System.Text;

namespace Blood.Runtime;

public static class ManagedSupport
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    [ThreadStatic] private static int unwindDepth;

    public static Slice<byte> Utf8Slice(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return new Slice<byte>(bytes, 0, bytes.Length);
    }

    public static Slice<byte> Utf8SliceSub(string value, ulong start, ulong end)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        ValidateRange(bytes.Length, start, end);
        return new Slice<byte>(bytes, (int)start, (int)(end - start));
    }

    public static string Utf8String(Slice<byte> value)
    {
        var bytes = value.ToArray();
        return StrictUtf8.GetString(bytes);
    }

    public static string Utf8String(Buffer<byte> value) => Utf8String(value.IntoList());

    public static string Utf8String(List<byte> value)
    {
        return StrictUtf8.GetString(value.ToArray());
    }

    public static Slice<T> SliceSub<T>(Slice<T> value, ulong start, ulong end) => value.Sub(start, end);

    public static Slice<T> SliceSubArray<T>(T[] value, ulong start, ulong end)
    {
        ValidateRange(value.Length, start, end);
        return new Slice<T>(value, (int)start, (int)(end - start));
    }

    public static Slice<T> AsSlice<T>(T[] value) => new(value, 0, value.Length);

    public static Slice<T> BufferSlice<T>(Buffer<T> value, ulong start, ulong end) => value.Slice(start, end);

    public static void CopyFromSlice<T>(Buffer<T> target, ulong at, Slice<T> source, ulong from, ulong count)
    {
        var items = target.IntoList();
        var destination = checked((int)at);
        var sourceStart = checked((int)from);
        var length = checked((int)count);
        if (destination < 0 || sourceStart < 0 || length < 0
            || destination + length > items.Count || (ulong)sourceStart + count > (ulong)source.Len())
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        for (var i = 0; i < length; i++)
        {
            items[destination + i] = source.Get((ulong)(sourceStart + i));
        }
    }

    public static void CopyFromBuffer<T>(Buffer<T> target, ulong at, Buffer<T> source, ulong from, ulong count)
    {
        var sourceItems = source.IntoList();
        var items = target.IntoList();
        var destination = checked((int)at);
        var sourceStart = checked((int)from);
        var length = checked((int)count);
        if (destination < 0 || sourceStart < 0 || length < 0
            || destination + length > items.Count || sourceStart + length > sourceItems.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        var copy = sourceItems.GetRange(sourceStart, length);
        for (var i = 0; i < length; i++)
        {
            items[destination + i] = copy[i];
        }
    }

    public static void CopyWithin<T>(Buffer<T> target, ulong at, ulong from, ulong count)
    {
        CopyFromBuffer(target, at, target, from, count);
    }

    public static void CopyFromString(Buffer<byte> target, ulong at, string source, ulong from, ulong count)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        CopyFromArray(target, at, bytes, from, count);
    }

    public static void CopyFromArray<T>(Buffer<T> target, ulong at, T[] source, ulong from, ulong count)
    {
        var items = target.IntoList();
        var destination = checked((int)at);
        var sourceStart = checked((int)from);
        var length = checked((int)count);
        if (destination < 0 || sourceStart < 0 || length < 0
            || destination + length > items.Count || sourceStart + length > source.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        for (var i = 0; i < length; i++)
        {
            items[destination + i] = source[sourceStart + i];
        }
    }

    public static ulong WriteStdio(uint output, Slice<byte> bytes)
    {
        var stream = output == 2
            ? Console.OpenStandardError()
            : Console.OpenStandardOutput();
        var data = bytes.ToArray();
        stream.Write(data, 0, data.Length);
        stream.Flush();
        return (ulong)data.Length;
    }

    public static int FailEntry()
    {
        Console.Error.WriteLine("error: unhandled Blood error");
        return 1;
    }

    public static int UnwindBegin()
    {
        var previous = unwindDepth;
        if (unwindDepth < int.MaxValue) unwindDepth++;
        return previous;
    }

    public static void UnwindEnd(int previous) => unwindDepth = previous;

    public static string BufferUtf8String(Buffer<byte> value, ulong start, ulong end) =>
        Utf8String(value.Slice(start, end));

    public static string BufferStringPrefix(Buffer<byte> value, ulong length)
    {
        var items = value.IntoList();
        var count = checked((int)length);
        if (count < 0 || count > items.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        return StrictUtf8.GetString(items.ToArray(), 0, count);
    }

    public static ulong ArrayLength<T>(T[] value) => (ulong)value.Length;

    public static byte StrByte(string value, ulong index)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return bytes[checked((int)index)];
    }

    public static string StrFromChar(uint value) => char.ConvertFromUtf32(checked((int)value));

    public static string AppendByte(string value, byte item) => value + (char)item;

    public static string AppendCodePoint(string value, uint item) => value + StrFromChar(item);

    public static string AppendChar(string value, uint item) => AppendCodePoint(value, item);

    public static T[] RepeatArray<T>(T value, int count) => Helpers.RepeatArray(value, count);

    public static uint LoadU32Le(Slice<byte> value, ulong index)
    {
        var at = checked((int)index);
        if (at < 0 || at + 4 > (int)value.Len())
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        Span<byte> bytes = stackalloc byte[4];
        for (var i = 0; i < 4; i++)
        {
            bytes[i] = value.Get((ulong)(at + i));
        }

        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    public static uint LoadU32Le(Buffer<byte> value, ulong index) =>
        LoadU32Le(new Slice<byte>(value.IntoList(), 0, value.IntoList().Count), index);

    public static ulong LoadU64Le(Slice<byte> value, ulong index)
    {
        var at = checked((int)index);
        if (at < 0 || at + 8 > (int)value.Len())
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        Span<byte> bytes = stackalloc byte[8];
        for (var i = 0; i < 8; i++)
        {
            bytes[i] = value.Get((ulong)(at + i));
        }

        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }

    public static ulong LoadU64Le(Buffer<byte> value, ulong index) =>
        LoadU64Le(new Slice<byte>(value.IntoList(), 0, value.IntoList().Count), index);

    public static void StoreU16Le(Slice<byte> value, ulong index, ushort item)
    {
        var at = checked((int)index);
        if (at < 0 || at + 2 > (int)value.Len())
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        value.Set((ulong)at, (byte)item);
        value.Set((ulong)(at + 1), (byte)(item >> 8));
    }

    public static void StoreU16Le(Buffer<byte> value, ulong index, ushort item) =>
        StoreU16Le(new Slice<byte>(value.IntoList(), 0, value.IntoList().Count), index, item);

    public static void StoreU32Le(Slice<byte> value, ulong index, uint item)
    {
        var at = checked((int)index);
        if (at < 0 || at + 4 > (int)value.Len())
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        for (var i = 0; i < 4; i++)
        {
            value.Set((ulong)(at + i), (byte)(item >> (8 * i)));
        }
    }

    public static void StoreU32Le(Buffer<byte> value, ulong index, uint item) =>
        StoreU32Le(new Slice<byte>(value.IntoList(), 0, value.IntoList().Count), index, item);

    public static void StoreU64Le(Slice<byte> value, ulong index, ulong item)
    {
        var at = checked((int)index);
        if (at < 0 || at + 8 > (int)value.Len())
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        for (var i = 0; i < 8; i++)
        {
            value.Set((ulong)(at + i), (byte)(item >> (8 * i)));
        }
    }

    public static void StoreU64Le(Buffer<byte> value, ulong index, ulong item) =>
        StoreU64Le(new Slice<byte>(value.IntoList(), 0, value.IntoList().Count), index, item);

    private static void ValidateRange(int length, ulong start, ulong end)
    {
        if (start > end || end > (ulong)length)
        {
            throw new ArgumentOutOfRangeException(nameof(end), "slice out of bounds");
        }
    }
}
