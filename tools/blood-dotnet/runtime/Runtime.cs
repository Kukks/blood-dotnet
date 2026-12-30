using System.Globalization;
using System.Collections;
using System.Buffers;
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace Blood.Runtime;

public readonly struct UnitValue
{
}

public enum Ordering
{
    Less,
    Equal,
    Greater,
}

public sealed class BloodException : Exception
{
    public object? Payload { get; }

    public BloodException(object? payload)
        : base(payload as string ?? payload?.ToString() ?? "")
    {
        Payload = payload;
    }
}

public readonly struct Option<T>
{
    public bool IsSome { get; }
    public T Value { get; }

    private Option(bool isSome, T value)
    {
        IsSome = isSome;
        Value = value;
    }

    public static Option<T> Some(T value) => new(true, value);
    public static Option<T> None => default;
}

public readonly struct Result<T, E>
{
    public bool IsOk { get; }
    public T Value { get; }
    public E Error { get; }

    private Result(bool isOk, T value, E error)
    {
        IsOk = isOk;
        Value = value;
        Error = error;
    }

    public static Result<T, E> Ok(T value) => new(true, value, default!);
    public static Result<T, E> Err(E error) => new(false, default!, error);
}

public sealed class BloodMap<TKey, TValue>
{
    private readonly List<KeyValuePair<TKey, TValue>> _items = [];

    public void insert(TKey key, TValue value)
    {
        for (var i = 0; i < _items.Count; i++)
        {
            if (Helpers.ValueEquals(_items[i].Key, key))
            {
                _items[i] = new KeyValuePair<TKey, TValue>(key, value);
                return;
            }
        }

        Helpers.Push(_items, new KeyValuePair<TKey, TValue>(key, value));
    }

    public Option<TValue> get_cloned(TKey key)
    {
        foreach (var item in _items)
        {
            if (Helpers.ValueEquals(item.Key, key))
            {
                return Option<TValue>.Some(Helpers.Clone(item.Value));
            }
        }

        return Option<TValue>.None;
    }

    public Option<TValue> get(TKey key)
    {
        foreach (var item in _items)
        {
            if (Helpers.ValueEquals(item.Key, key))
            {
                return Option<TValue>.Some(item.Value);
            }
        }

        return Option<TValue>.None;
    }

    public bool contains_key(TKey key) =>
        _items.Any(item => Helpers.ValueEquals(item.Key, key));

    public ulong len() => (ulong)_items.Count;
}

internal interface IBloodSet
{
    int Count { get; }
    object? ItemAt(int index);
}

public sealed class BloodSet<T> : IBloodSet
{
    private readonly List<T> _items = [];

    int IBloodSet.Count => _items.Count;
    object? IBloodSet.ItemAt(int index) => _items[index];

    public ulong len() => (ulong)_items.Count;
    public bool is_empty() => _items.Count == 0;
    public ulong capacity() => (ulong)_items.Capacity;
    public void clear() => _items.Clear();

    public void reserve(ulong additional) =>
        Helpers.EnsureCapacity(_items, checked((int)((ulong)_items.Count + additional)));

    public bool contains(T value) => IndexOf(value) >= 0;

    public bool insert(T value)
    {
        if (IndexOf(value) >= 0)
        {
            return false;
        }

        Helpers.Push(_items, value);
        return true;
    }

    public bool remove(T value)
    {
        var index = IndexOf(value);
        if (index < 0)
        {
            return false;
        }

        var last = _items.Count - 1;
        _items[index] = _items[last];
        _items.RemoveAt(last);
        return true;
    }

    public bool shift_remove(T value)
    {
        var index = IndexOf(value);
        if (index < 0)
        {
            return false;
        }

        _items.RemoveAt(index);
        return true;
    }

    public List<T> items() => Helpers.Slice(_items, 0, _items.Count);
    public T[] items_view() => _items.ToArray();

    public void for_each(Action<T> action)
    {
        foreach (var item in _items)
        {
            action(item);
        }
    }

    public void retain(Func<T, bool> keep)
    {
        var kept = new List<T>();
        foreach (var item in _items)
        {
            if (keep(item))
            {
                kept.Add(item);
            }
        }

        _items.Clear();
        _items.AddRange(kept);
    }

    private int IndexOf(T value)
    {
        for (var i = 0; i < _items.Count; i++)
        {
            if (Helpers.ValueEquals(_items[i], value))
            {
                return i;
            }
        }

        return -1;
    }
}

public sealed class CaptureCell
{
    public object? Value;

    public CaptureCell(object? value)
    {
        Value = value;
    }
}

public sealed class ByteSlice
{
    private readonly byte[]? _buffer;
    private readonly List<byte>? _list;

    public int Offset { get; }
    public int Length { get; }

    public ByteSlice(byte[] buffer, int offset, int length)
    {
        _buffer = buffer;
        Offset = offset;
        Length = length;
    }

    private ByteSlice(List<byte> list, int offset, int length)
    {
        _list = list;
        Offset = offset;
        Length = length;
    }

    public static ByteSlice FromList(List<byte> list, int offset, int length) =>
        new(list, offset, length);

    // ILVerify rejects returning even an array-backed Span from a method.
    internal void GetSpan(out Span<byte> span) => span = _buffer is not null
        ? _buffer.AsSpan(Offset, Length)
        : CollectionsMarshal.AsSpan(_list).Slice(Offset, Length);

    public byte Read(int index)
    {
        GetSpan(out var span);
        return span[index];
    }

    public void Write(int index, byte value)
    {
        GetSpan(out var span);
        span[index] = value;
    }

    public byte[] ToArray()
    {
        GetSpan(out var span);
        return span.ToArray();
    }

    public ByteSlice Subslice(int offset, int length)
    {
        GetSpan(out var span);
        _ = span.Slice(offset, length);
        return _buffer is not null
            ? new ByteSlice(_buffer, Offset + offset, length)
            : new ByteSlice(_list!, Offset + offset, length);
    }
}

public sealed class ListSlice<T>
{
    public List<T> Source { get; }
    public int Offset { get; }
    public int Count { get; }

    public ListSlice(List<T> source, int offset, int count)
    {
        Source = source;
        Offset = offset;
        Count = count;
    }

    public T this[int index]
    {
        get => CollectionsMarshal.AsSpan(Source).Slice(Offset, Count)[index];
        set => CollectionsMarshal.AsSpan(Source).Slice(Offset, Count)[index] = value;
    }
}

public static class Helpers
{
    public static readonly byte[] HexValues = BuildHexValues();

