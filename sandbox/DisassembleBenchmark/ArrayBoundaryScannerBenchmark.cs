using System.Buffers;
using System.IO.Pipelines;
using BenchmarkDotNet.Attributes;
using MessagePack;

// Same single-segment message in both rows. OpenPipe includes the copy, flush and typed
// deserialization. Keep the writer open so DeserializeAsync must find the boundary itself.
[MemoryDiagnoser]
public class ArrayBoundaryScannerBenchmark
{
    public static string[] Payloads => ["Mixed", "ShortRuns", "Random", "F32", "F64"];

    [ParamsSource(nameof(Payloads))]
    public string Payload = "Mixed";

    readonly Pipe pipe = new(new PipeOptions(useSynchronizationContext: false));
    byte[] data = null!;
    ReadOnlySequence<byte> sequence;
    Func<ValueTask<Array>> read = null!;

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(42);
        switch (Payload)
        {
            case "Mixed": Prepare(i => i % 2 == 0 ? i % 128 : i + 99_999); break; // fixint, uint32
            case "ShortRuns":
                // Short runs of 1..8 fixints interrupted by a UInt32.
                var left = 0;
                Prepare(i =>
                {
                    if (left == 0)
                    {
                        left = random.Next(1, 9);
                        return i + 99_999;
                    }
                    left--;
                    return random.Next(-32, 128);
                });
                break;
            case "Random":
                Prepare(_ => random.Next(5) switch
                {
                    0 => random.Next(-32, 128),
                    1 => random.Next(128, 256),
                    2 => random.Next(256, 65_536),
                    3 => -random.Next(128, 65_536),
                    _ => random.Next(),
                });
                break;
            case "F32": Prepare(i => i * 0.25f); break;
            case "F64": Prepare(i => i * 0.125); break;
            default: throw new InvalidOperationException(Payload);
        }

        void Prepare<T>(Func<int, T> element) where T : IEquatable<T>
        {
            var source = Enumerable.Range(0, 4096).Select(element).ToArray();
            data = MessagePackSerializer.Serialize(source);
            sequence = new ReadOnlySequence<byte>(data);
            read = ReadAsync<T>;
            if (ScanOnly() != data.Length) throw new InvalidOperationException("Incorrect array boundary.");
            var result = OpenPipe().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (result is not T[] values || !source.AsSpan().SequenceEqual(values))
                throw new InvalidOperationException("Array roundtrip failed.");
            if (pipe.Reader.TryRead(out var extra))
            {
                var empty = extra.Buffer.IsEmpty;
                pipe.Reader.AdvanceTo(extra.Buffer.End);
                if (!empty) throw new InvalidOperationException("Array bytes left in the pipe.");
            }
        }
    }

    [Benchmark]
    public long ScanOnly()
    {
        var scanner = new MessagePackBoundaryScanner();
        return scanner.TryFindEnd(in sequence) ? scanner.Consumed : -1;
    }

    [Benchmark]
    public ValueTask<Array> OpenPipe() => read();

    async ValueTask<Array> ReadAsync<T>()
    {
        // The largest payload is 36,867 bytes, below the default pipe pause threshold.
        data.CopyTo(pipe.Writer.GetSpan(data.Length));
        pipe.Writer.Advance(data.Length);
        await pipe.Writer.FlushAsync();
        return await MessagePackSerializer.DeserializeAsync<T[]>(pipe.Reader);
    }
}
