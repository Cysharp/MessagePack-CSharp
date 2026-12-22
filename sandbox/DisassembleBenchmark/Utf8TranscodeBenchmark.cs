using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Unicode;
using BenchmarkDotNet.Attributes;
using MessagePack;

// Transcode-call shootout inside the WriteString shape: Encoding.UTF8.GetBytes vs
// Encoding.UTF8.TryGetBytes vs Utf8.FromUtf16. All three bottom out in
// Utf8Utility.TranscodeToUtf8, so this measures only wrapper/prologue overhead
// (virtual dispatch vs static call + OperationStatus/out-param bookkeeping),
// which can only matter on short strings. Everything but the encode call is
// identical to MessagePack.MessagePackPrimitives.UnsafeWriteString.
//
// SECOND ROUND (2026-12-16, Json2's second hand-over, item 3): PackBlocks. Text that is not ASCII goes eight chars at a
// time through 128-bit vectors instead of through the transcoder: each char is spread over a 4-byte lane holding
// every byte its UTF-8 can need, two bits a char say whether it takes one, two or three, and two table-driven byte
// shuffles close the gaps (Json2's JsonPrimitives.PackUtf16 / PackBlock, e6ef1d9). Here: the ASCII head of the string
// is narrowed by Ascii.FromUtf16, blocks are packed while 10 chars or more are left (a block stores up to 28 bytes for
// its 24, and 3 x 10 = 30 covers that inside the 3n reservation), a block with half a surrogate pair ends the
// packing, and Utf8.FromUtf16 writes whatever is left. x64 with SSSE3 only (the probe's limit, not the method's).
// Mixed = one hiragana in every four chars, as in StringFormatterDispatchBenchmark's long names.
// Sparse = ASCII with one dash in every 50 chars (prose, as the body of AnswerBenchmark's answer).
// Library = MessagePackPrimitives.UnsafeWriteString. It had the packing while the second and third round were measured
// and has not since: see THE OUTCOME at the end. The figures "Library" below are of the library as it was then.
//
// MEASURED (Core i7-13700KF, no AVX-512, .NET 11.0.0, --iterations=10; ns, FromUtf16 -> PackBlocks, the first shape):
//   Japanese 60: 48.1 -> 22.0   1,000: 618 -> 248   Mixed 60: 36.9 -> 23.1   1,000: 597 -> 243   ASCII level
//   3 and 8 hiragana: 5.6 -> 8.3 and 8.4 -> 12.2 (two writers asked for one short string; hence the 10-char floor)
// WHAT IT TOOK TO BE WORTH HAVING IN THE LIBRARY (each found by AnswerBenchmark or RedoxBenchmark getting SLOWER):
//   - blocks bounded by the reserved room instead of by "10 chars left", and the last chars packed as a block that
//     overlaps the one before: 20 hiragana 21.6 -> 17.1 became 21.6 -> 14.9.
//   - text that is ASCII but for a char here and there: packing its ASCII eight chars at a time made Answer's
//     serialize 12-16% and gsoc-2018's 10-15% slower. A block of ASCII alone now hands back to the narrowing.
//   - then a lone char in ASCII cost 3 ns each time the two took turns (Sparse 1,000: 99 -> 163): text whose next
//     15 chars are ASCII is left to the transcoder from there.
//   - then the JIT inlined the blocks into UnsafeWriteString, whose prolog went from 4 pushes, a 104-byte frame and
//     48 bytes cleared to 8 pushes, 328 bytes, two saved vector registers and 176 bytes cleared, for every string,
//     the short ones included: Answer 445 -> 472 ns. The method with the blocks is NoInlining.
// MEASURED, the library's writer as it is (same settings; ns, FromUtf16 -> Library):
//                 Ascii           Japanese          Mixed             Sparse
//   3 chars       3.5 -> 4.0      5.6 -> 6.1        3.4 -> 4.0        3.6 -> 4.0     (the rows differ by a call here:
//   8             4.3 -> 4.3      8.6 -> 9.4        6.4 -> 7.1        3.7 -> 4.2      FromUtf16 is in this assembly)
//   20            6.0 -> 5.2      21.2 -> 16.4      13.6 -> 11.8      7.9 -> 9.8
//   60            6.2 -> 5.5      47.7 -> 25.9      36.1 -> 22.2      9.8 -> 13.0
//   1,000         22.3 -> 23.0    617 -> 266        589 -> 258        98 -> 101
// The library with it against the library without, the same rows by turns (with, without, with; --iterations=10;
// SerializeV4Array | SerializeV4Map, ratio to without; the last of four such runs, the only one of the final shape):
//   twitter 0.78 | 0.86   random 0.81 | 0.83-0.84   apache_builds 0.90-0.92 | 0.83-0.89   github_events 0.93 | 0.99
//   gsoc-2018 1.00-1.02 | 1.01   update-center 0.99 | 1.02   citm_catalog 0.99 | 1.02-1.03   canada 1.00-1.01 | 0.98-1.00
//   AnswerBenchmark 0.99-1.00   AnswerMapBenchmark 1.01 and 1.10 (two more pairs of Answer alone, 20 iterations:
//   Answer 1.02-1.05, AnswerMap 1.06-1.09, with SimdjsonTwitterBenchmark, which this cannot touch, at 1.02-1.03)
// apache_builds is ASCII: Ascii.FromUtf16 is about 1 ns ahead of Utf8.FromUtf16 on its strings of 10 chars and more.
// What it costs: a string of 10 chars or more with one char that is not ASCII pays 2-3 ns (Sparse 20 and 60).
// --utf8-answer times every string of Answer's graph through both writers in one process.
//
// THIRD ROUND (2026-12-16, Json2's reply to these figures): blocks of SIXTEEN chars with AVX2 for text of 64 chars and
// more (PackUtf16Wide: the same lanes and the same table, four rows of it a block, four overlapping stores, 52 bytes
// touched for the 48 sixteen chars can take). Measured with Json2's stand-alone program (the packer before and after,
// copied into one process, each call NoInlining; Core i7-13700KF; ns, eight -> sixteen, two to five runs):
//   hiragana              64: 30.3 -> 27.7   72: 30.2 -> 27.5   100: 36.3 -> 32.6   434: 124 -> 105   1,000: 300 -> 220
//   one hiragana in four  64: level          72: 23.7 -> 21.8   100: 31.8 -> 28.8   434: 120 -> 102   1,000: 285 -> 210
//   an accent in 1 of 9   64: level          72: 24.9 -> 23.4   100: 34.0 -> 27.6   434: 130 -> 107   1,000: 300 -> 258
//   an accent in 1 of 20, a dash in 50, ASCII: level (the transcoder or the narrowing has them)
// THAT PROGRAM READS ITS THIRD COLUMN HIGH: with the SAME code in "current" and "proposed", proposed read 0.1 to 0.9 ns
// more (hiragana 60: +0.4-0.5, 100: +0.9). Json2's "text under 64 chars takes 0 to 1.3 ns longer" is mostly that.
// What was real of it went with two changes here: the call of the wide blocks writes into locals of its own (`written`
// handed out by reference lived in memory for the loop of eight as well), and WriteUtf8Packed is compiled twice from
// one source, the twin for shorter text without the call (which costs registers kept across it). After them the rows
// under 64 chars read +0.1 to +1.5 ns in that program, i.e. what the same code reads.
// UnsafeWriteString's prolog is what it was (6 pushes, a 120-byte frame, 64 bytes cleared).
// With it against without, by turns, 20 iterations (ns or us; without x 2 | with x 2): AnswerBenchmark 478, 453 | 481,
// 447; AnswerMapBenchmark 549, 568 | 575, 543; RedoxBenchmark twitter (array) 85.4, 87.5 | 87.6, 88.0 and random 135,
// 138 | 147, 134; SimdjsonTwitterBenchmark, which it cannot touch, 2.93, 3.00 | 2.92, 3.01. Nothing that can be told
// in the documents. NOT because they have no such strings: counted in the JSON, twitter.json has 329 strings of 64
// chars and more with a ninth or more of their chars not ASCII, 35,266 chars, 25.7% of all its text (the other
// documents have none: they are English). But those are tweets, 64 to 140 chars, where sixteen at a time is worth
// about 10%, and they are about a seventh of the row: 1 to 2%, inside what two runs differ by. The gain grows with the
// length (15% at 434 chars, 25% at 1,000): it is for long text - a message thread, an article - in Japanese or with accents.
//
// THE OUTCOME (2026-12-16): THE PACKING IS NOT IN THE LIBRARY; the ASCII head narrowed in place is
// (WriteUtf8 and NarrowAsciiHead in MessagePackPrimitives.WriteString.cs; figures at the end). How it came to that:
//   - Measured under Native AOT as well (sandbox/AotProbe, strings of varied length), the writer split in two parts.
//     The ASCII in front of a string narrowed inside UnsafeWriteString, some 50 lines: ASCII of 8 to 32 chars takes
//     half the time (AOT 0.45-0.61, the JIT 0.65-0.8), and the documents that are ASCII gain what they gained with
//     everything (apache_builds 0.69-0.74, update-center 0.75-0.78, random 0.84-0.88, github_events 0.92-0.95).
//     The packing, some 300 lines and a table: hiragana of 48 to 80 chars 0.79 | 0.67 and of 300 to 500 0.66 | 0.42
//     (AOT | JIT; no AVX2 under AOT by default, so no blocks of sixteen there), nothing under 32 chars, and of the
//     documents twitter.json alone (0.78-0.88 with it, 0.93-1.01 without).
//   - Short text that is not ASCII (10 to 31 chars) was SLOWER in blocks than in the transcoder when lengths vary
//     (Cyrillic 10 to 15: 1.4 under AOT), which the rows of one fixed length above do not show; the last version sent
//     everything under 32 chars to the transcoder.
//   - The maintainer cannot vouch for the bytes of the packing by reading it; a comparison with the transcoder is all
//     there is (Json2's check, 2.2 million writes, and StringWriteUtf8Tests). For one document that was not enough.
//   The full writer as it last was: TestResults/fastpath-probe/Utf8Pack.full.cs.txt (not in the repository). The
//   candidate PackBlocks below is the second round's.
// THE ASCII HEAD AS IT IS IN THE LIBRARY (Core i7-13700KF, .NET 10; sandbox/AotProbe, part `write`; ns a string,
// strings of varied length, the code before -> this; two builds are compared, which by itself moves a row by up to 5%):
//                                    Native AOT       the JIT
//   ASCII, 8 to 9 chars              10.5 -> 4.8      7.3 -> 5.0
//   ASCII, 10 to 15                   9.4 -> 4.7      7.2 -> 4.9
//   ASCII, 16 to 32                   9.9 -> 5.9      8.1 -> 6.3
//   ASCII, 48 to 80                  12.2 -> 9.1      8.7 -> 7.7
//   ASCII, 300 to 500                level            level
//   ASCII, 1 to 7 (the code before)   9.1 -> 9.5      6.2 -> 6.3
//   hiragana, Cyrillic, 10 to 500    level            level
//   a dash in twenty, 16 to 32       14.4 -> 16.1    12.1 -> 13.0
//   an accent in six, 10 to 24       16.4 -> 18.6    12.9 -> 15.1
// The last two are what it costs: text that begins in ASCII and goes on otherwise pays 1 to 2 ns for the head
// narrowed in front of the transcoder. RedoxBenchmark's serialize (with, without, with; the deserialize rows of the
// same runs, which it cannot touch, 0.97-1.03): apache_builds 0.69-0.74, update-center 0.75-0.78, random 0.84-0.88,
// github_events 0.92-0.95, gsoc-2018 0.92-0.94, twitter 0.94-0.98, citm_catalog and canada level; AnswerBenchmark level
// (by turns with the code before, seven and four runs: 434 and 433 ns).
// Shapes of it that were tried: the narrowing as a method of its own (the call takes back half of what ASCII gains:
// the JIT, 8 to 15 chars, 5.3-5.5 ns instead of 4.5-5.0, and UnsafeWriteString's entry is no lighter for it); the
// rest after the head inline with a start that varies (7 chars and fewer then paid 0.6 ns for it); Ascii.FromUtf16
// called inline for more than 64 chars (its span and out argument were 40 more bytes cleared on entry for every string).
// A PITFALL OF THE PROBE: a row that calls the library's public TryWriteString against a copy of the old route in the
// probe's own assembly reads the library 1 to 2 ns a string slow (one more call layer: with the same code on both
// sides the pair read 1.03-1.33). Compare two builds of the library instead, each row divided by its control.
public class Utf8TranscodeBenchmark
{
    string value = default!;
    byte[] buffer = default!;

