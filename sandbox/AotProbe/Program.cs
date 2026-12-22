using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Unicode;
using AotProbe;
using MessagePack;

// Timings of the string paths under Native AOT (and, with `dotnet run`, under the JIT): the same rows, one process,
// the two rows of a pair changing places every round, a row's figure the mean of the middle half of its rounds.
//
//   read     an ASCII str: the library's TryReadString against the route it had before (Latin1.GetString)
//   write    a str: the library's TryWriteString against the route it had before (Utf8.FromUtf16)
//   loops    string[], List<string>, Dictionary<string, V>: the loops for strings of the collection formatters (StringCollectionLoops) off and on.
//            Compiled with -p:DefineConstants=STOCK_LOOPS_SWITCH only, and only with, for the time of the
//            measurement, a switch in src/MessagePack/Formatters/StringCollectionLoops.cs that IsBuiltInString tests:
//                public static class StringCollectionLoopsSwitch { public static bool Disabled; }
//
// A row of the library is not to be read against the row of the route before in the same run: the library's entry is
// one call deeper than the copy here, which is 1 to 2 ns a string (with the library set back to the transcoder alone
// the pairs read 1.03 to 1.33). Publish the library before and after, and compare the library rows of the two, each
// divided by its own row of the route before.
//
// Usage:
//   dotnet publish sandbox/AotProbe -c Release            then run bin/Release/net10.0/<rid>/publish/AotProbe.exe
//   dotnet publish sandbox/AotProbe -c Release -p:IlcInstructionSet=x86-64-v3       (AVX2: the blocks of sixteen)
//   dotnet run --project sandbox/AotProbe -c Release -p:PublishAot=false      (the JIT; with PublishAot left on, the
//                                         SDK tells the runtime that there is no dynamic code, and the library believes it)

var options = new MessagePackSerializerOptions(new MessagePackFormatterResolver(
[
    MessagePack.Generated.GeneratedMessagePackFormatterFactory.Instance,
    BuiltInFormatterFactory.Instance,
]));

Console.WriteLine($"{(RuntimeFeature.IsDynamicCodeCompiled ? "JIT" : "no dynamic code (Native AOT, or the JIT told so)")}, {RuntimeInformation.FrameworkDescription}; SSSE3 {Ssse3.IsSupported}, POPCNT {Popcnt.IsSupported}, AVX2 {Avx2.IsSupported}");
var random = new Random(42);
bool Wants(string part) => args.Length == 0 || args.Contains(part); // read, write, loops: the parts to run

// ------------------------------------------------------------------ read: an ASCII str

Console.WriteLine();
Console.WriteLine("read an ASCII str (ns a string): the route before | the library");
foreach (var (name, low, high) in !Wants("read") ? [] : new[] { ("1 to 8 chars", 1, 8), ("16 to 32 chars", 16, 32), ("64 to 128 chars", 64, 128) })
{
    const int Count = 10_000;
    var buffer = new byte[Count * 132 + 32];
    int length = 0;
    for (int n = 0; n < Count; n++)
    {
        var chars = new char[random.Next(low, high + 1)];
        for (int i = 0; i < chars.Length; i++) chars[i] = (char)random.Next('a', 'z' + 1);
        if (!MessagePackPrimitives.TryWriteString(buffer.AsSpan(length), new string(chars), out var written)) throw new InvalidOperationException();
        length += written;
    }
    for (int o = 0; o < length;)
    {
        var r0 = MessagePackPrimitives.TryReadString(buffer.AsSpan(o), out var v0, out var c0);
        var r1 = OldRoutes.TryReadString(buffer.AsSpan(o), out var v1, out var c1);
        if (r0 != DecodeResult.Success || r1 != r0 || v0 != v1 || c0 != c1) throw new InvalidOperationException("verify failed: read");
        o += c0;
    }
    Comparison.Run(
    [
        (name + ", Latin1.GetString", () =>
        {
            ReadOnlySpan<byte> source = buffer;
            for (int n = 0, o = 0; n < Count; n++)
            {
                OldRoutes.TryReadString(source.Slice(o), out _, out var consumed);
                o += consumed;
            }
        }),
        (name + ", library", () =>
        {
            ReadOnlySpan<byte> source = buffer;
            for (int n = 0, o = 0; n < Count; n++)
            {
                MessagePackPrimitives.TryReadString(source.Slice(o), out _, out var consumed);
                o += consumed;
            }
        }),
    ], rounds: 30, calls: 30, perCall: Count, nanoseconds: true);
}

