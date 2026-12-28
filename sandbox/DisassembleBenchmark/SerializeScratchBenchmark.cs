extern alias V3;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using MessagePack;
using SerializerFoundation;

// What MessagePackSerializer.Serialize<T>(T) -> byte[] pays once a message leaves the scratch span it starts in,
// and what other places for that span would cost. Every row but Current is
// the body of Serialize with another scratch span, so the rows differ in nothing else; Stack1024 is the control
// that the copy measures what Current does.
//
// A message leaves the scratch span when the next reservation does not fit what is left of it, and a string
// reserves three bytes a char: the graph of AnswerBenchmark is 1658 bytes and leaves 1024 bytes on its first
// long string. Leaving costs two rents and two returns of ArrayPool.Shared (the 64 KB array and the table of
// segments) and a ToArray that copies two segments.
//
// - Small:  eight strings of 8 chars, 73 bytes
// - Answer: the graph of AnswerBenchmark, 1658 bytes
// - Mid:    eight strings of 440 chars, 3545 bytes (each reserves 1325 before it is written)
// - Large:  twenty of the graph in an array, 33 KB
//
// MEASURED 2026-12-28 (Ryzen AI 9 HX 470, .NET 11, ShortRun x 8, five runs for Answer and Mid, medians, ns/op):
//   Row          Small   Answer    Mid
//   Current       39.4    389     213
//   Stack1024     39.5    403     205
//   Stack2048     39.1    370     218
//   Stack4096     39.8    369     206
//   Stack8192     39.4    371     193
//   Stack16384    40.0    367     183
//   ThreadArray   40.1    374     188
//   ByLastSize    38.7    378     192
// Large is 7.0 to 7.6 us in every row. `--scratch-spills` prints the smallest span each payload stays in:
// Small 96, Answer 1984, Mid 4432, Large 33488 bytes.
// - A span the message stays in saves 20 to 35 ns, wherever the span is: on the stack, in an array of the thread,
//   or one of the two by what the type wrote before. The rows that stay do not differ beyond the noise of a run
//   (one run of ThreadArray on Answer took 461).
// - A larger span on the stack costs a small message nothing, up to 16 KB.
// - Mid at 2048 and 4096 leaves the span as at 1024, later, and is not faster for it.
// So the span of MessagePackSerializer.Serialize went from 1024 to 4096 bytes, the plain one of the three ways.
// Before -> after in the library (this tree and one without the change by turns, three runs; both with the
// short strings of pull request 2394 written without a call, which is not in this tree):
//   AnswerBenchmark.SerializeV4 402 -> 356 (LsMsgPack with the same bytes 405)
//   an object of eight strings of one length: 100 chars 93 -> 92, 110: 113 -> 90, 180: 145 -> 118, 440: 198 -> 200
//   (0 to 70 chars unchanged; 110 and 180 are the lengths that left 1024 bytes and stay in 4096)
// .NET 10 and .NET 11 alike in a console (ns, one shape a process): 8 strings of 180 chars 155 -> 140, a post of
// 1791 bytes 284 -> 253, one of 2554 bytes 317 -> 284, 73 bytes 49.7 -> 50.1; 8 strings of 440 chars, which leave
// 4096 bytes too, 224 -> 229.
// On this tree, three runs of the Answer rows: Stack1024 428 to 464, Stack4096 383 to 402, Current (the library,
// now 4096) 385 and 396, and 523 in the third: a process now and then runs a third slower as a whole on this
// machine, with the change or without (a run without it took 475).
public abstract class SerializeScratchBenchmark<T>
{
    protected T value = default!;
    readonly MessagePackSerializerOptions options = MessagePackSerializerOptions.Default;

    protected abstract T Create();

    [GlobalSetup]
    public void Setup()
    {
        value = Create();
        var expected = MessagePackSerializer.Serialize(value);
        foreach (var actual in new[] { Stack1024(), Stack2048(), Stack4096(), Stack8192(), Stack16384(), ThreadArray(), ByLastSize() })
        {
            if (!expected.AsSpan().SequenceEqual(actual)) throw new InvalidOperationException("verify failed: a row writes other bytes");
        }
        // twice more: ByLastSize takes its second way from the second call on
        if (!expected.AsSpan().SequenceEqual(ByLastSize()) || !expected.AsSpan().SequenceEqual(ByLastSize())) throw new InvalidOperationException("verify failed: ByLastSize");
        Console.WriteLine($"// {typeof(T).Name}: {expected.Length} bytes");
    }

