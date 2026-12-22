// MsgPack104: the element formatter and the candidates deliberately use the same buffer operations.
#pragma warning disable MsgPack104

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using MessagePack;
using MessagePack.Formatters;
using SerializerFoundation;
using StringCollectionLoop;

// Json2's second hand-over (2026-12-16), item 2: a loop of its own for the collections of strings. ArrayFormatter<string>
// and DictionaryFormatter<string, V> call the element formatter through its interface for every element; dynamic PGO
// sees through that call, a compiler ahead of time does not. Json2 tests the formatter for the stock one (a sealed
// class, the test the generated code already makes for a string member, IsStockString) and then runs a loop that calls
// the buffer directly, in a method of its own. It measured, for 2,000 elements: string[] written 8-11% faster under the
// JIT and 28-34% under Native AOT, read 9-17% / 5-16%; Dictionary<string, string> written 36-42% / 30% faster,
// Dictionary<string, int> read 11-13%.
//
// Stock uses the library's collection formatters with PerElementStringFormatter to keep the per-element path
// even after the library adopted the loops. Loop uses the original StockLoop* candidates, including the string[]
// write loop under the JIT. Each collection holds 2,000 elements with strings of 8 to 20 ASCII characters.
//
// Usage:
//   dotnet run -c Release -- --stringloop-ab            (every row in one process, in turn; with DOTNET_TieredPGO=0 too)
//   dotnet run -c Release -- --filter "StringCollectionLoopBenchmark*" --iterations=10 --no-disasm
//
// FIRST MEASURED, AND WRONG (2026-12-16; --stringloop-ab with the two rows of a pair in a fixed order, Stock then Loop):
// reads 0.76-0.92 and writes 0.91-1.04 with dynamic PGO, everything 0.81-0.94 without. The place in the round counts
// for rows that allocate: two rows of the SAME code, in that order, read 0.92-0.98 of each other here and 0.67-0.84 for
// a whole document. InProcessComparison now has the rows of a pair change places every round.
//
// MEASURED (the same day; Core i7-13700KF, .NET 11.0.0): the loops PUT INTO THE LIBRARY (a class, now StringCollectionLoops, called from
// ArrayFormatter, ListFormatter, CollectionReads.ReadArray and DictionaryFormatter, for string[], List<string> and
// Dictionary<string, V> with V string, int, long, double or bool) and switched off and on by a static flag, one process,
// the pair changing places every round; 32 rounds x 300 calls, the mean of the middle half; on against off, three runs
// with dynamic PGO | two with DOTNET_TieredPGO=0:
//   same code twice (the control)   0.99-1.07 (string[] and List<string> read 1.06 and 1.07 in one of two runs)
//   string[] write                  0.98-1.00 | 0.99-1.00   (the loop was used only where there is no JIT: under it
//                                                           string[] gained nothing and List<string> lost 2-5%)
//   string[] read                   0.94-1.01 | 0.89-0.93
//   List<string> write              0.98-1.00 | 1.00-1.02   (as string[])
//   List<string> read               0.91-0.94 | 0.93-0.94
//   Dictionary<string, string> w    0.92-0.94 | 0.94-0.95
//   Dictionary<string, string> r    0.91-0.92 | 0.91-0.92
//   Dictionary<string, int> write   0.91-0.96 | 0.85-0.86
//   Dictionary<string, int> read    0.90-0.92 | 0.86-0.94
//   Dictionary<string, long> write  0.93-0.97 | 0.83-0.86
//   Dictionary<string, long> read   0.81-0.92 | 0.89
//   per-element route, us (PGO): string[] 11.0 written, 16.4 read; <string, string> 40.5, 54.0; <string, int> 16.0, 39.9
// The documents the same way (AnswerBenchmark, AnswerMapBenchmark; RedoxBenchmark's citm_catalog, update-center,
// github_events, twitter, apache_builds, instruments; serialize and deserialize, both contracts): 0.96-1.06 on against
// off, and 0.93-1.06 for the same code twice. Nothing there.
// VERDICT, UNDER THE JIT: TRIED IN THE LIBRARY AND TAKEN OUT AGAIN (neuecc, the same day; see below for what Native AOT
// showed and what became of it; TestResults/fastpath-probe/string-collection-loops.patch,
// 539 lines with its test, every test passing). It is worth 6-10% on a payload that IS such a collection, up to 17% for
// string keys with integers, and nothing that can be measured on an object graph with such collections in it: too
// little for five call sites in the stock formatters. Json2's 36-42% on writing Dictionary<string, string> is not here.
// The candidates below (StockLoop*) are what those loops were written from.
// NATIVE AOT, MEASURED LATER THE SAME DAY (sandbox/AotProbe, part `loops`; the patch applied again with a switch in the
// library, off and on in one process, the pair changing places every round; Core i7-13700KF, default instruction set;
// on against off, two runs; with the ASCII head narrowed in the string writer (WriteString.cs), which makes the strings cheaper
// and the loop a larger share):
//                                          Native AOT     the JIT
//   string[], List<string>   write         0.85-0.87      0.98-1.02
//                            read          0.91-0.94      0.80-1.01
//   Dictionary<string, string|int|long>    0.90-0.96      0.84-1.01
//   500 records of 4 tags + 4 pairs        0.94-0.96      0.97-1.01
// Never slower; where there is no JIT to devirtualize the formatter call, the loops are worth 4 to 15%, also on a graph
// of small records. (Json2's 28-34% under AOT is not here either.)
// VERDICT: BACK IN THE LIBRARY (neuecc, 2026-12-17, on these figures), as a change of its own:
// src/MessagePack/Formatters/StringCollectionLoops.cs and its call sites, tests/MessagePack.Tests/StringCollectionLoopTests.cs,
// and two tests in tests/MessagePack.Tests.NativeAot (known bytes and a large round trip), which is where the loops
// that write string[] and List<string> run at all.
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class StringCollectionLoopBenchmark
{
    const int Count = 2000;

    string[] array = default!;
    Dictionary<string, string> stringMap = default!;
    Dictionary<string, int> intMap = default!;
    byte[] arrayBytes = default!;
    byte[] stringMapBytes = default!;
    byte[] intMapBytes = default!;
    MessagePackSerializerOptions perElement = default!;
    MessagePackSerializerOptions loop = default!;

    [GlobalSetup]
    public void Setup()
    {
        var rand = new Random(42);
        string Next()
        {
            var chars = new char[rand.Next(8, 21)];
            for (int i = 0; i < chars.Length; i++) chars[i] = (char)rand.Next('a', 'z' + 1);
            return new string(chars);
        }

        array = new string[Count];
        stringMap = new Dictionary<string, string>(Count);
        intMap = new Dictionary<string, int>(Count);
        for (int i = 0; i < Count; i++)
        {
            array[i] = Next();
            stringMap[Next() + i] = Next();
            intMap[Next() + i] = rand.Next(-100000, 100000);
        }

        perElement = new MessagePackSerializerOptions([new PerElementStringFormatterFactory(), MessagePackFormatterFactory.Default]);
        loop = new MessagePackSerializerOptions(MessagePackFormatterFactory.Combine(
            new MapFactoryResolver(
                (typeof(string[]), new StockLoopStringArrayFormatterFactory()),
                (typeof(Dictionary<string, string>), new StockLoopStringStringDictionaryFormatterFactory()),
                (typeof(Dictionary<string, int>), new StockLoopStringInt32DictionaryFormatterFactory())),
            MessagePackFormatterFactory.Default));

        arrayBytes = ArrayWriteStock();
        stringMapBytes = StringMapWriteStock();
        intMapBytes = IntMapWriteStock();

        // the candidates write the same bytes and read the same values, nulls included
        Same(ArrayWriteLoop(), arrayBytes, nameof(ArrayWriteLoop));
        Same(StringMapWriteLoop(), stringMapBytes, nameof(StringMapWriteLoop));
        Same(IntMapWriteLoop(), intMapBytes, nameof(IntMapWriteLoop));
        if (!ArrayReadStock().AsSpan().SequenceEqual(array)) throw new InvalidOperationException("verify failed: ArrayReadStock");
        if (!SameMap(StringMapReadStock(), stringMap)) throw new InvalidOperationException("verify failed: StringMapReadStock");
        if (!SameMap(IntMapReadStock(), intMap)) throw new InvalidOperationException("verify failed: IntMapReadStock");
        if (!ArrayReadLoop().AsSpan().SequenceEqual(array)) throw new InvalidOperationException("verify failed: ArrayReadLoop");
        if (!SameMap(StringMapReadLoop(), stringMap)) throw new InvalidOperationException("verify failed: StringMapReadLoop");
        if (!SameMap(IntMapReadLoop(), intMap)) throw new InvalidOperationException("verify failed: IntMapReadLoop");
        var withNull = new string?[] { "a", null, "", "あい" };
        var withNullBytes = MessagePackSerializer.Serialize(withNull, perElement);
        Same(MessagePackSerializer.Serialize(withNull, loop), withNullBytes, "an array with a null");
        if (!MessagePackSerializer.Deserialize<string?[]>(withNullBytes, loop)!.AsSpan().SequenceEqual(withNull)) throw new InvalidOperationException("verify failed: an array with a null, read");
        var nullValue = new Dictionary<string, string> { ["k"] = null! };
        Same(MessagePackSerializer.Serialize(nullValue, loop), MessagePackSerializer.Serialize(nullValue, perElement), "a map with a null value");
        Same(MessagePackSerializer.Serialize<string[]?>(null, loop), [0xc0], "a null array");
        Same(MessagePackSerializer.Serialize(Array.Empty<string>(), loop), [0x90], "an empty array");
        CheckNilMap<string>(loop);
        CheckNilMap<int>(loop);

        static void CheckNilMap<TValue>(MessagePackSerializerOptions options)
        {
            // The nil must leave the next map untouched, both on a fresh read and when populating a dictionary.
            var input = new ReadOnlySpanReadBuffer([0xc0, 0x80]);
            var map = MessagePackSerializer.Deserialize<ReadOnlySpanReadBuffer, Dictionary<string, TValue>?>(ref input, options);
            if (map != null || input.BytesRemaining != 1) throw new InvalidOperationException($"verify failed: nil before a {typeof(TValue).Name} map");
            map = new Dictionary<string, TValue>();
            MessagePackSerializer.Deserialize([0xc0], ref map, options);
            if (map != null) throw new InvalidOperationException($"verify failed: nil into an existing {typeof(TValue).Name} map");
        }

        static void Same(byte[] actual, byte[] expected, string label)
        {
            if (!actual.AsSpan().SequenceEqual(expected)) throw new InvalidOperationException($"verify failed: {label}");
        }

        static bool SameMap<TValue>(Dictionary<string, TValue> actual, Dictionary<string, TValue> expected)
            => actual.Count == expected.Count && expected.All(kv => actual.TryGetValue(kv.Key, out var v) && EqualityComparer<TValue>.Default.Equals(v, kv.Value));
    }

    [BenchmarkCategory("ArrayWrite"), Benchmark(Baseline = true)]
    public byte[] ArrayWriteStock() => MessagePackSerializer.Serialize(array, perElement);

    [BenchmarkCategory("ArrayWrite"), Benchmark]
    public byte[] ArrayWriteLoop() => MessagePackSerializer.Serialize(array, loop);

    [BenchmarkCategory("ArrayRead"), Benchmark(Baseline = true)]
    public string[] ArrayReadStock() => MessagePackSerializer.Deserialize<string[]>(arrayBytes, perElement)!;

    [BenchmarkCategory("ArrayRead"), Benchmark]
    public string[] ArrayReadLoop() => MessagePackSerializer.Deserialize<string[]>(arrayBytes, loop)!;

    [BenchmarkCategory("StringMapWrite"), Benchmark(Baseline = true)]
    public byte[] StringMapWriteStock() => MessagePackSerializer.Serialize(stringMap, perElement);

    [BenchmarkCategory("StringMapWrite"), Benchmark]
    public byte[] StringMapWriteLoop() => MessagePackSerializer.Serialize(stringMap, loop);

    [BenchmarkCategory("StringMapRead"), Benchmark(Baseline = true)]
    public Dictionary<string, string> StringMapReadStock() => MessagePackSerializer.Deserialize<Dictionary<string, string>>(stringMapBytes, perElement)!;

    [BenchmarkCategory("StringMapRead"), Benchmark]
    public Dictionary<string, string> StringMapReadLoop() => MessagePackSerializer.Deserialize<Dictionary<string, string>>(stringMapBytes, loop)!;

    [BenchmarkCategory("IntMapWrite"), Benchmark(Baseline = true)]
    public byte[] IntMapWriteStock() => MessagePackSerializer.Serialize(intMap, perElement);

    [BenchmarkCategory("IntMapWrite"), Benchmark]
    public byte[] IntMapWriteLoop() => MessagePackSerializer.Serialize(intMap, loop);

    [BenchmarkCategory("IntMapRead"), Benchmark(Baseline = true)]
    public Dictionary<string, int> IntMapReadStock() => MessagePackSerializer.Deserialize<Dictionary<string, int>>(intMapBytes, perElement)!;

    [BenchmarkCategory("IntMapRead"), Benchmark]
    public Dictionary<string, int> IntMapReadLoop() => MessagePackSerializer.Deserialize<Dictionary<string, int>>(intMapBytes, loop)!;

    /// <summary>--stringloop-ab: the rows in one process, in turn (see <see cref="InProcessComparison"/>).</summary>
    public static void Compare()
    {
        var b = new StringCollectionLoopBenchmark();
        b.Setup();
        InProcessComparison.Run(
        [
            (nameof(ArrayWriteStock), () => b.ArrayWriteStock()), (nameof(ArrayWriteLoop), () => b.ArrayWriteLoop()),
            (nameof(ArrayReadStock), () => b.ArrayReadStock()), (nameof(ArrayReadLoop), () => b.ArrayReadLoop()),
            (nameof(StringMapWriteStock), () => b.StringMapWriteStock()), (nameof(StringMapWriteLoop), () => b.StringMapWriteLoop()),
            (nameof(StringMapReadStock), () => b.StringMapReadStock()), (nameof(StringMapReadLoop), () => b.StringMapReadLoop()),
            (nameof(IntMapWriteStock), () => b.IntMapWriteStock()), (nameof(IntMapWriteLoop), () => b.IntMapWriteLoop()),
            (nameof(IntMapReadStock), () => b.IntMapReadStock()), (nameof(IntMapReadLoop), () => b.IntMapReadLoop()),
        ], pair: true, rounds: 31, calls: 300);
    }
}