// ------------------------------------------------------------------ write: a str

Console.WriteLine();
Console.WriteLine("write a str (ns a string): the route before | the library");
(string Name, int Low, int High, Func<int, char> At)[] texts =
[
    ("hiragana, 16 to 32 chars", 16, 32, static i => (char)(0x3042 + i % 80)),
    ("hiragana, 32 to 47 chars", 32, 47, static i => (char)(0x3042 + i % 80)),
    ("hiragana, 48 to 80 chars", 48, 80, static i => (char)(0x3042 + i % 80)),
    ("hiragana, 300 to 500 chars", 300, 500, static i => (char)(0x3042 + i % 80)),
    ("one hiragana in four, 48 to 80", 48, 80, static i => (i & 3) == 3 ? 'あ' : 'x'),
    ("one hiragana in four, 300 to 500", 300, 500, static i => (i & 3) == 3 ? 'あ' : 'x'),
    ("a dash in fifty, 48 to 80", 48, 80, static i => i % 50 == 10 ? '—' : 'x'),
    ("a dash in twenty, 16 to 32", 16, 32, static i => i % 20 == 5 ? '—' : 'x'),
    ("a dash in fifty, 300 to 500", 300, 500, static i => i % 50 == 10 ? '—' : 'x'),
    ("Cyrillic, 10 to 15", 10, 15, static i => (char)(0x0410 + i % 32)),
    ("hiragana, 10 to 15", 10, 15, static i => (char)(0x3042 + i % 80)),
    ("an accent in six, 10 to 24", 10, 24, static i => i % 6 == 3 ? 'é' : 'a'),
    ("ASCII, 1 to 7", 1, 7, static i => (char)('a' + i % 26)),
    ("ASCII, 8 to 9", 8, 9, static i => (char)('a' + i % 26)),
    ("ASCII, 10 to 15", 10, 15, static i => (char)('a' + i % 26)),
    ("ASCII, 16 to 32", 16, 32, static i => (char)('a' + i % 26)),
    ("ASCII, 48 to 80", 48, 80, static i => (char)('a' + i % 26)),
    ("ASCII, 300 to 500", 300, 500, static i => (char)('a' + i % 26)),
];
foreach (var (name, low, high, at) in Wants("write") ? texts : [])
{
    var strings = new string[256];
    for (int n = 0; n < strings.Length; n++)
    {
        var chars = new char[random.Next(low, high + 1)];
        for (int i = 0; i < chars.Length; i++) chars[i] = at(i + n);
        strings[n] = new string(chars);
    }
    var destination = new byte[3 * high + 5];
    var expected = new byte[3 * high + 5];
    foreach (var s in strings)
    {
        int oldLength = OldRoutes.WriteString(ref expected[0], s);
        if (!MessagePackPrimitives.TryWriteString(destination, s, out var newLength) || newLength != oldLength || !destination.AsSpan(0, newLength).SequenceEqual(expected.AsSpan(0, oldLength))) throw new InvalidOperationException("verify failed: write");
    }
    Comparison.Run(
    [
        (name + ", Utf8.FromUtf16", () => { foreach (var s in strings) OldRoutes.TryWriteString(destination, s, out _); }),
        (name + ", library", () => { foreach (var s in strings) MessagePackPrimitives.TryWriteString(destination, s, out _); }),
    ], rounds: 30, calls: 400, perCall: strings.Length, nanoseconds: true);
}

// ------------------------------------------------------------------ loops: the collections of strings

