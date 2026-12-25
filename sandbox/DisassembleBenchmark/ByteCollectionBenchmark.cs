using BenchmarkDotNet.Attributes;
using MessagePack;

// List<byte> is an array of integers. byte[] writes bin, but also understands the integer-array wire.
// Keep enough mixed values in the large case to defeat branch prediction on a repeated payload.
[MemoryDiagnoser]
public class ByteCollectionBenchmark
{
    [Params(8, 128, 32_768)]
    public int Count;

    [Params("Fixint", "Mixed", "Wide")]
    public string Distribution = "Mixed";

    List<byte> list = null!;
    sbyte[] signed = null!;
    byte[] arrayWire = null!;
    byte[] signedWire = null!;
    byte[] binWire = null!;
    List<byte> reused = null!;

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(42);
        list = new List<byte>(Count);
        signed = new sbyte[Count];
        for (int i = 0; i < Count; i++)
        {
            list.Add((byte)(Distribution switch
            {
                "Fixint" => random.Next(128),
                "Wide" => random.Next(128, 256),
                _ => random.Next(256),
            }));
            signed[i] = (sbyte)(Distribution switch
            {
                "Fixint" => random.Next(-32, 128),
                "Wide" => random.Next(-128, -32),
                _ => random.Next(-128, 128),
            });
        }
        arrayWire = MessagePackSerializer.Serialize(list);
        signedWire = MessagePackSerializer.Serialize(signed);
        binWire = MessagePackSerializer.Serialize(list.ToArray());
        reused = new List<byte>(Count);
        if (!list.SequenceEqual(ReadList()) || !list.SequenceEqual(ReadArrayFromIntegers()) ||
            !list.SequenceEqual(ReadListFromBinary()) || !list.SequenceEqual(RefillListFromBinary()) ||
            !signed.AsSpan().SequenceEqual(ReadSigned()))
        {
            throw new InvalidOperationException("Byte collection roundtrip failed.");
        }
    }

    [Benchmark] public byte[] WriteList() => MessagePackSerializer.Serialize(list);
    [Benchmark] public List<byte> ReadList() => MessagePackSerializer.Deserialize<List<byte>>(arrayWire);
    [Benchmark] public byte[] ReadArrayFromIntegers() => MessagePackSerializer.Deserialize<byte[]>(arrayWire);
    [Benchmark] public byte[] WriteSigned() => MessagePackSerializer.Serialize(signed);
    [Benchmark] public sbyte[] ReadSigned() => MessagePackSerializer.Deserialize<sbyte[]>(signedWire);
    [Benchmark] public List<byte> ReadListFromBinary() => MessagePackSerializer.Deserialize<List<byte>>(binWire);

    [Benchmark]
    public List<byte> RefillListFromBinary()
    {
        MessagePackSerializer.Deserialize(binWire, ref reused);
        return reused;
    }
}