    [Benchmark(Baseline = true)]
    public byte[] Current() => MessagePackSerializer.Serialize(value);

    [Benchmark]
    public byte[] Stack1024() => ScratchVariants.Stack1024(value, options);

    [Benchmark]
    public byte[] Stack2048() => ScratchVariants.Stack2048(value, options);

    [Benchmark]
    public byte[] Stack4096() => ScratchVariants.Stack4096(value, options);

    [Benchmark]
    public byte[] Stack8192() => ScratchVariants.Stack8192(value, options);

    [Benchmark]
    public byte[] Stack16384() => ScratchVariants.Stack16384(value, options);

    // one array of 64 KB a thread, taken out of its slot while in use so that a Serialize inside a formatter
    // does not write over it
    [Benchmark]
    public byte[] ThreadArray() => ScratchVariants.ThreadArray(value, options);

    // 1024 bytes of stack until a message of this type has left them, the array of the thread from then on
    [Benchmark]
    public byte[] ByLastSize() => ScratchVariants.ByLastSize(value, options);
}

public class SerializeScratchSmallBenchmark : SerializeScratchBenchmark<ScratchStrings>
{
    protected override ScratchStrings Create() => ScratchPayloads.Strings(8);
}

public class SerializeScratchAnswerBenchmark : SerializeScratchBenchmark<Answer>
{
    protected override Answer Create() => AnswerBenchmark.CreateAnswer();
}

public class SerializeScratchMidBenchmark : SerializeScratchBenchmark<ScratchStrings>
{
    protected override ScratchStrings Create() => ScratchPayloads.Strings(440);
}

public class SerializeScratchLargeBenchmark : SerializeScratchBenchmark<Answer[]>
{
    protected override Answer[] Create() => Enumerable.Range(0, 20).Select(static _ => AnswerBenchmark.CreateAnswer()).ToArray();
}

static class ScratchPayloads
{
    public static ScratchStrings Strings(int length)
    {
        const string Prose = "Strings are immutable in C#. When you use the += operator on a string inside a loop, a new string instance is allocated. ";
        string Text(int seed)
        {
            var chars = new char[length];
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = Prose[(i + seed * 7) % Prose.Length];
            }

            return new string(chars);
        }

        return new ScratchStrings { s0 = Text(0), s1 = Text(1), s2 = Text(2), s3 = Text(3), s4 = Text(4), s5 = Text(5), s6 = Text(6), s7 = Text(7) };
    }
}

static class ScratchVariants
{
    [ThreadStatic]
    static byte[]? threadArray;

    const int ThreadArraySize = 65536;

    [SkipLocalsInit]
    public static byte[] Stack1024<T>(T value, MessagePackSerializerOptions options)
    {
        if (!options.Resolver.TryGetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T>(out var formatter)) throw new NotSupportedException();
        Span<byte> scratch = stackalloc byte[1024];
        return Write(scratch, formatter, value, options);
    }

    [SkipLocalsInit]
    public static byte[] Stack2048<T>(T value, MessagePackSerializerOptions options)
    {
        if (!options.Resolver.TryGetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T>(out var formatter)) throw new NotSupportedException();
        Span<byte> scratch = stackalloc byte[2048];
        return Write(scratch, formatter, value, options);
    }

    [SkipLocalsInit]
    public static byte[] Stack4096<T>(T value, MessagePackSerializerOptions options)
    {
        if (!options.Resolver.TryGetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T>(out var formatter)) throw new NotSupportedException();
        Span<byte> scratch = stackalloc byte[4096];
        return Write(scratch, formatter, value, options);
    }

    [SkipLocalsInit]
    public static byte[] Stack8192<T>(T value, MessagePackSerializerOptions options)
    {
        if (!options.Resolver.TryGetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T>(out var formatter)) throw new NotSupportedException();
        Span<byte> scratch = stackalloc byte[8192];
        return Write(scratch, formatter, value, options);
    }

