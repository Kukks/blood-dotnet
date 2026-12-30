namespace Blood.Runtime;

public sealed class Box<T>
{
    private readonly List<T> _items;

    public Box(T value)
    {
        _items = [value];
        Helpers.ChargeAllocation<T>(1);
    }

    public bool is_empty() => _items.Count == 0;
    public T view() => _items.Count == 0
        ? throw new InvalidOperationException("viewed an empty Box")
        : _items[0];

    public T get() => view();
    public T[] view_of() => _items.ToArray();

    public void set(T value)
    {
        if (_items.Count == 0)
        {
            _items.Add(value);
        }
        else
        {
            _items[0] = value;
        }
    }

    public T take()
    {
        var value = view();
        _items.Clear();
        return value;
    }
}