    [Params(3, 8, 20, 60, 1000)]
    public int Length;

    [Params("Ascii", "Japanese", "Mixed", "Sparse")]
    public string Content = "Ascii";

    [GlobalSetup]
    public void Setup()
    {
        value = Content switch
        {
            "Ascii" => new string('x', Length),
            "Mixed" => string.Create(Length, 0, static (span, _) => { for (int i = 0; i < span.Length; i++) span[i] = (i & 3) == 3 ? 'あ' : 'x'; }),
            // ASCII with a dash here and there: one char in 50 that is not ASCII, the first at 10 (prose, as Answer's body)
            "Sparse" => string.Create(Length, 0, static (span, _) => { for (int i = 0; i < span.Length; i++) span[i] = i % 50 == 10 ? '\u2014' : 'x'; }),
            _ => new string('あ', Length),
        };
        buffer = new byte[3 * Length + 5];
    }

    [Benchmark(Baseline = true)]
    public int GetBytes() => WriteStringGetBytes(ref MemoryMarshal.GetArrayDataReference(buffer), value);

    [Benchmark]
    public int TryGetBytes() => WriteStringTryGetBytes(ref MemoryMarshal.GetArrayDataReference(buffer), value);

    [Benchmark]
    public int FromUtf16() => WriteStringFromUtf16(ref MemoryMarshal.GetArrayDataReference(buffer), value);

