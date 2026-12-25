using BenchmarkDotNet.Attributes;
using MessagePack;

// Public Deserialize<T[]> including object construction. Compare the same benchmark across generator
// builds. The last two rows share one payload and exercise two runs after variable-width integers.
[MemoryDiagnoser]
public class FixedWidthMemberBenchmark
{
    byte[] points = null!;
    byte[] flags = null!;
    byte[] states = null!;

    [GlobalSetup]
    public void Setup()
    {
        var ids = Enumerable.Range(0, 1000);
        points = Payload(ids.Select(i => new AutoPoint { X = i, Y = -i, Z = i * 0.25f }).ToArray());
        flags = Payload(ids.Select(i => new FlagSet((i & 1) != 0, (i & 2) != 0, (i & 4) != 0, (i & 8) != 0,
            (i & 16) != 0, (i & 32) != 0, (i & 64) != 0, (i & 128) != 0)).ToArray());
        states = Payload(ids.Select(i => new State(i, i, -i, i * 0.25f, i * 100, i % 2 == 0, i % 3 == 0)).ToArray());
        if (!states.AsSpan().SequenceEqual(MessagePackSerializer.Serialize(RecordStruct())))
        {
            throw new InvalidOperationException("Record payloads differ.");
        }
    }

    static byte[] Payload<T>(T[] source)
    {
        var bytes = MessagePackSerializer.Serialize(source);
        var result = MessagePackSerializer.Deserialize<T[]>(bytes);
        if (!bytes.AsSpan().SequenceEqual(MessagePackSerializer.Serialize(result)))
        {
            throw new InvalidOperationException(typeof(T).Name);
        }
        return bytes;
    }

    [Benchmark] public AutoPoint[] AutoProperties() => MessagePackSerializer.Deserialize<AutoPoint[]>(points)!;
    [Benchmark] public FlagSet[] Booleans() => MessagePackSerializer.Deserialize<FlagSet[]>(flags)!;
    [Benchmark] public State[] Record() => MessagePackSerializer.Deserialize<State[]>(states)!;
    [Benchmark] public StateValue[] RecordStruct() => MessagePackSerializer.Deserialize<StateValue[]>(states)!;

    [MessagePackObject]
    public sealed class AutoPoint
    {
        [Key(0)] public float X { get; set; }
        [Key(1)] public float Y { get; set; }
        [Key(2)] public float Z { get; set; }
    }

    [MessagePackObject]
    public readonly record struct FlagSet(
        [property: Key(0)] bool A, [property: Key(1)] bool B, [property: Key(2)] bool C, [property: Key(3)] bool D,
        [property: Key(4)] bool E, [property: Key(5)] bool F, [property: Key(6)] bool G, [property: Key(7)] bool H);

    [MessagePackObject]
    public sealed record State(
        [property: Key(0)] int Id, [property: Key(1)] float X, [property: Key(2)] float Y, [property: Key(3)] float Z,
        [property: Key(4)] int Tick, [property: Key(5)] bool Visible, [property: Key(6)] bool Enabled);

    [MessagePackObject]
    public readonly record struct StateValue(
        [property: Key(0)] int Id, [property: Key(1)] float X, [property: Key(2)] float Y, [property: Key(3)] float Z,
        [property: Key(4)] int Tick, [property: Key(5)] bool Visible, [property: Key(6)] bool Enabled);
}