#if STOCK_LOOPS_SWITCH
Console.WriteLine();
Console.WriteLine("collections of strings (us): the per-element loop | the loop for strings");
if (Wants("loops"))
{
    string Next()
    {
        var chars = new char[random.Next(8, 21)];
        for (int i = 0; i < chars.Length; i++) chars[i] = (char)random.Next('a', 'z' + 1);
        return new string(chars);
    }

    const int Count = 2000;
    var array = new StringArrayHolder { Items = new string[Count] };
    var list = new StringListHolder { Items = new List<string>(Count) };
    var stringMap = new StringMapHolder { Items = new Dictionary<string, string>(Count) };
    var intMap = new IntMapHolder { Items = new Dictionary<string, int>(Count) };
    var longMap = new LongMapHolder { Items = new Dictionary<string, long>(Count) };
    for (int i = 0; i < Count; i++)
    {
        array.Items[i] = Next();
        list.Items.Add(Next());
        stringMap.Items[Next() + i] = Next();
        intMap.Items[Next() + i] = random.Next(-100000, 100000);
        longMap.Items[Next() + i] = (long)random.Next() << 20;
    }

    // records with a few tags and a few pairs each: what such collections usually are
    var tagged = new TaggedList { Items = new Tagged[500] };
    for (int i = 0; i < tagged.Items.Length; i++)
    {
        tagged.Items[i] = new Tagged
        {
            Id = i,
            Name = Next(),
            Tags = [Next(), Next(), Next(), Next()],
            Meta = new Dictionary<string, string> { [Next()] = Next(), [Next()] = Next(), [Next()] = Next(), [Next()] = Next() },
        };
    }

    var rows = new List<(string, Action)>();
    Pair("string[] write", array);
    Pair("string[] read", array, read: true);
    Pair("List<string> write", list);
    Pair("List<string> read", list, read: true);
    Pair("Dictionary<string, string> write", stringMap);
    Pair("Dictionary<string, string> read", stringMap, read: true);
    Pair("Dictionary<string, int> write", intMap);
    Pair("Dictionary<string, int> read", intMap, read: true);
    Pair("Dictionary<string, long> write", longMap);
    Pair("Dictionary<string, long> read", longMap, read: true);
    Pair("500 records, 4 tags + 4 pairs: write", tagged);
    Pair("500 records, 4 tags + 4 pairs: read", tagged, read: true);
    Comparison.Run(rows.ToArray(), rounds: 30, calls: 200);
    MessagePack.Formatters.StringCollectionLoopsSwitch.Disabled = false;

    void Pair<T>(string name, T value, bool read = false)
    {
        MessagePack.Formatters.StringCollectionLoopsSwitch.Disabled = true;
        var perElement = MessagePackSerializer.Serialize(value, options);
        MessagePack.Formatters.StringCollectionLoopsSwitch.Disabled = false;
        var byLoop = MessagePackSerializer.Serialize(value, options);
        if (!perElement.AsSpan().SequenceEqual(byLoop)) throw new InvalidOperationException($"verify failed: {name}");
        if (!MessagePackSerializer.Serialize(MessagePackSerializer.Deserialize<T>(byLoop, options), options).AsSpan().SequenceEqual(byLoop)) throw new InvalidOperationException($"verify failed: {name}, read back");
        Action run = read ? () => MessagePackSerializer.Deserialize<T>(byLoop, options) : () => MessagePackSerializer.Serialize(value, options);
        rows.Add((name + ", per element", () => { MessagePack.Formatters.StringCollectionLoopsSwitch.Disabled = true; run(); }));
        rows.Add((name + ", loop for strings", () => { MessagePack.Formatters.StringCollectionLoopsSwitch.Disabled = false; run(); }));
    }
}
#endif

/// <summary>The routes the library had before, written out: what its TryReadString and its string writer did.</summary>
static class OldRoutes
{
    // TryReadString with Latin1.GetString for an ASCII payload (PR 2365): the ASCII test and the stack window as they are
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static DecodeResult TryReadString(ReadOnlySpan<byte> source, out string? value, out int tokenSize)
    {
        value = null;
        if (!source.IsEmpty && source[0] == 0xc0)
        {
            tokenSize = 1;
            return DecodeResult.Success;
        }
        var r = MessagePackPrimitives.TryReadStringHeader(source, out int byteCount, out int headerSize);
        if (r != DecodeResult.Success)
        {
            tokenSize = headerSize;
            return r;
        }
        tokenSize = headerSize + byteCount;
        if (source.Length - headerSize < byteCount)
        {
            return DecodeResult.InsufficientBuffer;
        }
        var utf8 = source.Slice(headerSize, byteCount);
        bool ascii;
        if (utf8.Length <= 16 && source.Length - headerSize >= 16 && System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
        {
            var bytes = System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(utf8));
            ascii = (System.Runtime.Intrinsics.Vector128.ExtractMostSignificantBits(bytes) & ((1u << utf8.Length) - 1)) == 0;
        }
        else
        {
            ascii = Ascii.IsValid(utf8);
        }
        value = ascii ? Encoding.Latin1.GetString(utf8) : Encoding.UTF8.GetString(utf8);
        return DecodeResult.Success;
    }