/// <summary>
/// Rows measured in ONE process, in turn, round after round (Stopwatch). A row of BenchmarkDotNet's is a process of
/// its own, and rows that allocate or transcode land several percent apart from one process to the next for the same
/// code (WriteFlatProbeBenchmark's header has the case); here the rows share the data and the process.
/// What the rows may also share is a call site that dynamic PGO devirtualizes for one of them only: run with
/// DOTNET_TieredPGO=0 as well, where every row pays its interface calls.
/// THE PLACE IN THE ROUND COUNTS for rows that allocate: of two rows of the SAME code, the second read 0.92-0.98 of
/// the first for the collections and 0.67-0.84 for whole documents (2026-12-16, the pairs in a fixed order). So in
/// pair mode the two rows of a pair change places every round, and a row's figure is the mean of the middle half of
/// its rounds, which has as many rounds from either place. Check with a pair of the same code before believing a pair.
/// </summary>
public static class InProcessComparison
{
    /// <param name="pair">The rows come in pairs (a baseline and a candidate); otherwise the first row is the baseline of all.</param>
    /// <param name="rotate">Without pairs: every round starts one row further on, so each row has every place in turn.</param>
    /// <param name="nanoseconds">Print ns/op instead of us/op.</param>
    /// <param name="perCall">How many operations one call of a row is: the figures are for one.</param>
    public static void Run((string Name, Action Run)[] rows, bool pair, int rounds, int calls, bool rotate = false, bool nanoseconds = false, int perCall = 1)
    {
        var scale = (nanoseconds ? 1000.0 : 1.0) / perCall;
        // to Tier 1 first: calls, then time for the background compiler, several times over
        for (int round = 0; round < 8; round++)
        {
            foreach (var row in rows)
            {
                for (int i = 0; i < Math.Max(calls, 300); i++) row.Run();
            }
            Thread.Sleep(400);
        }

        if (pair) rounds += rounds & 1; // as many rounds from either place
        var times = new double[rows.Length][];
        for (int r = 0; r < rows.Length; r++) times[r] = new double[rounds];
        for (int round = 0; round < rounds; round++)
        {
            for (int at = 0; at < rows.Length; at++)
            {
                // in pair mode the two rows of a pair change places every other round
                int r = pair ? ((round & 1) == 1 ? at ^ 1 : at) : rotate ? (at + round) % rows.Length : at;
                var run = rows[r].Run;
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < calls; i++) run();
                times[r][round] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMicroseconds / calls;
            }
        }

