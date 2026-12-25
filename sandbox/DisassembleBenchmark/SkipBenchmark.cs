using System.Buffers;
using BenchmarkDotNet.Attributes;
using MessagePack;
using SerializerFoundation;

// A single unknown value, with a trailer to catch overconsumption. The array workloads
// include a gate-open case with few fixints (Rows) and a less predictable mix of widths.
public class SkipBenchmark
{
    public static string[] Payloads => ["Scalar", "Row", "Fixints", "Doubles", "Rows", "Mixed", "Bools", "NullableBools", "MixedInts", "ReverseMixedInts", "RandomInts", "WidthRuns", "ShortRuns", "Run4", "Run8", "Run32", "Answer"];

    [ParamsSource(nameof(Payloads))]
    public string Payload = "Scalar";

    byte[] data = null!;
    ReadOnlySequence<byte> segments;

    [GlobalSetup]
    public void Setup()
    {
        const int Count = 16_384;
        var bytes = new List<byte>();
        var random = new Random(42);
        if (Payload == "Scalar")
        {
            bytes.Add(42);
        }
        else if (Payload == "Row")
        {
            AddRow();
        }
        else if (Payload == "Answer")
        {
            bytes.AddRange(MessagePackSerializer.Serialize(AnswerBenchmark.CreateAnswer()));
        }
        else if (Payload is "ShortRuns" or "Run4" or "Run8" or "Run32")
        {
            // UInt32 separates short fixint runs. Vary the length or place the next tag at a fixed distance.
            int width = Payload switch { "Run4" => 4, "Run8" => 8, "Run32" => 32, _ => 0 };
            var values = new int[Count];
            int left = width;
            for (int i = 0; i < values.Length; i++)
            {
                if (left == 0)
                {
                    values[i] = i + 99_999;
                    left = width == 0 ? random.Next(1, 9) : width;
                }
                else
                {
                    values[i] = random.Next(-32, 128);
                    left--;
                }
            }
            bytes.AddRange(MessagePackSerializer.Serialize(values));
        }
        else if (Payload is "MixedInts" or "ReverseMixedInts" or "RandomInts" or "WidthRuns")
        {
            var values = new int[Count];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = Payload switch
                {
                    // A probe based on the outstanding count can see different tags in each order.
                    "MixedInts" => i % 2 == 0 ? i % 128 : i + 99_999,
                    "ReverseMixedInts" => i % 2 == 1 ? i % 128 : i + 99_999,
                    "WidthRuns" => i % 100 < 37 ? i + 10_000 : i + 99_999,
                    _ => random.Next(5) switch
                    {
                        0 => random.Next(-32, 128),
                        1 => random.Next(128, 256),
                        2 => random.Next(256, 65_536),
                        3 => random.Next(int.MinValue, -32_768),
                        _ => random.Next(65_536, int.MaxValue),
                    },
                };
            }
            bytes.AddRange(MessagePackSerializer.Serialize(values));
        }
        else
        {
            bytes.AddRange([0xdc, Count >> 8, Count & 255]);
            for (var i = 0; i < Count; i++)
            {
                switch (Payload)
                {
                    case "Fixints":
                        AddFixint();
                        break;
                    case "Bools":
                    case "NullableBools":
                        bytes.Add(random.Next(Payload == "Bools" ? 2 : 3) switch
                        {
                            0 => MessagePackCode.False,
                            1 => MessagePackCode.True,
                            _ => MessagePackCode.Nil,
                        });
                        break;
                    case "Doubles":
                        bytes.Add(0xcb);
                        AddBody(8);
                        break;
                    case "Rows":
                        AddRow();
                        break;
                    case "Mixed":
                        switch (random.Next(9))
                        {
                            case 0: AddFixint(); break;
                            case 1: AddRow(); break;
                            case 2: bytes.Add(0xce); AddBody(4); break;
                            case 3: bytes.Add(0xc0); break;
                            case 4: bytes.Add(0xc2); break;
                            case 5: bytes.Add(0xd6); AddBody(5); break;
                            case 6: bytes.AddRange([0xd9, 60]); AddBody(60); break;
                            case 7: bytes.AddRange([0xc5, 1, 0]); AddBody(256); break;
                            case 8: bytes.AddRange([0x93, 1, 2, 3]); break;
                        }
                        break;
                    default: throw new InvalidOperationException();
                }
            }
        }
        bytes.Add(0xc1);
        data = bytes.ToArray();
        const int ChunkSize = 4096;
        var head = new Segment(data.AsMemory(0, Math.Min(data.Length, ChunkSize)));
        var tail = head;
        for (var i = ChunkSize; i < data.Length; i += ChunkSize)
        {
            tail = tail.Append(data.AsMemory(i, Math.Min(data.Length - i, ChunkSize)));
        }
        segments = new ReadOnlySequence<byte>(head, 0, tail, tail.Memory.Length);
        if (Span() != 1 || Sequence() != 1) throw new InvalidOperationException();

        void AddFixint() => bytes.Add(unchecked((byte)random.Next(-32, 128)));

        void AddRow()
        {
            bytes.AddRange([0x82, 0xa2, 105, 100]); // { "id": fixint, "name": fixstr }
            AddFixint();
            bytes.AddRange([0xa4, 110, 97, 109, 101]);
            var length = random.Next(32);
            bytes.Add((byte)(0xa0 | length));
            AddBody(length);
        }

        void AddBody(int length)
        {
            for (var i = 0; i < length; i++) bytes.Add((byte)'x');
        }
    }

    [Benchmark]
    public long Span()
    {
        var reader = new ReadOnlySpanReadBuffer(data);
        reader.Skip();
        return reader.BytesRemaining;
    }

    [Benchmark]
    public long Sequence()
    {
        var reader = new ReadOnlySequenceReadBuffer(segments);
        reader.Skip();
        var remaining = reader.BytesRemaining;
        reader.Dispose();
        return remaining;
    }

    sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;
        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}