    [SkipLocalsInit]
    public static byte[] Stack16384<T>(T value, MessagePackSerializerOptions options)
    {
        if (!options.Resolver.TryGetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T>(out var formatter)) throw new NotSupportedException();
        Span<byte> scratch = stackalloc byte[16384];
        return Write(scratch, formatter, value, options);
    }

    public static byte[] ThreadArray<T>(T value, MessagePackSerializerOptions options)
    {
        if (!options.Resolver.TryGetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T>(out var formatter)) throw new NotSupportedException();
        var array = threadArray ?? new byte[ThreadArraySize];
        threadArray = null;
        try
        {
            return Write(array, formatter, value, options);
        }
        finally
        {
            threadArray = array;
        }
    }

    [SkipLocalsInit]
    public static byte[] ByLastSize<T>(T value, MessagePackSerializerOptions options)
    {
        if (!options.Resolver.TryGetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T>(out var formatter)) throw new NotSupportedException();
        if (LeftTheStack<T>.Value)
        {
            return WithThreadArray(formatter, value, options);
        }

        Span<byte> scratch = stackalloc byte[1024];
        var buffer = new ArrayPoolListWriteBuffer(scratch);
        try
        {
            var state = new SerializeState(options.MaxDepth);
            formatter.Serialize(ref buffer, ref state, value);
            if (options.MessageProcessor != null) throw new NotSupportedException();
            if (buffer.BytesWritten > 1024)
            {
                LeftTheStack<T>.Value = true;
            }
            return buffer.ToArray();
        }
        finally
        {
            buffer.Dispose();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static byte[] WithThreadArray(IMessagePackFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T> formatter, T value, MessagePackSerializerOptions options)
        {
            var array = threadArray ?? new byte[ThreadArraySize];
            threadArray = null;
            try
            {
                return Write(array, formatter, value, options);
            }
            finally
            {
                threadArray = array;
            }
        }
    }

    public static void PrintSmallestScratch<T>(string name, T value)
    {
        var options = MessagePackSerializerOptions.Default;
        var formatter = options.Resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T>();
        var length = MessagePackSerializer.Serialize(value).Length;
        for (int size = 16; size <= 1 << 20; size += 16)
        {
            var buffer = new ArrayPoolListWriteBuffer(new byte[size]);
            try
            {
                var state = new SerializeState(options.MaxDepth);
                formatter.Serialize(ref buffer, ref state, value);
                if (buffer.GetWrittenSegments().SegmentCount <= 1)
                {
                    Console.WriteLine($"{name}: {length} bytes, stays in a scratch span of {size} bytes or more");
                    return;
                }
            }
            finally
            {
                buffer.Dispose();
            }
        }
    }

    static class LeftTheStack<T>
    {
        public static bool Value;
    }

    // the rest of Serialize, in the caller's frame as it is there
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static byte[] Write<T>(Span<byte> scratch, IMessagePackFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T> formatter, T value, MessagePackSerializerOptions options)
    {
        var buffer = new ArrayPoolListWriteBuffer(scratch);
        try
        {
            var state = new SerializeState(options.MaxDepth);
            formatter.Serialize(ref buffer, ref state, value);
            if (options.MessageProcessor != null) throw new NotSupportedException();
            return buffer.ToArray();
        }
        finally
        {
            buffer.Dispose();
        }
    }
}

[V3::MessagePack.MessagePackObject]
public partial class ScratchStrings
{
    [V3::MessagePack.Key(0)]
    public string? s0 { get; set; }
    [V3::MessagePack.Key(1)]
    public string? s1 { get; set; }
    [V3::MessagePack.Key(2)]
    public string? s2 { get; set; }
    [V3::MessagePack.Key(3)]
    public string? s3 { get; set; }
    [V3::MessagePack.Key(4)]
    public string? s4 { get; set; }
    [V3::MessagePack.Key(5)]
    public string? s5 { get; set; }
    [V3::MessagePack.Key(6)]
    public string? s6 { get; set; }
    [V3::MessagePack.Key(7)]
    public string? s7 { get; set; }
}