        Console.WriteLine($"{rounds} rounds x {calls} calls, {(nanoseconds ? "ns" : "us")}/op: fastest round | middle half's mean | that against the baseline{(Environment.GetEnvironmentVariable("DOTNET_TieredPGO") == "0" ? "   (TieredPGO=0)" : "")}");
        double baseline = 0;
        for (int r = 0; r < rows.Length; r++)
        {
            Array.Sort(times[r]);
            var middle = times[r].Skip(rounds / 4).Take(rounds - 2 * (rounds / 4)).Average();
            if (pair ? r % 2 == 0 : r == 0)
            {
                baseline = middle;
            }
            Console.WriteLine($"  {rows[r].Name,-32} {times[r][0] * scale,9:F3} | {middle * scale,9:F3} | {middle / baseline:F2}");
        }
    }
}

namespace StringCollectionLoop
{
    // Same method bodies as StringFormatter, but a different sealed type so IsBuiltInString returns false.
    // Calling the buffer directly keeps an extra forwarding call out of the per-element measurement.
    sealed class PerElementStringFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, string?>
        where TWriteBuffer : struct, IWriteBuffer, allows ref struct
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        public void Initialize(MessagePackFormatterResolver resolver) { }

        public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, string? value)
            => buffer.WriteString(value);

        public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref string? value)
            => value = buffer.ReadString();
    }

    sealed partial class PerElementStringFormatterFactory : MessagePackFormatterFactory
    {
        public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
            => type == typeof(string) ? new PerElementStringFormatter<TWriteBuffer, TReadBuffer>() : null;
    }

    // ------------------------------------------------------------------ string[]

    public sealed class StockLoopStringArrayFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, string?[]?>
        where TWriteBuffer : struct, IWriteBuffer, allows ref struct
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        IMessagePackFormatter<TWriteBuffer, TReadBuffer, string?> formatter = null!;

        public void Initialize(MessagePackFormatterResolver resolver)
        {
            formatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, string?>();
        }

        public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, string?[]? value)
        {
            if (value == null)
            {
                buffer.WriteNil();
                return;
            }

            var f = formatter;
            state.Enter();
            buffer.WriteArrayHeader(value.Length);
            if (f is StringFormatter<TWriteBuffer, TReadBuffer>)
            {
                WriteStock(ref buffer, value);
            }
            else
            {
                for (int i = 0; i < value.Length; i++)
                {
                    f.Serialize(ref buffer, ref state, value[i]);
                }
            }
            state.Exit();
        }

        // a method of its own: inside Serialize it would take from what the JIT inlines there
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void WriteStock(ref TWriteBuffer buffer, scoped ReadOnlySpan<string?> values)
        {
            for (int i = 0; i < values.Length; i++)
            {
                buffer.WriteString(values[i]);
            }
        }

        public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref string?[]? value)
        {
            if (buffer.TryReadNil())
            {
                value = null;
                return;
            }

            var count = buffer.ReadArrayHeader(ref state);
            if (count == 0)
            {
                value = [];
                return;
            }
            state.Enter();
            var f = formatter;
            var result = value != null && value.Length == count && value.GetType() == typeof(string[]) ? value : new string?[count];
            if (f is StringFormatter<TWriteBuffer, TReadBuffer>)
            {
                ReadStock(ref buffer, result);
            }
            else
            {
                var span = result.AsSpan();
                for (int i = 0; i < span.Length; i++)
                {
                    f.Deserialize(ref buffer, ref state, ref span[i]);
                }
            }
            value = result;
            state.Exit();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ReadStock(ref TReadBuffer buffer, scoped Span<string?> values)
        {
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = buffer.ReadString();
            }
        }
    }

    public sealed partial class StockLoopStringArrayFormatterFactory : MessagePackFormatterFactory
    {
        public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type) => new StockLoopStringArrayFormatter<TWriteBuffer, TReadBuffer>();
    }

    // ------------------------------------------------------------------ Dictionary<string, string>

    public sealed class StockLoopStringStringDictionaryFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Dictionary<string, string?>?>
        where TWriteBuffer : struct, IWriteBuffer, allows ref struct
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        IMessagePackFormatter<TWriteBuffer, TReadBuffer, string> keyFormatter = null!;
        IMessagePackFormatter<TWriteBuffer, TReadBuffer, string?> valueFormatter = null!;
        readonly DictionaryFormatter<TWriteBuffer, TReadBuffer, string, string?> stock = new(null);
        IEqualityComparer<string>? comparer;

        public void Initialize(MessagePackFormatterResolver resolver)
        {
            keyFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, string>();
            valueFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, string?>();
            stock.Initialize(resolver);
            comparer = resolver.HashFloodingResistant ? HashFloodingResistantEqualityComparer.Get<string>() : null; // as the stock formatter
        }

        public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Dictionary<string, string?>? value)
        {
            if (value == null)
            {
                buffer.WriteNil();
                return;
            }

            state.Enter();
            buffer.WriteMapHeader(value.Count);
            if (keyFormatter is StringFormatter<TWriteBuffer, TReadBuffer> && valueFormatter is StringFormatter<TWriteBuffer, TReadBuffer>)
            {
                WriteStock(ref buffer, value);
            }
            else
            {
                var kf = keyFormatter;
                var vf = valueFormatter;
                foreach (var kv in value)
                {
                    kf.Serialize(ref buffer, ref state, kv.Key);
                    vf.Serialize(ref buffer, ref state, kv.Value);
                }
            }
            state.Exit();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void WriteStock(ref TWriteBuffer buffer, Dictionary<string, string?> value)
        {
            foreach (var kv in value)
            {
                buffer.WriteString(kv.Key);
                buffer.WriteString(kv.Value);
            }
        }

        public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Dictionary<string, string?>? value)
        {
            if (value != null || !(keyFormatter is StringFormatter<TWriteBuffer, TReadBuffer> && valueFormatter is StringFormatter<TWriteBuffer, TReadBuffer>))
            {
                stock.Deserialize(ref buffer, ref state, ref value);
                return;
            }
            if (buffer.TryReadNil())
            {
                return;
            }

            var count = buffer.ReadMapHeader(ref state);
            state.Enter();
            var result = new Dictionary<string, string?>(ReadBufferExtensions.PresizeHashCapacity<KeyValuePair<string, string?>>(count, buffer.BytesRemaining), comparer);
            ReadStock(ref buffer, result, count);
            value = result;
            state.Exit();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ReadStock(ref TReadBuffer buffer, Dictionary<string, string?> result, int count)
        {
            for (int i = 0; i < count; i++)
            {
                var k = buffer.ReadString();
                MessagePackSerializationException.ThrowIfNullMapKey(k);
                ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(result, k!, out var exists);
                if (exists)
                {
                    MessagePackSerializationException.ThrowDuplicateMapKey();
                }
                slot = buffer.ReadString();
            }
        }
    }

    public sealed partial class StockLoopStringStringDictionaryFormatterFactory : MessagePackFormatterFactory
    {
        public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type) => new StockLoopStringStringDictionaryFormatter<TWriteBuffer, TReadBuffer>();
    }

    // ------------------------------------------------------------------ Dictionary<string, int>

    public sealed class StockLoopStringInt32DictionaryFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Dictionary<string, int>?>
        where TWriteBuffer : struct, IWriteBuffer, allows ref struct
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        IMessagePackFormatter<TWriteBuffer, TReadBuffer, string> keyFormatter = null!;
        IMessagePackFormatter<TWriteBuffer, TReadBuffer, int> valueFormatter = null!;
        readonly DictionaryFormatter<TWriteBuffer, TReadBuffer, string, int> stock = new(null);
        IEqualityComparer<string>? comparer;

        public void Initialize(MessagePackFormatterResolver resolver)
        {
            keyFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, string>();
            valueFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, int>();
            stock.Initialize(resolver);
            comparer = resolver.HashFloodingResistant ? HashFloodingResistantEqualityComparer.Get<string>() : null; // as the stock formatter
        }

        public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Dictionary<string, int>? value)
        {
            if (value == null)
            {
                buffer.WriteNil();
                return;
            }

            state.Enter();
            buffer.WriteMapHeader(value.Count);
            if (keyFormatter is StringFormatter<TWriteBuffer, TReadBuffer> && valueFormatter is Int32Formatter<TWriteBuffer, TReadBuffer>)
            {
                WriteStock(ref buffer, value);
            }
            else
            {
                var kf = keyFormatter;
                var vf = valueFormatter;
                foreach (var kv in value)
                {
                    kf.Serialize(ref buffer, ref state, kv.Key);
                    vf.Serialize(ref buffer, ref state, kv.Value);
                }
            }
            state.Exit();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void WriteStock(ref TWriteBuffer buffer, Dictionary<string, int> value)
        {
            foreach (var kv in value)
            {
                buffer.WriteString(kv.Key);
                buffer.WriteInt32(kv.Value);
            }
        }

        public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Dictionary<string, int>? value)
        {
            if (value != null || !(keyFormatter is StringFormatter<TWriteBuffer, TReadBuffer> && valueFormatter is Int32Formatter<TWriteBuffer, TReadBuffer>))
            {
                stock.Deserialize(ref buffer, ref state, ref value);
                return;
            }
            if (buffer.TryReadNil())
            {
                return;
            }

            var count = buffer.ReadMapHeader(ref state);
            state.Enter();
            var result = new Dictionary<string, int>(ReadBufferExtensions.PresizeHashCapacity<KeyValuePair<string, int>>(count, buffer.BytesRemaining), comparer);
            ReadStock(ref buffer, result, count);
            value = result;
            state.Exit();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ReadStock(ref TReadBuffer buffer, Dictionary<string, int> result, int count)
        {
            for (int i = 0; i < count; i++)
            {
                var k = buffer.ReadString();
                MessagePackSerializationException.ThrowIfNullMapKey(k);
                ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(result, k!, out var exists);
                if (exists)
                {
                    MessagePackSerializationException.ThrowDuplicateMapKey();
                }
                slot = buffer.ReadInt32();
            }
        }
    }

    public sealed partial class StockLoopStringInt32DictionaryFormatterFactory : MessagePackFormatterFactory
    {
        public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type) => new StockLoopStringInt32DictionaryFormatter<TWriteBuffer, TReadBuffer>();
    }
}
