using System.Text;

namespace Blood.Dotnet;

internal sealed class BirReader(byte[] bytes)
{
    private readonly BinaryReader reader = new(new MemoryStream(bytes, writable: false), new UTF8Encoding(false, true));
    public int Int() => reader.Read7BitEncodedInt() is >= 0 and var n ? n : throw new InvalidDataException("BIR index out of range");
    public ulong Bits() => unchecked((ulong)reader.Read7BitEncodedInt64());
    public bool Bool() => reader.ReadByte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException("invalid BIR flag") };
    public string Text() => reader.ReadString();

    public T[] Many<T>(Func<T> item)
    {
        int count = Length();
        var values = new T[count];
        for (int i = 0; i < count; i++) values[i] = item();
        return values;
    }

    private int Length()
    {
        int count = Int();
        if (count > bytes.Length - reader.BaseStream.Position)
            throw new InvalidDataException("truncated Blood frontend output");
        return count;
    }

    public byte[] Frame() => reader.ReadBytes(Length());

    public void End()
    {
        if (reader.BaseStream.Position != bytes.Length)
            throw new InvalidDataException("unexpected bytes in Blood frontend output");
    }
}

internal sealed record BirField(string Name, int Type, bool Private);
internal sealed record BirVariant(string Name, BirField[] Fields);
internal sealed record BirParam(string Name, int Slot, int Type, int Convention);
internal sealed record BirInst(string Op, byte[] Payload);
internal sealed record BirBlock(int Id, BirInst[] Instructions, byte[] Terminator);
internal sealed record BirFunction(int Id, BirParam[] Params, int Result, bool Fails, int[] Slots, int[] Registers, BirBlock[] Blocks);

internal sealed class BirModule
{
    internal int Entry { get; }
    internal Dictionary<int, string> Names { get; } = [];
    internal byte[][] Types { get; }
    internal Dictionary<int, BirField[]> Structs { get; } = [];
    internal Dictionary<int, BirVariant[]> Enums { get; } = [];
    internal byte[][] Baked { get; }
    internal Dictionary<int, (int Type, int? Value)> Constants { get; } = [];
    internal Dictionary<int, BirFunction> Functions { get; }

    internal BirModule(byte[] data)
    {
        var r = new BirReader(data);
        if (r.Text() != "blood.dotnet.1" || r.Int() != 32)
            throw new InvalidDataException("incompatible Blood frontend, rebuild blood.drive.dotnet_main");
        Entry = r.Int();
        foreach (var (id, name) in r.Many(() => (r.Int(), r.Text()))) Names[id] = name;
        Types = r.Many(r.Frame);
        BirField[] Fields() => r.Many(() => new BirField(r.Text(), r.Int(), r.Bool()));
        foreach (var (id, fields) in r.Many(() => (r.Int(), Fields()))) Structs.Add(id, fields);
        foreach (var (id, variants) in r.Many(() => (r.Int(), r.Many(() => new BirVariant(r.Text(), Fields())))))
            Enums.Add(id, variants);
        Baked = r.Many(r.Frame);
        foreach (var (id, type, value) in r.Many(() => (r.Int(), r.Int(), r.Bool() ? r.Int() : (int?)null)))
            Constants.Add(id, (type, value));
        BirParam Param() => new(r.Text(), r.Int(), r.Int(), r.Int());
        BirBlock Block() => new(r.Int(), r.Many(() => new BirInst(r.Text(), r.Frame())), r.Frame());
        Functions = r.Many(() => new BirFunction(r.Int(), r.Many(Param), r.Int(), r.Bool(), r.Many(r.Int), r.Many(r.Int), r.Many(Block)))
            .ToDictionary(f => f.Id);
        r.End();
    }
}
