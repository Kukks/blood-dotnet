using System.Text;

namespace Blood.Runtime;

public sealed class Bytes
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly List<byte> _data;

    public Bytes()
    {
        _data = [];
    }

    private Bytes(List<byte> data)
    {
        _data = data;
    }

    public static Bytes with_capacity(ulong cap) => new(Helpers.NewList<byte>(checked((int)cap)));

    public static Bytes zeroed(ulong len)
    {
        var result = with_capacity(len);
        result.resize(len, 0);
        return result;
    }

    public static Bytes from_vec(List<byte> values) => new(values);

    public ulong len() => (ulong)_data.Count;
    public bool is_empty() => _data.Count == 0;
    public ulong cap() => (ulong)_data.Capacity;
    public void clear() => _data.Clear();

    public void truncate(ulong len)
    {
        if (len < (ulong)_data.Count)
        {
            _data.RemoveRange(checked((int)len), _data.Count - checked((int)len));
        }
    }

    public void resize(ulong newLen, byte fill) => Helpers.ResizeList(_data, checked((long)newLen), fill);

    public void grow(ulong want) => Helpers.EnsureCapacity(_data, checked((int)want));

    public void reserve(ulong spare) => grow(checked((ulong)_data.Count + spare));

    public ulong write_spare(ulong maxAdd, Action<SpareWriter> write)
    {
        var start = _data.Count;
        var cap = checked(start + checked((int)maxAdd));
        var writer = new SpareWriter(_data, start, cap);
        try
        {
            write(writer);
            var written = writer.Position;
            if (written < _data.Count)
            {
                _data.RemoveRange(written, _data.Count - written);
            }

            return (ulong)(written - start);
        }
        catch
        {
            if (start < _data.Count)
            {
                _data.RemoveRange(start, _data.Count - start);
            }

            throw;
        }
    }

    public byte[] view_of() => _data.ToArray();

    public byte[] view_range(ulong from, ulong to)
    {
        var (start, count) = Range(from, to);
        return _data.GetRange(start, count).ToArray();
    }

    public List<byte> into_vec() => _data;
    public string to_str() => StrictUtf8.GetString(_data.ToArray());
    public string into_str() => StrictUtf8.GetString(_data.ToArray());
    public string into_str_lossy() => Encoding.UTF8.GetString(_data.ToArray());

    public string to_str_range(ulong from, ulong to)
    {
        var (start, count) = Range(from, to);
        return StrictUtf8.GetString(_data.GetRange(start, count).ToArray());
    }

    public byte @byte(ulong index) => _data[checked((int)index)];
    public void set(ulong index, byte value) => _data[checked((int)index)] = value;
    public void push_byte(byte value) => Helpers.Push(_data, value);
    public void push_bytes(byte[] values) => Helpers.PushBytes(_data, values);
    public void push_bytes(List<byte> values) => Helpers.PushBytes(_data, values);
    public void push_str(string value) => push_bytes(Encoding.UTF8.GetBytes(value));

    public void push_str_range(string value, ulong from, ulong count)
    {
        var start = checked((int)from);
        var length = checked((int)count);
        push_str(value.Substring(start, length));
    }

    public void copy_from_slice(ulong at, byte[] source, ulong from, ulong count)
    {
        var destination = checked((int)at);
        var sourceStart = checked((int)from);
        var length = checked((int)count);
        if (destination < 0 || sourceStart < 0 || length < 0
            || destination + length > _data.Count || sourceStart + length > source.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        for (var i = 0; i < length; i++)
        {
            _data[destination + i] = source[sourceStart + i];
        }
    }

    public void copy_from_str(ulong at, string source, ulong from, ulong count)
    {
        copy_from_slice(at, Encoding.UTF8.GetBytes(source), from, count);
    }

    public void copy_within(ulong destination, ulong source, ulong count)
    {
        var target = checked((int)destination);
        var start = checked((int)source);
        var length = checked((int)count);
        if (target < 0 || start < 0 || length < 0
            || target + length > _data.Count || start + length > _data.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        var copy = _data.GetRange(start, length);
        _data.RemoveRange(target, length);
        _data.InsertRange(target, copy);
    }

    public void consume(ulong count)
    {
        var amount = checked((int)count);
        if (amount < 0 || amount > _data.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        _data.RemoveRange(0, amount);
    }

    public void zeroize()
    {
        for (var i = 0; i < _data.Count; i++)
        {
            _data[i] = 0;
        }
    }

    public void truncate_zeroize(ulong len)
    {
        var target = checked((int)len);
        if (target < _data.Count)
        {
            for (var i = target; i < _data.Count; i++)
            {
                _data[i] = 0;
            }

            _data.RemoveRange(target, _data.Count - target);
        }
    }

    public void push_u16_le(ushort value) => PushUInt(value, 2, littleEndian: true);
    public void push_u24_le(uint value) => PushUInt(value, 3, littleEndian: true);
    public void push_u32_le(uint value) => PushUInt(value, 4, littleEndian: true);
    public void push_u64_le(ulong value) => PushUInt(value, 8, littleEndian: true);
    public void push_u16_be(ushort value) => PushUInt(value, 2, littleEndian: false);
    public void push_u24_be(uint value) => PushUInt(value, 3, littleEndian: false);
    public void push_u32_be(uint value) => PushUInt(value, 4, littleEndian: false);
    public void push_u64_be(ulong value) => PushUInt(value, 8, littleEndian: false);

    public void put_u16_le(ulong at, ushort value) => PutUInt(at, value, 2, littleEndian: true);
    public void put_u24_le(ulong at, uint value) => PutUInt(at, value, 3, littleEndian: true);
    public void put_u32_le(ulong at, uint value) => PutUInt(at, value, 4, littleEndian: true);
    public void put_u64_le(ulong at, ulong value) => PutUInt(at, value, 8, littleEndian: true);
    public void put_u16_be(ulong at, ushort value) => PutUInt(at, value, 2, littleEndian: false);
    public void put_u24_be(ulong at, uint value) => PutUInt(at, value, 3, littleEndian: false);
    public void put_u32_be(ulong at, uint value) => PutUInt(at, value, 4, littleEndian: false);
    public void put_u64_be(ulong at, ulong value) => PutUInt(at, value, 8, littleEndian: false);

    private (int Start, int Count) Range(ulong from, ulong to)
    {
        var start = checked((int)from);
        var end = checked((int)to);
        if (start < 0 || end < start || end > _data.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(to));
        }

        return (start, end - start);
    }

    private void PushUInt(ulong value, int width, bool littleEndian) =>
        Helpers.AppendUInt(_data, value, width, littleEndian);

    private void PutUInt(ulong at, ulong value, int width, bool littleEndian)
    {
        var start = checked((int)at);
        if (start > _data.Count - width)
        {
            throw new ArgumentOutOfRangeException(nameof(at));
        }

        for (var i = 0; i < width; i++)
        {
            _data[start + i] = Helpers.IntegerByte(value, i, width, littleEndian);
        }
    }
}

public sealed class SpareWriter
{
    private readonly List<byte> _data;
    private readonly int _start;
    private readonly int _cap;

    internal SpareWriter(List<byte> data, int start, int cap)
    {
        _data = data;
        _start = start;
        _cap = cap;
        Position = start;
        Helpers.EnsureCapacity(_data, cap);
    }

    internal int Position { get; private set; }

    public ulong written_len() => (ulong)(Position - _start);
    public ulong total_len() => (ulong)Position;
    public ulong remaining() => (ulong)(_cap - Position);
    public ulong capacity() => (ulong)(_cap - _start);

    public void push(byte value)
    {
        EnsureRemaining(1);
        WriteAt(Position++, value);
    }

    public void push_bytes(byte[] source)
    {
        EnsureRemaining(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            WriteAt(Position++, source[i]);
        }
    }

    public void push_bytes(List<byte> source)
    {
        EnsureRemaining(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            WriteAt(Position++, source[i]);
        }
    }

    public void fill(byte value, ulong count)
    {
        var length = checked((int)count);
        EnsureRemaining(length);
        for (var i = 0; i < length; i++)
        {
            WriteAt(Position++, value);
        }
    }

    public void push_xor(byte[] first, byte[] second)
    {
        if (first.Length != second.Length)
        {
            throw new ArgumentException("push_xor inputs must have equal lengths");
        }

        EnsureRemaining(first.Length);
        for (var i = 0; i < first.Length; i++)
        {
            WriteAt(Position++, (byte)(first[i] ^ second[i]));
        }
    }

    public void push_with(ulong count, Func<byte> next)
    {
        var length = checked((int)count);
        EnsureRemaining(length);
        var end = Position + length;
        for (var i = 0; i < length; i++)
        {
            WriteAt(Position + i, next());
        }

        Position = end;
    }

    public void copy_within(ulong distance, ulong count)
    {
        var dist = checked((int)distance);
        var length = checked((int)count);
        if (dist <= 0 || dist > Position)
        {
            throw new ArgumentOutOfRangeException(nameof(distance));
        }

        EnsureRemaining(length);
        for (var i = 0; i < length; i++)
        {
            WriteAt(Position, ReadAt(Position - dist));
            Position++;
        }
    }

    public byte @byte_at(ulong index)
    {
        var at = checked((int)index);
        if (at < 0 || at >= Position)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return ReadAt(at);
    }

    public byte last_byte()
    {
        if (Position <= 0)
        {
            throw new InvalidOperationException("last_byte on an empty SpareWriter");
        }

        return ReadAt(Position - 1);
    }

    public byte[] written() => Slice(_start, Position);
    public byte[] history() => Slice(0, Position);

    private void EnsureRemaining(int amount)
    {
        if (amount < 0 || Position + amount > _cap)
        {
            throw new InvalidOperationException("SpareWriter bounds check failed");
        }
    }

    private void WriteAt(int index, byte value)
    {
        if (index == _data.Count)
        {
            _data.Add(value);
        }
        else
        {
            _data[index] = value;
        }
    }

    private byte ReadAt(int index) => _data[index];

    private byte[] Slice(int from, int to)
    {
        var slice = new byte[to - from];
        _data.CopyTo(from, slice, 0, slice.Length);
        return slice;
    }
}