    // TryWriteString as the library has it (the null test and the bound, then the writer, which is not inlined), so
    // that the two rows differ in the body of the str alone
    public static bool TryWriteString(Span<byte> destination, string? value, out int bytesWritten)
    {
        if (value == null)
        {
            return MessagePackPrimitives.TryWriteNil(destination, out bytesWritten);
        }
        int length = value.Length;
        if (length <= 715827880 && destination.Length >= length * 3 + 5)
        {
            bytesWritten = WriteString(ref MemoryMarshal.GetReference(destination), value);
            return true;
        }
        bytesWritten = 0;
        return false;
    }

    // UnsafeWriteString with Utf8.FromUtf16 for the body
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int WriteString(ref byte destination, string? value)
    {
        if (value == null)
        {
            destination = 0xc0;
            return 1;
        }
        int length = value.Length;
        if (length > 715827880)
        {
            throw new InvalidOperationException();
        }
        int headerSize = length <= 31 ? 1 : length <= 255 ? 2 : length <= 65535 ? 3 : 5;
        Utf8.FromUtf16(value, MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, headerSize), 3 * length), out _, out int byteCount);
        int actualHeaderSize = byteCount <= 31 ? 1 : byteCount <= 255 ? 2 : byteCount <= 65535 ? 3 : 5;
        if (actualHeaderSize != headerSize)
        {
            MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, headerSize), byteCount)
                .CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, actualHeaderSize), byteCount));
        }
        switch (actualHeaderSize)
        {
            case 1:
                destination = (byte)(0xa0 | byteCount);
                break;
            case 2:
                destination = 0xd9;
                Unsafe.Add(ref destination, 1) = (byte)byteCount;
                break;
            case 3:
                destination = 0xda;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 1), System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((ushort)byteCount));
                break;
            default:
                destination = 0xdb;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 1), System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((uint)byteCount));
                break;
        }
        return actualHeaderSize + byteCount;
    }
}

/// <summary>
/// Pairs of rows in one process: the two rows of a pair change places every round (the place counts for rows that
/// allocate), and a row's figure is the mean of the middle half of its rounds. As DisassembleBenchmark's
/// InProcessComparison, whose header has why.
/// </summary>
static class Comparison
{
    public static void Run((string Name, Action Run)[] rows, int rounds, int calls, int perCall = 1, bool nanoseconds = false)
    {
        // warm up: under the JIT to Tier 1 (calls, then time for the background compiler); harmless otherwise
        for (int round = 0; round < 6; round++)
        {
            foreach (var row in rows)
            {
                for (int i = 0; i < Math.Max(calls, 60); i++) row.Run();
            }
            Thread.Sleep(300);
        }

        rounds += rounds & 1; // as many rounds from either place
        var times = new double[rows.Length][];
        for (int r = 0; r < rows.Length; r++) times[r] = new double[rounds];
        for (int round = 0; round < rounds; round++)
        {
            for (int at = 0; at < rows.Length; at++)
            {
                int r = (round & 1) == 1 ? at ^ 1 : at;
                var run = rows[r].Run;
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < calls; i++) run();
                times[r][round] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMicroseconds / calls;
            }
        }

        var scale = (nanoseconds ? 1000.0 : 1.0) / perCall;
        for (int r = 0; r < rows.Length; r += 2)
        {
            Array.Sort(times[r]);
            Array.Sort(times[r + 1]);
            var before = times[r].Skip(rounds / 4).Take(rounds - 2 * (rounds / 4)).Average() * scale;
            var after = times[r + 1].Skip(rounds / 4).Take(rounds - 2 * (rounds / 4)).Average() * scale;
            var name = rows[r].Name.Substring(0, rows[r].Name.LastIndexOf(','));
            Console.WriteLine($"  {name,-38} {before,9:F2} | {after,9:F2}   {after / before:F2}");
        }
    }
}
