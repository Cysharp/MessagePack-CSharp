extern alias V3;
using System.Buffers;
using BenchmarkDotNet.Attributes;
using MessagePack;

// Measure the element codec with a reusable destination on both sides. The byte count
// of every value is part of the input, including runs broken by isolated wider tokens.
[MemoryDiagnoser]
public class UInt32ArrayBenchmark
{
    public const int Count = 16_384;
    public const string Mixed = "Mixed", Half = "Half", Sparse = "Sparse", Small = "Small",
        U8 = "U8", U16 = "U16", Wide = "Wide";

    [Params(Mixed, Half, Sparse, Small, U8, U16, Wide)]
    public string Distribution = Mixed;

    readonly ArrayBufferWriter<byte> writer = new(Count * 5 + 64);
    readonly uint[] values = new uint[Count];
    uint[] destination = new uint[Count];
    byte[] wire = null!;

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(42);
        for (int i = 0; i < Count; i++)
        {
            values[i] = (uint)(Distribution switch
            {
                Mixed => random.Next(4) switch
                {
                    0 => random.Next(128),
                    1 => random.Next(128, 256),
                    2 => random.Next(256, 65536),
                    _ => random.NextInt64(65536, 1L << 32),
                },
                Half => random.Next(256),
                Sparse => i % 15 == 0 ? 1000 : random.Next(128),
                Small => random.Next(128),
                U8 => random.Next(128, 256),
                U16 => random.Next(256, 65536),
                Wide => random.NextInt64(65536, 1L << 32),
                _ => throw new InvalidOperationException(),
            });
        }

        wire = V3::MessagePack.MessagePackSerializer.Serialize(values);
        Write();
        if (!writer.WrittenSpan.SequenceEqual(wire) || !Read().AsSpan().SequenceEqual(values))
        {
            throw new InvalidOperationException($"uint[] mismatch on {Distribution}");
        }
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public int Write()
    {
        writer.ResetWrittenCount();
        MessagePackSerializer.Serialize(writer, values);
        return writer.WrittenCount;
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public uint[] Read()
    {
        MessagePackSerializer.Deserialize(wire, ref destination);
        return destination;
    }
}