    private static byte[] BuildHexValues()
    {
        var values = new byte[256];
        Array.Fill(values, (byte)255);
        for (var digit = 0; digit < 10; digit++)
        {
            values['0' + digit] = (byte)digit;
        }

        for (var digit = 0; digit < 6; digit++)
        {
            values['A' + digit] = (byte)(10 + digit);
            values['a' + digit] = (byte)(10 + digit);
        }

        return values;
    }

    public static T Clone<T>(T value) => (T?)DeepCloneValue(value)!;

    public static string ReplaceString(string replacement, StringBuilder place)
    {
        var old = place.ToString();
        place.Clear().Append(replacement);
        return old;
    }

    public static ref T MutableItem<T>(List<T> items, int index) => ref CollectionsMarshal.AsSpan(items)[index];

    public static T Replace<T>(ref T place, T value)
    {
        var old = place;
        place = value;
        return old;
    }

    private static object? DeepCloneValue(object? value)
    {
        if (value is null)
        {
            return null;
        }

        var type = value.GetType();
        if (type.IsPrimitive || type.IsEnum || value is string or decimal or DateTime or Guid)
        {
            return value;
        }

        if (value is Array array)
        {
            var copy = Array.CreateInstance(type.GetElementType()!, array.Length);
            for (var i = 0; i < array.Length; i++)
            {
                copy.SetValue(DeepCloneValue(array.GetValue(i)), i);
            }

            return copy;
        }

        if (value is IDictionary dictionary)
        {
            var copy = (IDictionary)Activator.CreateInstance(type, nonPublic: true)!;
            foreach (DictionaryEntry entry in dictionary)
            {
                copy.Add(DeepCloneValue(entry.Key)!, DeepCloneValue(entry.Value));
            }

            return copy;
        }

        if (value is IList list)
        {
            var copy = (IList)Activator.CreateInstance(type, nonPublic: true)!;
            foreach (var item in list)
            {
                copy.Add(DeepCloneValue(item));
            }

            return copy;
        }

