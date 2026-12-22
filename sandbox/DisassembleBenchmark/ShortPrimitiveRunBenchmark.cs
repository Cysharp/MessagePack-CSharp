using BenchmarkDotNet.Attributes;
using MessagePack;
using MessagePack.Formatters;
using SerializerFoundation;
using R = SerializerFoundation.ReadOnlySpanReadBuffer;
using W = SerializerFoundation.ArrayPoolListWriteBuffer;

// Short runs through the primitive collection formatters (int[], long[], float[], double[] ...).
//
// The element codecs (IElementCodec.WriteElements / ReadElements) are built for long runs: vector lanes, region
// reservations, and a large frame. A short run mostly pays for entering the method. Real payloads carry many empty
// and few-element collections (the CITM catalog has 8,685 objects with an empty int[] each), where that entry cost
// is most of the work: serializing that catalog, the generic per-element ArrayFormatter<int> beat the vectorized
// formatter.
//
// Candidates, each called through IMessagePackFormatter<T[]> from its own call site (one call site shared by the
// three would turn polymorphic and charge every row for it):
//   ShortRun    - the library: ElementRun.WriteRun / ReadRun writes a run below IElementCodec.ShortRunLength inline,
//                 with the codec's per-element writer and reader, and calls WriteElements / ReadElements for the rest
//   LongRunOnly - the shape before: array header, then WriteElements / ReadElements whatever the length
//   PerElement  - the generic ArrayFormatter<T>: a formatter call per element
//
// Shape: 1,024 arrays of one length written into one buffer / read from one payload (reads refill arrays of the same
// length, so no row allocates). Values are wide (5-byte int32, 9-byte int64, 5-byte float32, 9-byte float64), the
// size of the ids in the CITM catalog. Setup checks that the three writers produce the same bytes and the three
// readers the same values.
//
// MEASURED (i7-13700KF AVX2, --iterations=8, ns per array, in-run, ShortRun / LongRunOnly / PerElement):
//   Serialize   int32                  int64                  float32              float64
//      0        1.11 /  3.17 /  1.30   1.11 /  2.57 /  1.31   1.10 / 2.53 /  1.30   1.09 /  2.48 /  1.28
//      1        2.58 /  4.62 /  2.84   2.67 /  4.27 /  2.78   1.92 / 3.50 /  2.00   1.95 /  3.54 /  1.98
//      3        4.83 /  6.69 /  5.57   4.80 /  6.74 /  5.78   2.71 / 4.30 /  3.43   2.90 /  4.33 /  3.56
//      7        9.60 / 10.41 / 10.63   9.79 / 10.61 / 11.23   4.35 / 5.57 /  6.59   5.18 /  5.79 /  6.99
//      8       10.07 / 11.77 / 12.27   6.30 /  6.29 / 12.44   4.52 / 4.75 /  6.82   5.73 /  5.75 /  7.81
//     15       17.92 / 20.22 / 21.71  14.84 / 14.60 / 21.90   6.21 / 6.13 / 11.37   7.71 /  7.49 / 13.02
//     16        5.88 /  5.76 / 24.03  11.17 / 11.09 / 23.47   6.49 / 6.38 / 13.49   7.56 /  7.54 / 13.22
//     32        8.92 /  9.49 / 51.16  18.32 / 19.35 / 50.69   7.52 / 7.71 / 24.54  11.32 / 11.24 / 27.13
//   Deserialize
//      0        1.62 /  1.57 /  1.65   1.63 /  1.62 /  1.64   1.64 /  1.63 /  1.67   1.63 /  1.59 /  1.65
//      1        3.99 /  5.01 /  4.25   4.19 /  4.98 /  4.18   3.07 /  4.01 /  3.27   3.19 /  3.99 /  3.41
//      3       12.21 / 13.51 / 12.48  13.14 / 12.73 / 12.74   5.38 /  6.06 /  5.54   5.51 /  6.18 /  5.61
//      7       26.66 / 29.83 / 26.67  25.91 / 29.91 / 25.76  10.15 / 10.88 / 10.27   6.46 /  6.46 / 10.93
//      8       29.94 / 34.43 / 29.85  19.48 / 19.43 / 28.94   6.11 /  6.07 / 11.33   7.70 /  7.77 / 12.26
//     15       54.54 / 62.92 / 53.81  29.83 / 30.54 / 53.31   9.11 /  8.82 / 19.60  12.16 / 12.13 / 21.48
//     16       35.58 / 34.75 / 66.30  33.56 / 33.69 / 65.20  10.79 / 10.27 / 18.82  11.42 / 11.54 / 19.82
//     32       62.63 / 61.05 / 115.9  38.66 / 40.07 / 132.0  12.82 / 12.57 / 38.46  20.28 / 20.15 / 40.55
// Below its ShortRunLength (int32 16, int64 8, float32 8, float64 4) ShortRun is the fastest of the three or within
// the error of the fastest; from that length on it is LongRunOnly. An empty array costs 1.4 to 2.1 ns less to write.
// Reading an empty array was already an early return and does not move.
//
// MEASURED (the seam of float32 and float64, whose first lanes start at 4 and 2 elements; both codecs temporarily at
// ShortRunLength 8, ns per array, element loop / codec):
//   float32 serialize    2: 2.36 / 3.95   4: 3.09 / 4.68   7:  4.20 /  5.70
//   float32 deserialize  2: 4.06 / 5.46   4: 6.22 / 7.01   7:  9.60 / 10.83
//   float64 serialize    3: 2.84 / 4.56   4: 3.30 / 4.20   7:  4.83 /  5.67
//   float64 deserialize  3: 5.36 / 6.26   4: 6.42 / 5.25   7: 10.75 /  6.69
// float32 is ahead element by element in both directions up to 7, so its ShortRunLength is 8. float64 is ahead up to
// 7 when writing but only up to 3 when reading (from 4 the decode lanes win by 1 to 4 ns); one value serves both
// directions, so it is 4, the one that loses in neither. The integer codecs take their first lane (16, 8): below it
// WriteElements / ReadElements are scalar anyway.
//
// VERDICT: ElementRun in front of the codecs. Not measured on AVX-512 or Arm64; the float seams are from this
// machine only, and either side of a seam writes the same bytes.
public abstract class ShortPrimitiveRunBenchmark<T>
    where T : unmanaged
{
    const int ArrayCount = 1024;

    [Params(0, 1, 3, 7, 8, 15, 16, 32)]
    public int Length;

    T[][] arrays = null!;
    T[][] targets = null!;
    byte[] payload = null!;
    int maxDepth;

    IMessagePackFormatter<W, R, T[]?> shortRun = null!;
    IMessagePackFormatter<W, R, T[]?> longRunOnly = null!;
    IMessagePackFormatter<W, R, T[]?> perElement = null!;

    protected abstract T Make(int index);

    protected abstract IMessagePackFormatter<W, R, T[]?> CreateLongRunOnly();

    [GlobalSetup]
    public void Setup()
    {
        var options = MessagePackSerializerOptions.Default;
        maxDepth = options.MaxDepth;
        shortRun = options.Resolver.GetFormatter<W, R, T[]?>();
        if (!shortRun.GetType().Name.StartsWith("PrimitiveArrayFormatter", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The default resolver must serve the primitive array formatter: " + shortRun.GetType());
        }
        longRunOnly = CreateLongRunOnly();
        var generic = new ArrayFormatter<W, R, T>();
        generic.Initialize(options.Resolver);
        perElement = generic;

        arrays = new T[ArrayCount][];
        targets = new T[ArrayCount][];
        for (int i = 0; i < ArrayCount; i++)
        {
            arrays[i] = new T[Length];
            targets[i] = new T[Length];
            for (int j = 0; j < Length; j++)
            {
                arrays[i][j] = Make((i * 31) + j);
            }
        }

        payload = ToArray(shortRun);
        if (!ToArray(longRunOnly).AsSpan().SequenceEqual(payload) || !ToArray(perElement).AsSpan().SequenceEqual(payload))
        {
            throw new InvalidOperationException("The three writers must produce the same bytes.");
        }
        DeserializeShortRun();
        CheckTargets();
        DeserializeLongRunOnly();
        CheckTargets();
        DeserializePerElement();
        CheckTargets();
    }

    byte[] ToArray(IMessagePackFormatter<W, R, T[]?> formatter)
    {
        Span<byte> scratch = stackalloc byte[1024];
        var buffer = new W(scratch);
        try
        {
            var state = new SerializeState(maxDepth);
            foreach (var array in arrays)
            {
                formatter.Serialize(ref buffer, ref state, array);
            }
            return buffer.ToArray();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    void CheckTargets()
    {
        for (int i = 0; i < ArrayCount; i++)
        {
            if (!targets[i].AsSpan().SequenceEqual(arrays[i]))
            {
                throw new InvalidOperationException("A reader produced other values.");
            }
            targets[i].AsSpan().Clear();
        }
    }

    [Benchmark]
    public long SerializeShortRun()
    {
        var formatter = shortRun;
        Span<byte> scratch = stackalloc byte[1024];
        var buffer = new W(scratch);
        try
        {
            var state = new SerializeState(maxDepth);
            foreach (var array in arrays)
            {
                formatter.Serialize(ref buffer, ref state, array);
            }
            return buffer.BytesWritten;
        }
        finally
        {
            buffer.Dispose();
        }
    }

    [Benchmark]
    public long SerializeLongRunOnly()
    {
        var formatter = longRunOnly;
        Span<byte> scratch = stackalloc byte[1024];
        var buffer = new W(scratch);
        try
        {
            var state = new SerializeState(maxDepth);
            foreach (var array in arrays)
            {
                formatter.Serialize(ref buffer, ref state, array);
            }
            return buffer.BytesWritten;
        }
        finally
        {
            buffer.Dispose();
        }
    }

    [Benchmark]
    public long SerializePerElement()
    {
        var formatter = perElement;
        Span<byte> scratch = stackalloc byte[1024];
        var buffer = new W(scratch);
        try
        {
            var state = new SerializeState(maxDepth);
            foreach (var array in arrays)
            {
                formatter.Serialize(ref buffer, ref state, array);
            }
            return buffer.BytesWritten;
        }
        finally
        {
            buffer.Dispose();
        }
    }

    [Benchmark]
    public long DeserializeShortRun()
    {
        var formatter = shortRun;
        var buffer = new R(payload);
        var state = new DeserializeState(maxDepth, payload.Length);
        var into = targets;
        long total = 0;
        for (int i = 0; i < into.Length; i++)
        {
            T[]? value = into[i];
            formatter.Deserialize(ref buffer, ref state, ref value);
            total += value!.Length;
        }
        return total + buffer.BytesConsumed;
    }

    [Benchmark]
    public long DeserializeLongRunOnly()
    {
        var formatter = longRunOnly;
        var buffer = new R(payload);
        var state = new DeserializeState(maxDepth, payload.Length);
        var into = targets;
        long total = 0;
        for (int i = 0; i < into.Length; i++)
        {
            T[]? value = into[i];
            formatter.Deserialize(ref buffer, ref state, ref value);
            total += value!.Length;
        }
        return total + buffer.BytesConsumed;
    }

    [Benchmark]
    public long DeserializePerElement()
    {
        var formatter = perElement;
        var buffer = new R(payload);
        var state = new DeserializeState(maxDepth, payload.Length);
        var into = targets;
        long total = 0;
        for (int i = 0; i < into.Length; i++)
        {
            T[]? value = into[i];
            formatter.Deserialize(ref buffer, ref state, ref value);
            total += value!.Length;
        }
        return total + buffer.BytesConsumed;
    }
}

public class ShortInt32RunBenchmark : ShortPrimitiveRunBenchmark<int>
{
    protected override int Make(int index) => 337_100_000 + index;

    protected override IMessagePackFormatter<W, R, int[]?> CreateLongRunOnly() => new LongRunOnlyArrayFormatter<int, Int32ElementCodec>();
}

public class ShortInt64RunBenchmark : ShortPrimitiveRunBenchmark<long>
{
    protected override long Make(int index) => 1_000_000_000_000L + index;

    protected override IMessagePackFormatter<W, R, long[]?> CreateLongRunOnly() => new LongRunOnlyArrayFormatter<long, Int64ElementCodec>();
}

public class ShortSingleRunBenchmark : ShortPrimitiveRunBenchmark<float>
{
    protected override float Make(int index) => index * 1.5f;

    protected override IMessagePackFormatter<W, R, float[]?> CreateLongRunOnly() => new LongRunOnlyArrayFormatter<float, SingleElementCodec>();
}

public class ShortDoubleRunBenchmark : ShortPrimitiveRunBenchmark<double>
{
    protected override double Make(int index) => index * 1.5;

    protected override IMessagePackFormatter<W, R, double[]?> CreateLongRunOnly() => new LongRunOnlyArrayFormatter<double, DoubleElementCodec>();
}

// PrimitiveArrayFormatter as it was before ElementRun: the codec's long-run methods for every length
file sealed class LongRunOnlyArrayFormatter<T, TCodec> : IMessagePackFormatter<W, R, T[]?>
    where T : unmanaged
    where TCodec : struct, IElementCodec<T>
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref W buffer, ref SerializeState state, T[]? value)
    {
        if (value == null)
        {
            buffer.WriteNil();
            return;
        }
        buffer.WriteArrayHeader(value.Length);
        default(TCodec).WriteElements(ref buffer, value);
    }

    public void Deserialize(ref R buffer, ref DeserializeState state, ref T[]? value)
    {
        if (buffer.TryReadNil())
        {
            value = null;
            return;
        }
        int count = buffer.ReadArrayHeader(ref state);
        if (count == 0)
        {
            value = [];
            return;
        }
        var result = (value != null && value.Length == count) ? value : GC.AllocateUninitializedArray<T>(count);
        default(TCodec).ReadElements(ref buffer, result);
        value = result;
    }
}