    [Benchmark]
    public int PackBlocks() => WriteStringPackBlocks(ref MemoryMarshal.GetArrayDataReference(buffer), value);

    // the library's writer as it is now (what PackBlocks became there: the blocks bounded by the reserved room instead of
    // by 10 chars left, and the last chars packed as a block that overlaps the one before)
    [Benchmark]
    public int Library() => MessagePack.MessagePackPrimitives.UnsafeWriteString(ref MemoryMarshal.GetArrayDataReference(buffer), value);

    /// <summary>
    /// --utf8-answer: every string of AnswerBenchmark's graph written by the library's writer and by the former shape
    /// (FromUtf16), in one process, string by string (Stopwatch, the fastest of the rounds).
    /// </summary>
    public static void CompareAnswerStrings()
    {
        var strings = new List<string>();
        Collect(AnswerBenchmark.CreateAnswer());
        var buffer = new byte[3 * strings.Max(static s => s.Length) + 5];
        const int Calls = 200_000;
        const int Rounds = 15;
        for (int warm = 0; warm < 4; warm++)
        {
            foreach (var s in strings)
            {
                for (int i = 0; i < 20_000; i++)
                {
                    WriteStringFromUtf16(ref MemoryMarshal.GetArrayDataReference(buffer), s);
                    MessagePack.MessagePackPrimitives.UnsafeWriteString(ref MemoryMarshal.GetArrayDataReference(buffer), s);
                }
            }
            Thread.Sleep(300);
        }
        double totalOld = 0, totalNew = 0;
        Console.WriteLine("chars | not ASCII | FromUtf16 ns | Library ns");
        foreach (var s in strings)
        {
            double bestOld = double.MaxValue, bestNew = double.MaxValue;
            for (int round = 0; round < Rounds; round++)
            {
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < Calls; i++) WriteStringFromUtf16(ref MemoryMarshal.GetArrayDataReference(buffer), s);
                bestOld = Math.Min(bestOld, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalNanoseconds / Calls);
                start = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < Calls; i++) MessagePack.MessagePackPrimitives.UnsafeWriteString(ref MemoryMarshal.GetArrayDataReference(buffer), s);
                bestNew = Math.Min(bestNew, System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalNanoseconds / Calls);
            }
            totalOld += bestOld;
            totalNew += bestNew;
            Console.WriteLine($"{s.Length,5} | {s.Count(static c => c >= 0x80),9} | {bestOld,12:F2} | {bestNew,10:F2}");
        }
        Console.WriteLine($"{strings.Count} strings: FromUtf16 {totalOld:F1} ns, Library {totalNew:F1} ns");

        void Collect(object? node)
        {
            switch (node)
            {
                case null: return;
                case string s: strings.Add(s); return;
                case System.Collections.IEnumerable items:
                    foreach (var item in items) Collect(item);
                    return;
            }
            var type = node.GetType();
            if (type.IsPrimitive || type.IsEnum || type == typeof(DateTime)) return;
            foreach (var property in type.GetProperties())
            {
                if (property.GetIndexParameters().Length == 0) Collect(property.GetValue(node));
            }
        }
    }

    public static int WriteStringPackBlocks(ref byte destination, string value)
    {
        int length = value.Length;
        if (length < 10 || !Ssse3.IsSupported || !Popcnt.IsSupported)
        {
            // no block to pack: the transcoder alone, as before (measured without this test: 3 and 8 hiragana took
            // 8.3 and 12.2 ns against 5.6 and 8.4, the price of asking two writers for one short string)
            return WriteStringFromUtf16(ref destination, value);
        }
        int headerSize = length <= 31 ? 1 : length <= 255 ? 2 : length <= 65535 ? 3 : 5;
        ref var body = ref Unsafe.Add(ref destination, headerSize);
        // the ASCII head, narrowed; it stops at the first char that is not ASCII
        Ascii.FromUtf16(value, MemoryMarshal.CreateSpan(ref body, length), out int read);
        nint written = read;
        if (read != length)
        {
            if (length - read >= 10)
            {
                read += (int)PackUtf16(ref Unsafe.As<char, ushort>(ref Unsafe.Add(ref MemoryMarshal.GetReference(value.AsSpan()), read)), length - read, ref Unsafe.Add(ref body, written), out var packed);
                written += packed;
            }
            if (read != length)
            {
                Utf8.FromUtf16(value.AsSpan(read), MemoryMarshal.CreateSpan(ref Unsafe.Add(ref body, written), 3 * (length - read)), out _, out int rest);
                written += rest;
            }
        }
        return FinishString(ref destination, headerSize, (int)written);
    }

    // for each four chars, by two bits a char (0: one byte, 1: two, 3: three), where the bytes of their UTF-8 stand in
    // the block of lanes PackBlock builds
    static readonly byte[] Utf8Packs = CreateUtf8Packs();

    static byte[] CreateUtf8Packs()
    {
        var packs = new byte[256 * 16];
        for (var index = 0; index < 256; index++)
        {
            var at = index * 16;
            for (var lane = 0; lane < 4; lane++)
            {
                switch ((index >> (lane * 2)) & 3)
                {
                    case 3:
                        packs[at++] = (byte)(lane * 4 + 3);
                        packs[at++] = (byte)(lane * 4 + 2);
                        packs[at++] = (byte)(lane * 4);
                        break;
                    case 1:
                        packs[at++] = (byte)(lane * 4 + 2);
                        packs[at++] = (byte)(lane * 4);
                        break;
                    default:
                        packs[at++] = (byte)(lane * 4 + 1);
                        break;
                }
            }
        }
        return packs;
    }

    // Blocks of eight chars as UTF-8 while 10 chars or more are left and the block has no half of a surrogate pair.
    // Returns the chars taken, their bytes in `bytes`. Up to 4 bytes are stored past them, inside the 3n reservation.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static nint PackUtf16(ref ushort chars, nint length, ref byte destination, out nint bytes)
    {
        nint read = 0;
        nint written = 0;
        while (length - read >= 10)
        {
            var block = Vector128.LoadUnsafe(ref chars, (nuint)read);
            var top = block & Vector128.Create((ushort)0xF800);
            if (Vector128.Equals(top, Vector128.Create((ushort)0xD800)) != Vector128<ushort>.Zero)
            {
                break; // half a pair: the transcoder's, from this block on (no pair is cut: the blocks before had none)
            }
            var upToTwoBytes = Vector128.Equals(top, Vector128<ushort>.Zero);
            var ascii = Vector128.Equals(block & Vector128.Create((ushort)0xFF80), Vector128<ushort>.Zero);
            // two bits a char: the first when it is not ASCII, the second when it takes three bytes
            var kinds = (((uint)Sse2.MoveMask(ascii.AsByte()) & 0x5555) | ((uint)Sse2.MoveMask(upToTwoBytes.AsByte()) & 0xAAAA)) ^ 0xFFFF;
            written += PackBlock(block, upToTwoBytes, kinds, ref Unsafe.Add(ref destination, written));
            read += 8;
        }
        bytes = written;
        return read;
    }

    // eight chars of one to three bytes each as UTF-8; 16 bytes are stored twice, the second time behind the bytes of
    // the first four chars. Returns the bytes of the eight.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static nint PackBlock(Vector128<ushort> block, Vector128<ushort> upToTwoBytes, uint kinds, ref byte destination)
    {
        // A char [aaaa bbbbbb cccccc] in two words. The first has the last byte of two and of three, 10cccccc, and above
        // it the char as it is, which is its one byte when it is ASCII. The second has the byte before the last,
        // 110bbbbb of two and 10bbbbbb of three (the two differ in one bit), and above it 1110aaaa.
        var lowTwice = Ssse3.Shuffle(block.AsByte(), Vector128.Create((byte)0, 0, 2, 2, 4, 4, 6, 6, 8, 8, 10, 10, 12, 12, 14, 14)).AsUInt16();
        var last = (lowTwice & Vector128.Create((ushort)0x7F3F)) | Vector128.Create((ushort)0x0080);
        var lead = ((block >>> 4) & Vector128.Create((ushort)0x0F00)) | ((block >>> 6) & Vector128.Create((ushort)0x003F)) | Vector128.Create((ushort)0xE0C0);
        lead ^= Vector128.AndNot(Vector128.Create((ushort)0x0040), upToTwoBytes);
        ref var packs = ref MemoryMarshal.GetArrayDataReference(Utf8Packs);
        Ssse3.Shuffle(Sse2.UnpackLow(last, lead).AsByte(), Vector128.LoadUnsafe(ref Unsafe.Add(ref packs, (nint)(kinds & 0xFF) * 16))).StoreUnsafe(ref destination);
        nint firstBytes = 4 + System.Numerics.BitOperations.PopCount(kinds & 0xFF);
        Ssse3.Shuffle(Sse2.UnpackHigh(last, lead).AsByte(), Vector128.LoadUnsafe(ref Unsafe.Add(ref packs, (nint)(kinds >> 8) * 16))).StoreUnsafe(ref destination, (nuint)firstBytes);
        return firstBytes + 4 + System.Numerics.BitOperations.PopCount(kinds >> 8);
    }

    public static int WriteStringGetBytes(ref byte destination, string value)
    {
        int length = value.Length;
        int headerSize = length <= 31 ? 1 : length <= 255 ? 2 : length <= 65535 ? 3 : 5;
        int byteCount = Encoding.UTF8.GetBytes(value, MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, headerSize), 3 * length));
        return FinishString(ref destination, headerSize, byteCount);
    }

    public static int WriteStringTryGetBytes(ref byte destination, string value)
    {
        int length = value.Length;
        int headerSize = length <= 31 ? 1 : length <= 255 ? 2 : length <= 65535 ? 3 : 5;
        Encoding.UTF8.TryGetBytes(value, MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, headerSize), 3 * length), out int byteCount);
        return FinishString(ref destination, headerSize, byteCount);
    }

    public static int WriteStringFromUtf16(ref byte destination, string value)
    {
        int length = value.Length;
        int headerSize = length <= 31 ? 1 : length <= 255 ? 2 : length <= 65535 ? 3 : 5;
        Utf8.FromUtf16(value, MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, headerSize), 3 * length), out _, out int byteCount);
        return FinishString(ref destination, headerSize, byteCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int FinishString(ref byte destination, int headerSize, int byteCount)
    {
        int actualHeaderSize = byteCount <= 31 ? 1 : byteCount <= 255 ? 2 : byteCount <= 65535 ? 3 : 5;
        if (actualHeaderSize != headerSize)
        {
            MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, headerSize), byteCount)
                .CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, actualHeaderSize), byteCount));
        }
        switch (actualHeaderSize)
        {
            case 1:
                destination = (byte)(MessagePackCode.MinFixStr | byteCount);
                break;
            case 2:
                destination = MessagePackCode.Str8;
                Unsafe.Add(ref destination, 1) = (byte)byteCount;
                break;
            case 3:
                destination = MessagePackCode.Str16;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 1), BinaryPrimitives.ReverseEndianness((ushort)byteCount));
                break;
            default:
                destination = MessagePackCode.Str32;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 1), BinaryPrimitives.ReverseEndianness((uint)byteCount));
                break;
        }
        return actualHeaderSize + byteCount;
    }
}
