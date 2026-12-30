namespace NatLib;

public static class Util
{
    public static int Triple(int x) => x * 3;
    public static string Shout(string s) => s.ToUpperInvariant() + "!";

    public static int SumTo(int n)
    {
        var total = 0;
        for (var i = 1; i <= n; i++)
        {
            total += i;
        }

        return total;
    }
}

public sealed class Counter
{
    public int Value { get; private set; }

    public Counter(int start = 0)
    {
        Value = start;
    }

    public Counter Add(int n)
    {
        Value += n;
        return this;
    }
}

public readonly record struct Pt(int X, int Y);
