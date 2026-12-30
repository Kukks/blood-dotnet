using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Blood.Runtime;

public sealed class Buffer<T>
{
    private readonly List<T> _items;

    public Buffer()
    {
        _items = [];
    }

    private Buffer(List<T> items)
    {
        _items = items;
    }

    public static Buffer<T> Filled(ulong count, T value)
    {
        var length = checked((int)count);
        var items = new List<T>(length);
        for (var i = 0; i < length; i++)
        {
            items.Add(value);
        }

        return new Buffer<T>(items);
    }

    public ulong Len() => (ulong)_items.Count;

    public T Get(ulong index) => _items[checked((int)index)];

    public T Take(ulong index)
    {
        var at = checked((int)index);
        var value = _items[at];
        _items[at] = default!;
        return value;
    }

    public void Set(ulong index, T value) => _items[checked((int)index)] = value;

    public void Push(T value) => _items.Add(value);

    public T Pop()
    {
        if (_items.Count == 0)
        {
            throw new InvalidOperationException("pop from empty buffer");
        }

        var last = _items.Count - 1;
        var value = _items[last];
        _items.RemoveAt(last);
        return value;
    }

    public void Truncate(ulong length)
    {
        var target = checked((int)length);
        if (target < _items.Count)
        {
            _items.RemoveRange(target, _items.Count - target);
        }
    }

    public void DropFrom(ulong start)
    {
        var at = checked((int)start);
        if (at < _items.Count)
        {
            _items.RemoveRange(at, _items.Count - at);
        }
    }

    public Slice<T> Slice(ulong start, ulong end)
    {
        var from = checked((int)start);
        var to = checked((int)end);
        if (from < 0 || to < from || to > _items.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(end));
        }

        return new Slice<T>(_items, from, to - from);
    }

    public List<T> IntoList() => _items;

    public void EnsureCapacity(ulong capacity) => Helpers.EnsureCapacity(_items, checked((int)capacity));

    public ref T At(ulong index) => ref CollectionsMarshal.AsSpan(_items)[checked((int)index)];
}

public sealed class Slice<T>
{
    private readonly IList<T> _source;
    private readonly int _offset;
    private readonly int _length;

    public Slice(IList<T> source, int offset, int length)
    {
        _source = source;
        _offset = offset;
        _length = length;
    }

    public ulong Len() => (ulong)_length;

    public T Get(ulong index) => _source[_offset + checked((int)index)];

    public void Set(ulong index, T value) => _source[_offset + checked((int)index)] = value;

    public ref T At(ulong index)
    {
        var at = _offset + checked((int)index);
        if (_source is T[] array)
        {
            return ref array[at];
        }

        if (_source is List<T> list)
        {
            return ref CollectionsMarshal.AsSpan(list)[at];
        }

        throw new InvalidOperationException("slice source does not expose addressable storage");
    }

    public Slice<T> Sub(ulong start, ulong end)
    {
        var from = checked((int)start);
        var to = checked((int)end);
        if (from < 0 || to < from || to > _length)
        {
            throw new ArgumentOutOfRangeException(nameof(end));
        }

        return new Slice<T>(_source, _offset + from, to - from);
    }

    public T[] ToArray()
    {
        var result = new T[_length];
        for (var i = 0; i < _length; i++)
        {
            result[i] = _source[_offset + i];
        }

        return result;
    }
}