        var clone = type.IsValueType
            ? value
            : RuntimeHelpers.GetUninitializedObject(type);
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                field.SetValue(clone, DeepCloneValue(field.GetValue(value)));
            }
        }

        return clone;
    }

    public static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    public static object? ErrorPayload(Exception exception) =>
        exception is BloodException blood ? blood.Payload : exception;

    public static void PushString(StringBuilder builder, string value) =>
        builder.Append(value);

    public static void PushByte(StringBuilder builder, byte value)
    {
        if (value > 0x7f)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "str.push_byte requires ASCII");
        }

        builder.Append((char)value);
    }

    public static void PushU64(StringBuilder builder, ulong value) =>
        builder.Append(value.ToString(CultureInfo.InvariantCulture));

    public static void SetString(StringBuilder builder, string value)
    {
        builder.Clear();
        builder.Append(value);
    }

    private static ulong _uniqueId;
    public static ulong NextUniqueId() => Interlocked.Increment(ref _uniqueId);

    public static ulong Fnv1a(byte[] data) => Fnv1aFrom(14695981039346656037UL, data);

    public static ulong Fnv1a(List<byte> data) => Fnv1a(data.ToArray());

    public static ulong Fnv1aFrom(ulong start, byte[] data)
    {
        var hash = start;
        foreach (var value in data)
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }

        return hash;
    }

    public static ulong Fnv1aFrom(ulong start, List<byte> data) => Fnv1aFrom(start, data.ToArray());

    public static ulong DecimalLen(ulong value) =>
        value == 0 ? 1UL : (ulong)value.ToString(CultureInfo.InvariantCulture).Length;

    public static ulong WriteDecimal(ByteSlice output, ulong at, ulong value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        var start = checked((int)Math.Min(at, (ulong)output.Length));
        for (var i = 0; i < text.Length && start + i < output.Length; i++)
        {
            output.Write(start + i, (byte)text[i]);
        }

        return at + (ulong)text.Length;
    }

    public static ByteSlice SliceByteView(byte[] values, long start, long end)
    {
        var offset = checked((int)Math.Clamp(start, 0, values.Length));
        var finish = checked((int)Math.Clamp(end, offset, values.Length));
        return new ByteSlice(values, offset, finish - offset);
    }

    public static ByteSlice SliceByteView(List<byte> values, long start, long end)
    {
        var offset = checked((int)Math.Clamp(start, 0, values.Count));
        var finish = checked((int)Math.Clamp(end, offset, values.Count));
        return ByteSlice.FromList(values, offset, finish - offset);
    }

    public static ByteSlice SliceByteView(ByteSlice values, long start, long end)
    {
        var offset = checked((int)Math.Clamp(start, 0, values.Length));
        var finish = checked((int)Math.Clamp(end, offset, values.Length));
        return values.Subslice(offset, finish - offset);
    }

    public static ByteSlice AsByteSlice(byte[] values) => new(values, 0, values.Length);
    public static ByteSlice AsByteSlice(List<byte> values) => ByteSlice.FromList(values, 0, values.Count);

    public static bool ByteSliceEquals(ByteSlice left, ByteSlice right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (left.Read(i) != right.Read(i))
            {
                return false;
            }
        }

        return true;
    }

    public static byte ByteGet(ByteSlice values, long index) =>
        values.Read(checked((int)index));

    public static void ByteSet(ByteSlice values, long index, byte value) =>
        values.Write(checked((int)index), value);

    public static ulong ByteSliceLength(ByteSlice values) => (ulong)values.Length;

    public static ulong CopyBytes(ByteSlice destination, ByteSlice source)
    {
        var count = Math.Min(destination.Length, source.Length);
        source.GetSpan(out var from);
        destination.GetSpan(out var to);
        from[..count].CopyTo(to);
        return (ulong)count;
    }

    public static ulong HashValue<T>(T value) => HashObject(value);

    public static bool ValueEquals<T>(T left, T right) => ObjectEquals(left, right);

    public static Ordering CompareValue<T>(T left, T right) => ObjectCompare(left, right);

    public static bool IsUnordered<T>(T value) =>
        value is float single && float.IsNaN(single)
        || value is double pair && double.IsNaN(pair);

    private static ulong HashObject(object? value)
    {
        if (value is null)
        {
            return 14695981039346656037UL;
        }

        if (value is string text)
        {
            return Fnv1a(Encoding.UTF8.GetBytes(text));
        }

        if (value.GetType().IsEnum)
        {
            var raw = Convert.ToUInt64(value, CultureInfo.InvariantCulture);
            return unchecked((14695981039346656037UL ^ raw) * 1099511628211UL);
        }

        if (value is bool flag)
        {
            return unchecked((14695981039346656037UL ^ (flag ? 1UL : 0UL)) * 1099511628211UL);
        }

        if (value is IConvertible convertible && value.GetType().IsPrimitive)
        {
            var raw = convertible.ToUInt64(CultureInfo.InvariantCulture);
            return unchecked((14695981039346656037UL ^ raw) * 1099511628211UL);
        }

        if (value is IBloodSet set)
        {
            var setHash = 14695981039346656037UL;
            for (var i = 0; i < set.Count; i++)
            {
                var itemHash = HashObject(set.ItemAt(i));
                setHash ^= itemHash + 0x9e3779b97f4a7c15UL + (setHash << 6) + (setHash >> 2);
            }

            return setHash;
        }

        if (value is IEnumerable sequence)
        {
            var hash = 14695981039346656037UL;
            foreach (var item in sequence)
            {
                hash = unchecked((hash ^ HashObject(item)) * 1099511628211UL);
            }

            return hash;
        }

        var objectHash = 14695981039346656037UL;
        foreach (var field in InstanceFields(value.GetType()))
        {
            objectHash = unchecked((objectHash ^ HashObject(field.GetValue(value))) * 1099511628211UL);
        }

        return objectHash;
    }

    private static bool ObjectEquals(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null || left.GetType() != right.GetType())
        {
            return false;
        }

        var type = left.GetType();
        if (type.IsPrimitive || type.IsEnum || left is string or decimal or DateTime or Guid)
        {
            return left.Equals(right);
        }

        if (left is IBloodSet leftSet && right is IBloodSet rightSet)
        {
            if (leftSet.Count != rightSet.Count)
            {
                return false;
            }

            for (var i = 0; i < leftSet.Count; i++)
            {
                var found = false;
                for (var j = 0; j < rightSet.Count; j++)
                {
                    if (ObjectEquals(leftSet.ItemAt(i), rightSet.ItemAt(j)))
                    {
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    return false;
                }
            }

            return true;
        }

        if (left is IEnumerable leftSequence && right is IEnumerable rightSequence)
        {
            var leftEnumerator = leftSequence.GetEnumerator();
            var rightEnumerator = rightSequence.GetEnumerator();
            while (true)
            {
                var hasLeft = leftEnumerator.MoveNext();
                var hasRight = rightEnumerator.MoveNext();
                if (hasLeft != hasRight)
                {
                    return false;
                }

                if (!hasLeft)
                {
                    return true;
                }

                if (!ObjectEquals(leftEnumerator.Current, rightEnumerator.Current))
                {
                    return false;
                }
            }
        }

        foreach (var field in InstanceFields(type))
        {
            if (!ObjectEquals(field.GetValue(left), field.GetValue(right)))
            {
                return false;
            }
        }

        return true;
    }

    private static Ordering ObjectCompare(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return Ordering.Equal;
        }

        if (left is null)
        {
            return Ordering.Less;
        }

        if (right is null)
        {
            return Ordering.Greater;
        }

        if (left is string leftText && right is string rightText)
        {
            return CompareInt(string.CompareOrdinal(leftText, rightText));
        }

        if (left is bool leftBool && right is bool rightBool)
        {
            return CompareInt(leftBool.CompareTo(rightBool));
        }

        if (left.GetType().IsEnum && right.GetType().IsEnum && left.GetType() == right.GetType())
        {
            return CompareInt(Convert.ToUInt64(left, CultureInfo.InvariantCulture)
                .CompareTo(Convert.ToUInt64(right, CultureInfo.InvariantCulture)));
        }

        if (left.GetType().IsPrimitive && right.GetType().IsPrimitive)
        {
            return CompareInt(Convert.ToDecimal(left, CultureInfo.InvariantCulture)
                .CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture)));
        }

        if (left is IEnumerable leftSequence && right is IEnumerable rightSequence)
        {
            var leftEnumerator = leftSequence.GetEnumerator();
            var rightEnumerator = rightSequence.GetEnumerator();
            while (true)
            {
                var hasLeft = leftEnumerator.MoveNext();
                var hasRight = rightEnumerator.MoveNext();
                if (hasLeft != hasRight)
                {
                    return hasLeft ? Ordering.Greater : Ordering.Less;
                }

                if (!hasLeft)
                {
                    return Ordering.Equal;
                }

                var itemOrder = ObjectCompare(leftEnumerator.Current, rightEnumerator.Current);
                if (itemOrder != Ordering.Equal)
                {
                    return itemOrder;
                }
            }
        }

        foreach (var field in InstanceFields(left.GetType()))
        {
            var fieldOrder = ObjectCompare(field.GetValue(left), field.GetValue(right));
            if (fieldOrder != Ordering.Equal)
            {
                return fieldOrder;
            }
        }

        return Ordering.Equal;
    }

    private static IEnumerable<FieldInfo> InstanceFields(Type type)
    {
        var fields = new List<FieldInfo>();
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            fields.AddRange(current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        }

        fields.Reverse();
        return fields;
    }

    private static Ordering CompareInt(int value) =>
        value < 0 ? Ordering.Less : value > 0 ? Ordering.Greater : Ordering.Equal;

    public static string ToStr(object? value)
    {
        return value switch
        {
            null => "",
            bool b => b ? "true" : "false",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
    }

    public static string JoinStrings(string[] parts)
    {
        return string.Concat(parts);
    }

    public static List<string> SplitString(string value, string separator)
    {
        return new List<string>(value.Split(separator, StringSplitOptions.None));
    }

    public static bool StringContains(string value, string needle) => value.Contains(needle, StringComparison.Ordinal);
    public static bool StringStartsWith(string value, string needle) => value.StartsWith(needle, StringComparison.Ordinal);
    public static bool StringEndsWith(string value, string needle) => value.EndsWith(needle, StringComparison.Ordinal);

    public static T Pop<T>(List<T> values)
    {
        if (values.Count == 0)
        {
            throw new InvalidOperationException("pop from empty list");
        }

        var index = values.Count - 1;
        var value = values[index];
        values.RemoveAt(index);
        return value;
    }

    public static Option<T> TryPop<T>(List<T> values) =>
        values.Count == 0 ? Option<T>.None : Option<T>.Some(Pop(values));

    public static Option<T> Get<T>(List<T> values, long index)
    {
        if (index < 0 || index >= values.Count)
        {
            return Option<T>.None;
        }

        return Option<T>.Some(values[(int)index]);
    }

    public static T Index<T>(List<T> values, long index)
    {
        return values[checked((int)index)];
    }

    public static List<T> Slice<T>(List<T> values, long start, long end)
    {
        if (start < 0 || end < start || end > values.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(end), "slice out of bounds");
        }

        var result = values.GetRange((int)start, (int)(end - start));
        ChargeAllocation<T>(result.Capacity);
        return result;
    }

    public static ListSlice<T> ListSlice<T>(List<T> values, long start, long end)
    {
        if (start < 0 || end < start || end > values.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(end), "slice out of bounds");
        }

        return new ListSlice<T>(values, (int)start, (int)(end - start));
    }

    public static void SortRange<T>(List<T> values, int offset, int count, Func<T, T, Ordering> compare)
    {
        values.Sort(offset, count, Comparer<T>.Create((left, right) => (int)compare(left, right) - 1));
    }

    public static void SortSlice<T>(ListSlice<T> slice, Func<T, T, Ordering> compare) =>
        SortRange(slice.Source, slice.Offset, slice.Count, compare);

    public static T[] ViewRange<T>(List<T> values, long start, long end)
    {
        if (start < 0 || end < start || end > values.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(end), "slice out of bounds");
        }

        return values.GetRange((int)start, (int)(end - start)).ToArray();
    }

    public static void TruncateList<T>(List<T> values, long newLength)
    {
        if (newLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newLength));
        }

        if (newLength < values.Count)
        {
            values.RemoveRange((int)newLength, values.Count - (int)newLength);
        }
    }

    public static void ConsumeList<T>(List<T> values, long count)
    {
        if (count < 0 || count > values.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        values.RemoveRange(0, (int)count);
    }

    public static void CopyWithinList<T>(List<T> values, long destination, long source, long count)
    {
        var target = checked((int)destination);
        var start = checked((int)source);
        var length = checked((int)count);
        if (target < 0 || start < 0 || length < 0
            || target + length > values.Count || start + length > values.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        var copy = values.GetRange(start, length);
        values.RemoveRange(target, length);
        values.InsertRange(target, copy);
    }

    public static void ResizeList<T>(List<T> values, long newLength, T fill)
    {
        if (newLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newLength));
        }

        var target = checked((int)newLength);
        if (target < values.Count)
        {
            values.RemoveRange(target, values.Count - target);
        }

        EnsureCapacity(values, target);
        while (values.Count < target)
        {
            values.Add(fill);
        }
    }

    public static T[] RepeatArray<T>(T value, int count)
    {
        var result = new T[count];
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() || value is string)
        {
            Array.Fill(result, value);
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                result[i] = Clone(value);
            }
        }
        return result;
    }

    public static List<T> Filled<T>(long count, T value)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        var values = NewList<T>(checked((int)count));
        for (var i = 0; i < count; i++)
        {
            values.Add(value);
        }

        return values;
    }

    public static List<T> NewList<T>(int capacity)
    {
        var values = new List<T>(capacity);
        ChargeAllocation<T>(values.Capacity);
        return values;
    }

    internal static void EnsureCapacity<T>(List<T> values, int minimum)
    {
        if (minimum > values.Capacity)
        {
            ChargeAllocation<T>(values.EnsureCapacity(minimum));
        }
    }

    public static void Push<T>(List<T> values, T value)
    {
        EnsureCapacity(values, checked(values.Count + 1));
        values.Add(value);
    }

    public static void PushBytes(List<byte> target, byte[] source) =>
        AppendBytes(target, source);

    public static void PushBytes(List<byte> target, List<byte> source)
    {
        EnsureCapacity(target, checked(target.Count + source.Count));
        target.AddRange(source);
    }

    public static void PushBytes(List<byte> target, ByteSlice source)
    {
        source.GetSpan(out var bytes);
        AppendBytes(target, bytes);
    }

    public static void PushStr(List<byte> target, string value) =>
        AppendBytes(target, Encoding.UTF8.GetBytes(value));

    public static T[] SliceArray<T>(T[] values, long start, long end)
    {
        if (start < 0 || end < start || end > values.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(end), "slice out of bounds");
        }

        var result = new T[end - start];
        Array.Copy(values, start, result, 0, result.Length);
        return result;
    }

    public static string SliceString(string value, long start, long end)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (start < 0 || end < start || end > bytes.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(end), "slice out of bounds");
        }

        return new UTF8Encoding(false, true).GetString(bytes, (int)start, (int)(end - start));
    }

    public static Option<T> Some<T>(T value) => Option<T>.Some(value);
    public static Option<T> None<T>() => Option<T>.None;
    public static T UnwrapOr<T>(Option<T> option, T fallback) => option.IsSome ? option.Value : fallback;
    public static T UnwrapOption<T>(Option<T> option) =>
        option.IsSome ? option.Value : throw new InvalidOperationException("unwrapped None");
    public static bool OptionIsSome<T>(Option<T> option) => option.IsSome;
    public static T OptionValue<T>(Option<T> option) => option.Value;

    public static Result<T, E> Ok<T, E>(T value) => Result<T, E>.Ok(value);
    public static Result<T, E> Err<T, E>(E error) => Result<T, E>.Err(error);
    public static bool ResultIsOk<T, E>(Result<T, E> result) => result.IsOk;
    public static T ResultValue<T, E>(Result<T, E> result) => result.Value;
    public static E ResultError<T, E>(Result<T, E> result) => result.Error;
    public static Option<T> ResultOk<T, E>(Result<T, E> result) =>
        result.IsOk ? Option<T>.Some(result.Value) : Option<T>.None;
    public static Option<E> ResultErr<T, E>(Result<T, E> result) =>
        result.IsOk ? Option<E>.None : Option<E>.Some(result.Error);

    public static T Unwrap<T, E>(Result<T, E> result)
    {
        if (!result.IsOk)
        {
            throw new InvalidOperationException("unwrapped Err");
        }

        return result.Value;
    }

    public static int TryParseI64(string value, out long result, out ulong at)
    {
        result = 0;
        at = 0;
        if (value.Length == 0)
        {
            return 1;
        }

        var start = value[0] is '+' or '-' ? 1 : 0;
        if (start == value.Length)
        {
            at = (ulong)start;
            return 1;
        }

        for (var i = start; i < value.Length; i++)
        {
            if (!char.IsAsciiDigit(value[i]))
            {
                at = (ulong)i;
                return 1;
            }
        }

        return long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result) ? 0 : 2;
    }

    public static int TryParseU64(string value, out ulong result, out ulong at)
    {
        result = 0;
        at = 0;
        if (value.Length == 0)
        {
            return 1;
        }

        var start = value[0] == '+' ? 1 : 0;
        if (start == value.Length)
        {
            at = (ulong)start;
            return 1;
        }

        for (var i = start; i < value.Length; i++)
        {
            if (!char.IsAsciiDigit(value[i]))
            {
                at = (ulong)i;
                return 1;
            }
        }

        return ulong.TryParse(value.AsSpan(start), NumberStyles.None, CultureInfo.InvariantCulture, out result) ? 0 : 2;
    }

    public static bool TryParseF32(string value, out float result) =>
        float.TryParse(
            value,
            NumberStyles.Float & ~(NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite),
            CultureInfo.InvariantCulture,
            out result);

    public static bool TryParseF64(string value, out double result) =>
        double.TryParse(
            value,
            NumberStyles.Float & ~(NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite),
            CultureInfo.InvariantCulture,
            out result);
    public static Option<double> ParseF64Bytes(byte[] value)
    {
        return double.TryParse(
            Encoding.UTF8.GetString(value),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? Option<double>.Some(parsed)
            : Option<double>.None;
    }

    public static double RemEuclid(double x, double y)
    {
        var remainder = x % y;
        return remainder < 0.0 ? remainder + Math.Abs(y) : remainder;
    }

    public static float RemEuclid(float x, float y)
    {
        var remainder = x % y;
        return remainder < 0.0f ? remainder + MathF.Abs(y) : remainder;
    }

    public static double RoundAway(double x)
    {
        var whole = Math.Truncate(x);
        var fraction = x - whole;
        return fraction >= 0.5 ? whole + 1.0 : fraction <= -0.5 ? whole - 1.0 : whole;
    }

    public static float RoundAway(float x)
    {
        var whole = MathF.Truncate(x);
        var fraction = x - whole;
        return fraction >= 0.5f ? whole + 1.0f : fraction <= -0.5f ? whole - 1.0f : whole;
    }

    public static bool IsAsciiAlpha(byte value) =>
        value is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z');

    public static bool IsAsciiDigit(byte value) => value is >= (byte)'0' and <= (byte)'9';

    public static ulong FindByte(byte[] values, ulong start, ulong end, byte needle)
    {
        var limit = (int)Math.Min(end, (ulong)values.Length);
        for (var i = (int)Math.Min(start, (ulong)limit); i < limit; i++)
        {
            if (values[i] == needle)
            {
                return (ulong)i;
            }
        }

        return end;
    }

    public static ulong FindByte2(byte[] values, ulong start, ulong end, byte first, byte second)
    {
        var limit = (int)Math.Min(end, (ulong)values.Length);
        for (var i = (int)Math.Min(start, (ulong)limit); i < limit; i++)
        {
            if (values[i] == first || values[i] == second)
            {
                return (ulong)i;
            }
        }

        return end;
    }

    public static ushort LoadU16Le(ByteSlice values, ulong at)
    {
        values.GetSpan(out var buffer);
        return BinaryPrimitives.ReadUInt16LittleEndian(buffer[checked((int)at)..]);
    }

    public static ushort LoadU16Be(ByteSlice values, ulong at)
    {
        values.GetSpan(out var buffer);
        return BinaryPrimitives.ReadUInt16BigEndian(buffer[checked((int)at)..]);
    }

    public static uint LoadU32Le(ByteSlice values, ulong at)
    {
        values.GetSpan(out var buffer);
        return BinaryPrimitives.ReadUInt32LittleEndian(buffer[checked((int)at)..]);
    }

    public static uint LoadU32Be(ByteSlice values, ulong at)
    {
        values.GetSpan(out var buffer);
        return BinaryPrimitives.ReadUInt32BigEndian(buffer[checked((int)at)..]);
    }

    public static ulong LoadU64Le(ByteSlice values, ulong at)
    {
        values.GetSpan(out var buffer);
        return BinaryPrimitives.ReadUInt64LittleEndian(buffer[checked((int)at)..]);
    }

    public static ulong LoadU64Be(ByteSlice values, ulong at)
    {
        values.GetSpan(out var buffer);
        return BinaryPrimitives.ReadUInt64BigEndian(buffer[checked((int)at)..]);
    }

    public static uint LoadU24Le(ByteSlice values, ulong at)
    {
        values.GetSpan(out var buffer);
        var bytes = buffer.Slice(checked((int)at), 3);
        return BinaryPrimitives.ReadUInt16LittleEndian(bytes) | ((uint)bytes[2] << 16);
    }

    public static uint LoadU24Be(ByteSlice values, ulong at)
    {
        values.GetSpan(out var buffer);
        var bytes = buffer.Slice(checked((int)at), 3);
        return ((uint)BinaryPrimitives.ReadUInt16BigEndian(bytes) << 8) | bytes[2];
    }

    public static short LoadI16Le(ByteSlice values, ulong at) => unchecked((short)LoadU16Le(values, at));
    public static short LoadI16Be(ByteSlice values, ulong at) => unchecked((short)LoadU16Be(values, at));
    public static int LoadI32Le(ByteSlice values, ulong at) => unchecked((int)LoadU32Le(values, at));
    public static long LoadI64Le(ByteSlice values, ulong at) => unchecked((long)LoadU64Le(values, at));

    public static void StoreU16Le(byte[] values, ulong at, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(values.AsSpan(checked((int)at), sizeof(ushort)), value);

    public static void StoreU16Be(byte[] values, ulong at, ushort value) =>
        BinaryPrimitives.WriteUInt16BigEndian(values.AsSpan(checked((int)at), sizeof(ushort)), value);

    public static void StoreU32Le(byte[] values, ulong at, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(values.AsSpan(checked((int)at), sizeof(uint)), value);

    public static void StoreU32Be(byte[] values, ulong at, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(values.AsSpan(checked((int)at), sizeof(uint)), value);

    public static void StoreU64Le(byte[] values, ulong at, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(values.AsSpan(checked((int)at), sizeof(ulong)), value);

    public static void StoreU64Be(byte[] values, ulong at, ulong value) =>
        BinaryPrimitives.WriteUInt64BigEndian(values.AsSpan(checked((int)at), sizeof(ulong)), value);

    public static void StoreU16Le(List<byte> values, ulong at, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(CollectionsMarshal.AsSpan(values)[checked((int)at)..], value);

    public static void StoreU32Le(List<byte> values, ulong at, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(CollectionsMarshal.AsSpan(values)[checked((int)at)..], value);

    public static void StoreU64Le(List<byte> values, ulong at, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(CollectionsMarshal.AsSpan(values)[checked((int)at)..], value);

    public static void StoreU16Le(ByteSlice values, ulong at, ushort value)
    {
        values.GetSpan(out var buffer);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[checked((int)at)..], value);
    }

    public static void StoreU16Be(ByteSlice values, ulong at, ushort value)
    {
        values.GetSpan(out var buffer);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[checked((int)at)..], value);
    }

    public static void StoreU32Le(ByteSlice values, ulong at, uint value)
    {
        values.GetSpan(out var buffer);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[checked((int)at)..], value);
    }

    public static void StoreU32Be(ByteSlice values, ulong at, uint value)
    {
        values.GetSpan(out var buffer);
        BinaryPrimitives.WriteUInt32BigEndian(buffer[checked((int)at)..], value);
    }

    public static void StoreU64Le(ByteSlice values, ulong at, ulong value)
    {
        values.GetSpan(out var buffer);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[checked((int)at)..], value);
    }

    public static void StoreU64Be(ByteSlice values, ulong at, ulong value)
    {
        values.GetSpan(out var buffer);
        BinaryPrimitives.WriteUInt64BigEndian(buffer[checked((int)at)..], value);
    }

    public static void PushU16Le(List<byte> values, ushort value) =>
        AppendUInt(values, value, 2, littleEndian: true);

    public static void PushU16Be(List<byte> values, ushort value) =>
        AppendUInt(values, value, 2, littleEndian: false);

    public static void PushU24Le(List<byte> values, uint value) =>
        AppendUInt(values, value, 3, littleEndian: true);

    public static void PushU24Be(List<byte> values, uint value) =>
        AppendUInt(values, value, 3, littleEndian: false);

    public static void PushU32Le(List<byte> values, uint value) =>
        AppendUInt(values, value, 4, littleEndian: true);

    public static void PushU32Be(List<byte> values, uint value) =>
        AppendUInt(values, value, 4, littleEndian: false);

    public static void PushU64Le(List<byte> values, ulong value) =>
        AppendUInt(values, value, 8, littleEndian: true);

    public static void PushU64Be(List<byte> values, ulong value) =>
        AppendUInt(values, value, 8, littleEndian: false);

    internal static void AppendUInt(List<byte> values, ulong value, int width, bool littleEndian)
    {
        EnsureCapacity(values, checked(values.Count + width));
        for (var i = 0; i < width; i++)
        {
            values.Add(IntegerByte(value, i, width, littleEndian));
        }
    }

    internal static byte IntegerByte(ulong value, int index, int width, bool littleEndian) =>
        (byte)(value >> (8 * (littleEndian ? index : width - 1 - index)));

    private static void AppendBytes(List<byte> values, ReadOnlySpan<byte> bytes)
    {
        EnsureCapacity(values, checked(values.Count + bytes.Length));
        values.AddRange(bytes);
    }

    public static bool BytesEqual(byte[] left, byte[] right) =>
        left.AsSpan().SequenceEqual(right);

    public static bool BytesStartsWith(byte[] values, byte[] prefix) =>
        values.AsSpan().StartsWith(prefix);

    public static bool BytesEndsWith(byte[] values, byte[] suffix) =>
        values.AsSpan().EndsWith(suffix);

    public static bool BytesIsAscii(byte[] values)
    {
        foreach (var value in values)
        {
            if (value > 0x7f)
            {
                return false;
            }
        }

        return true;
    }

    public static ulong CountByte(byte[] values, byte needle)
    {
        ulong count = 0;
        foreach (var value in values)
        {
            if (value == needle)
            {
                count++;
            }
        }

        return count;
    }

    public static Option<ulong> RFindByte(byte[] values, byte needle)
    {
        for (var i = values.Length - 1; i >= 0; i--)
        {
            if (values[i] == needle)
            {
                return Option<ulong>.Some((ulong)i);
            }
        }

        return Option<ulong>.None;
    }

    public static ulong CommonPrefixLen(byte[] left, byte[] right)
    {
        var count = Math.Min(left.Length, right.Length);
        for (var i = 0; i < count; i++)
        {
            if (left[i] != right[i])
            {
                return (ulong)i;
            }
        }

        return (ulong)count;
    }

    public static Ordering CompareBytes(byte[] left, byte[] right)
    {
        var count = Math.Min(left.Length, right.Length);
        for (var i = 0; i < count; i++)
        {
            if (left[i] < right[i])
            {
                return Ordering.Less;
            }

            if (left[i] > right[i])
            {
                return Ordering.Greater;
            }
        }

        return left.Length.CompareTo(right.Length) switch
        {
            < 0 => Ordering.Less,
            > 0 => Ordering.Greater,
            _ => Ordering.Equal,
        };
    }

    public static ulong FindBytes(byte[] values, ulong start, ulong end, byte[] needle)
    {
        if (start > end || end > (ulong)values.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(end));
        }

        var from = (int)start;
        var to = (int)end;
        if (needle.Length == 0)
        {
            return start;
        }

        for (var i = from; i + needle.Length <= to; i++)
        {
            var matches = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (values[i + j] != needle[j])
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return (ulong)i;
            }
        }

        return end;
    }

    public static ulong ParseU64Bytes(
        byte[] source,
        byte radix,
        ref ulong at,
        out int status,
        out ulong errorAt)
    {
        status = 0;
        errorAt = at;
        if (radix is < 2 or > 36 || at > (ulong)source.Length)
        {
            status = 1;
            return 0;
        }

        var start = (int)at;
        var value = 0UL;
        var index = start;
        for (; index < source.Length; index++)
        {
            var digit = DigitValue(source[index], radix);
            if (digit < 0)
            {
                break;
            }

            if (value > (ulong.MaxValue - (ulong)digit) / radix)
            {
                status = 2;
                return 0;
            }

            value = value * radix + (ulong)digit;
        }

        if (index == start)
        {
            status = 1;
            errorAt = (ulong)start;
            return 0;
        }

        at = (ulong)index;
        return value;
    }

    public static long ParseI64Bytes(
        byte[] source,
        byte radix,
        ref ulong at,
        out int status,
        out ulong errorAt)
    {
        status = 0;
        errorAt = at;
        if (radix is < 2 or > 36 || at > (ulong)source.Length)
        {
            status = 1;
            return 0;
        }

        var start = (int)at;
        var negative = false;
        var index = start;
        if (index < source.Length && source[index] is (byte)'+' or (byte)'-')
        {
            negative = source[index] == (byte)'-';
            index++;
        }

        var digitStart = index;
        var magnitude = 0UL;
        for (; index < source.Length; index++)
        {
            var digit = DigitValue(source[index], radix);
            if (digit < 0)
            {
                break;
            }

            var limit = negative ? (ulong)long.MaxValue + 1 : (ulong)long.MaxValue;
            if (magnitude > (limit - (ulong)digit) / radix)
            {
                status = 2;
                return 0;
            }

            magnitude = magnitude * radix + (ulong)digit;
        }

        if (index == digitStart)
        {
            status = 1;
            errorAt = (ulong)start;
            return 0;
        }

        at = (ulong)index;
        if (!negative)
        {
            return (long)magnitude;
        }

        return magnitude == (ulong)long.MaxValue + 1
            ? long.MinValue
            : -(long)magnitude;
    }

    public static long ParseI64Whole(byte[] source, out int status, out ulong errorAt)
    {
        status = 0;
        errorAt = 0;
        if (source.Length == 0)
        {
            status = 1;
            return 0;
        }

        var at = 0UL;
        var value = ParseI64Bytes(source, 10, ref at, out status, out errorAt);
        if (status == 0 && at != (ulong)source.Length)
        {
            status = 1;
            errorAt = at;
        }

        return value;
    }

    public static double ParseF64Whole(byte[] source, out int status, out ulong errorAt)
    {
        status = 0;
        errorAt = 0;
        if (source.Length == 0)
        {
            status = 1;
            return 0.0;
        }

        foreach (var value in source)
        {
            if (value <= 0x20 || value >= 0x7f)
            {
                status = 1;
                return 0.0;
            }
        }

        var text = Encoding.ASCII.GetString(source);
        if (double.TryParse(
                text,
                System.Globalization.NumberStyles.AllowLeadingSign
                    | System.Globalization.NumberStyles.AllowDecimalPoint
                    | System.Globalization.NumberStyles.AllowExponent,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed))
        {
            return parsed;
        }

        status = 1;
        return 0.0;
    }

    private static int DigitValue(byte value, byte radix)
    {
        var digit = value switch
        {
            >= (byte)'0' and <= (byte)'9' => value - (byte)'0',
            >= (byte)'a' and <= (byte)'z' => value - (byte)'a' + 10,
            >= (byte)'A' and <= (byte)'Z' => value - (byte)'A' + 10,
            _ => -1,
        };
        return digit >= 0 && digit < radix ? digit : -1;
    }

    public static ulong FindStopNibble(byte[] values, ulong start, ulong end, byte[] low, byte[] high) =>
        FindStopNibbleCore(values, start, end, low, high, invert: false);

    public static ulong FindStopNibbleNot(byte[] values, ulong start, ulong end, byte[] low, byte[] high) =>
        FindStopNibbleCore(values, start, end, low, high, invert: true);

    private static ulong FindStopNibbleCore(
        byte[] values,
        ulong start,
        ulong end,
        byte[] low,
        byte[] high,
        bool invert)
    {
        if (start > end || end > (ulong)values.Length || low.Length < 16 || high.Length < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(end));
        }

        for (var i = (int)start; i < (int)end; i++)
        {
            var value = values[i];
            var hit = (low[value & 15] & high[value >> 4]) != 0;
            if (invert ? !hit : hit)
            {
                return (ulong)i;
            }
        }

        return end;
    }

    public static ulong FindStopNibbleOr2(
        byte[] values,
        ulong start,
        ulong end,
        byte[] low,
        byte[] high,
        byte first,
        byte second)
    {
        if (start > end || end > (ulong)values.Length || low.Length < 16 || high.Length < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(end));
        }

        for (var i = (int)start; i < (int)end; i++)
        {
            var value = values[i];
            if (value == first || value == second || (low[value & 15] & high[value >> 4]) != 0)
            {
                return (ulong)i;
            }
        }

        return end;
    }

    public static byte[] ByteSliceToArray(ByteSlice slice)
    {
        return slice.ToArray();
    }

    public static bool BytesEqualIgnoreAsciiCase(byte[] values, ulong start, ulong end, string text)
    {
        var other = Encoding.UTF8.GetBytes(text);
        if (end < start
            || end > (ulong)values.Length
            || end - start != (ulong)other.Length)
        {
            return false;
        }

        for (var i = 0; i < other.Length; i++)
        {
            var a = values[(int)start + i];
            if (a is >= (byte)'A' and <= (byte)'Z')
            {
                a += 32;
            }

            var b = other[i];
            if (b is >= (byte)'A' and <= (byte)'Z')
            {
                b += 32;
            }

            if (a != b)
            {
                return false;
            }
        }

        return true;
    }

    public static T[] SimdToArray128<T>(Vector128<T> value) where T : struct
    {
        var result = new T[Vector128<T>.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = Vector128.GetElement(value, i);
        }

        return result;
    }

    public static T[] SimdToArray256<T>(Vector256<T> value) where T : struct
    {
        var result = new T[Vector256<T>.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = Vector256.GetElement(value, i);
        }

        return result;
    }

    public static void Fail(string message) => throw new InvalidOperationException(message);

    public static void WriteOut(string value) => Console.Out.Write(value);
    public static void WriteOutBytes(List<byte> value) => Console.OpenStandardOutput().Write(value.ToArray(), 0, value.Count);
    public static void Eprintln(string value) => Console.Error.WriteLine(value);
    public static List<string> Args() => new List<string>(Environment.GetCommandLineArgs().Skip(1));
    public static string ReadText(string path) => File.ReadAllText(path);
    public static void WriteText(string path, string value) => File.WriteAllText(path, value);
    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    public static List<byte> ReadBytes(string path) => [.. File.ReadAllBytes(path)];
    public static void WriteBytes(string path, byte[] value) => File.WriteAllBytes(path, value);
    public static void WriteBytes(string path, List<byte> value) => File.WriteAllBytes(path, value.ToArray());
    public static void ReadBytesInto(Bytes target, string path) => target.push_bytes(File.ReadAllBytes(path));
    public static void MakeDirAll(string path) => Directory.CreateDirectory(path);

    public static void CreateDir(string path)
    {
        if (Directory.Exists(path) || File.Exists(path))
        {
            throw new IOException($"path already exists: {path}");
        }

        Directory.CreateDirectory(path);
    }

    public static void RemovePath(string path)
    {
        if (Directory.Exists(path) && !File.Exists(path))
        {
            Directory.Delete(path, recursive: false);
            return;
        }

        File.Delete(path);
    }

    public static void RenamePath(string from, string to)
    {
        if (Directory.Exists(from) && !File.Exists(from))
        {
            Directory.Move(from, to);
            return;
        }

        File.Move(from, to, overwrite: true);
    }

    public static ulong CopyFile(string from, string to)
    {
        var length = (ulong)new FileInfo(from).Length;
        File.Copy(from, to, overwrite: true);
        return length;
    }

    public static T Min<T>(T left, T right) =>
        Comparer<T>.Default.Compare(left, right) <= 0 ? left : right;

    public static T Max<T>(T left, T right) =>
        Comparer<T>.Default.Compare(left, right) >= 0 ? left : right;

    public static T Clamp<T>(T value, T low, T high)
    {
        if (Comparer<T>.Default.Compare(low, high) > 0)
        {
            throw new ArgumentException("clamp low bound exceeds high bound");
        }

        return Min(Max(value, low), high);
    }

    public static ulong Utf8Len(string value) => (ulong)Encoding.UTF8.GetByteCount(value);

    public static byte[] Utf8Bytes(string value) => Encoding.UTF8.GetBytes(value);

    public static byte Utf8Byte(string value, ulong index)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return bytes[checked((int)index)];
    }

    public static ulong FindByteIn(string value, ulong start, ulong end, byte needle)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return FindByte(bytes, start, end, needle);
    }

    public static bool StringEqIgnoreAsciiCase(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length
            && BytesEqualIgnoreAsciiCase(a, 0, (ulong)a.Length, right);
    }

    public static (ulong Start, ulong End) NextWord(string value, ulong at)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var start = (int)Math.Min(at, (ulong)bytes.Length);
        while (start < bytes.Length && IsAsciiSpace(bytes[start]))
        {
            start++;
        }

        var end = start;
        while (end < bytes.Length && !IsAsciiSpace(bytes[end]))
        {
            end++;
        }

        return ((ulong)start, (ulong)end);
    }

    private static bool IsAsciiSpace(byte value) => value is 9 or 10 or 12 or 13 or 32;

    public static ulong StringCount(string value, string needle)
    {
        if (needle.Length == 0)
        {
            return 0;
        }

        ulong count = 0;
        var at = 0;
        while (at <= value.Length - needle.Length)
        {
            var found = value.IndexOf(needle, at, StringComparison.Ordinal);
            if (found < 0)
            {
                break;
            }

            count++;
            at = found + needle.Length;
        }

        return count;
    }

    public static bool StringMatchesAt(string value, ulong at, string needle)
    {
        var haystack = Encoding.UTF8.GetBytes(value);
        var target = Encoding.UTF8.GetBytes(needle);
        var start = checked((int)at);
        if (start < 0 || start + target.Length > haystack.Length)
        {
            return false;
        }

        return haystack.AsSpan(start, target.Length).SequenceEqual(target);
    }

    public static string StringRepeat(string value, ulong count)
    {
        if (count == 0 || value.Length == 0)
        {
            return "";
        }

        var builder = new StringBuilder(checked(value.Length * (int)Math.Min(count, (ulong)int.MaxValue)));
        for (ulong i = 0; i < count; i++)
        {
            builder.Append(value);
        }

        return builder.ToString();
    }

    public static ulong EncodeUtf8At(ByteSlice destination, ulong at, uint scalar)
    {
        destination.GetSpan(out var bytes);
        return Rune.TryCreate(scalar, out var rune)
            ? (ulong)rune.EncodeToUtf8(bytes[checked((int)at)..])
            : 0;
    }

    public static string StringFromScalar(uint scalar)
    {
        if (scalar > 0x10FFFF || scalar is >= 0xD800 and <= 0xDFFF)
        {
            throw new ArgumentOutOfRangeException(nameof(scalar));
        }

        return char.ConvertFromUtf32((int)scalar);
    }

    public static string StringFromUtf8(byte[] bytes) => new UTF8Encoding(false, true).GetString(bytes);
    public static string StringFromUtf8(ByteSlice bytes)
    {
        bytes.GetSpan(out var span);
        return new UTF8Encoding(false, true).GetString(span);
    }
    public static string StringFromUtf8(List<byte> bytes) => new UTF8Encoding(false, true).GetString(CollectionsMarshal.AsSpan(bytes));
    public static bool TryValidateUtf8(byte[] bytes, out ulong errorAt) =>
        TryValidateUtf8(bytes.AsSpan(), out errorAt);

    private static bool TryValidateUtf8(ReadOnlySpan<byte> bytes, out ulong errorAt)
    {
        errorAt = 0;
        if (System.Text.Unicode.Utf8.IsValid(bytes))
        {
            return true;
        }

        // Blood reports the first bad or missing continuation, not the scalar's start.
        var index = 0;
        int consumed;
        while (Rune.DecodeFromUtf8(bytes[index..], out _, out consumed) == OperationStatus.Done)
        {
            index += consumed;
        }

        if (bytes[index] is >= 0xc2 and <= 0xf4)
        {
            index += consumed;
        }
        errorAt = (ulong)index;
        return false;
    }

    public static bool TryValidateUtf8(ByteSlice bytes, out ulong errorAt)
    {
        bytes.GetSpan(out var span);
        return TryValidateUtf8(span, out errorAt);
    }

    public static bool TryValidateUtf8(List<byte> bytes, out ulong errorAt) =>
        TryValidateUtf8(CollectionsMarshal.AsSpan(bytes), out errorAt);

    public static string StringFromUtf8Lossy(byte[] bytes) => Encoding.UTF8.GetString(bytes);
    public static string StringFromUtf8Lossy(ByteSlice bytes)
    {
        bytes.GetSpan(out var span);
        return Encoding.UTF8.GetString(span);
    }
    public static string StringFromUtf8Lossy(List<byte> bytes) => Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(bytes));
    // As in the Blood VM, host temporaries are separate from logical heap blocks.
    [ThreadStatic] private static ulong _heapAllocations;
    [ThreadStatic] private static ulong _heapBytes;

    internal static void ChargeAllocation<T>(int count)
    {
        if (count > 0)
        {
            _heapAllocations++;
            _heapBytes += (ulong)count * (ulong)Unsafe.SizeOf<T>();
        }
    }

    public static ulong HeapBytes() => _heapBytes;
    public static ulong HeapAllocs() => _heapAllocations;
    public static ulong PerfSteps() => 0;
    public static bool StringIsAscii(string value) => value.All(ch => ch <= 0x7F);
    public static ulong StringCharCount(string value) => (ulong)value.EnumerateRunes().Count();
    public static string StringTrimStart(string value) => value.TrimStart();
    public static string StringTrimEnd(string value) => value.TrimEnd();

    public static string StringReplace(string value, string from, string to) =>
        from.Length == 0 ? value : value.Replace(from, to, StringComparison.Ordinal);
}
