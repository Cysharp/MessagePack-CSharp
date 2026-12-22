using BenchmarkDotNet.Attributes;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Unicode;

// Read-side mirror of the write round's Utf8.FromUtf16-vs-GetBytes finding: the current
// TryReadString materializes via Encoding.UTF8.GetString, which walks the payload TWICE
// (GetCharCount, then GetChars decoding straight into the allocated string). The
// candidate walks ONCE with Utf8.ToUtf16 into a stackalloc'd char window (utf8
// byteCount >= charCount, so byteCount chars always suffice) and pays a char memcpy in
// the string ctor instead of the second walk. Prediction: wash on ASCII (the count walk
// is a vectorized scan ~ memcpy speed), candidate ahead on multibyte text where a walk
// costs real decode work.
//   Ascii8  - 1..8 ascii chars (property-value scale, alloc-dominated)
//   Ascii24 - 16..32 ascii chars
//   JP8     - 4..8 hiragana chars (12..24 utf8 bytes, all 3-byte sequences)
//
// MEASURED (Zen 5, ShortRun):
//   Ascii8:  V4 14.0 vs Stack 21.6 ns (candidate 1.55x SLOWER)
//   Ascii24: 28.7 vs 26.3 (noisy iteration, band)   JP8: 27.1 vs 29.1 (band)
// VERDICT: GetString stays. The write-side finding (Utf8.FromUtf16 beating GetBytes)
// does NOT mirror to reads: GetString's "two walks" land in a specialized
// count-then-widen-into-the-allocated-string path (no intermediate buffer, internal
// FastAllocateString) that the manual stackalloc+ToUtf16+ctor route cannot match —
// the candidate pays transcode machinery plus a second char copy and loses decisively
// at the dominant short-ASCII scale. Structure around the call is already converged:
// nil peek (1 cmp), fixstr header inline, exact header+payload tokenSize.
//
// SECOND ROUND: ASCII as Latin-1. The two walks are only needed when the payload is not ASCII: an ASCII
// payload widens byte to char, which Encoding.Latin1.GetString does in one pass into the allocated string.
// TryReadString now tests for ASCII first (one vector up to 16 bytes, Ascii.IsValid above) and falls back
// to GetString, so the string is the same for every payload. Two classes joined:
//   Ascii100 - 64..128 ascii chars
//   Mixed24  - Ascii24 with one hiragana (pays the test and still decodes)
// Rows: V4 = the Latin-1 route, Utf8GetString = the former V4, Latin1IsValid = Ascii.IsValid at every length.
//
// MEASURED (Ryzen AI 9 HX 470, .NET 11.0.0, --iterations=10):
//   Ascii8:   V4 5.6 vs Utf8GetString 8.8 ns   Ascii24: 14.2 vs 21.2   Ascii100: 24.4 vs 41.4
//   JP8:      21.2 vs 19.5 (the test costs 9%)  Mixed24: 43.7 vs 41.8 (4%)
//   Latin1IsValid: 6.8 at Ascii8 (the vector is worth 1.2 ns there), level with V4 from Ascii24 up
//   RedoxBenchmark, DeserializeV4Array, before -> after: apache_builds 68.9 -> 34.3 us, update-center 433 -> 286,
//   github_events 23.7 -> 15.3, gsoc-2018 909 -> 752, twitter 233 -> 196, random 327 -> 299;
//   the documents without strings (canada, mesh, numbers, marine_ik) did not move
// VERDICT: adopted on net8+ (netstandard keeps GetString).
//
// THIRD ROUND: short non-ASCII through a stack window (suggested in review of PR 2365). A payload that fails the ASCII
// test went to GetString, which counts the characters before it decodes. Encoding.UTF8.GetChars into a stack window
// decodes without the count (UTF-8 never yields more chars than bytes, malformed bytes included), and new string copies
// the window out. Unlike StackTranscode (round one) ASCII stays on Latin-1, so only non-ASCII payloads pay the copy.
// Two classes joined:
//   JP16 - 11..21 hiragana (33..63 bytes)
//   JP64 - 22..85 hiragana (66..255 bytes)
// Rows: V4 = window up to 256 bytes, Latin1Utf8GetString = round two (every non-ASCII payload through GetString),
// ShortUtf8Window32 = the window up to 32 bytes, the size first suggested.
//
// MEASURED (Core i7-13700KF, .NET 11.0.0, --iterations=10), round two -> window 32 -> window 256 (ns):
//   JP8 27.2 -> 22.0 -> 21.7   Mixed24 51.7 -> 39.9 -> 37.0   JP16 48.1 -> 41.0 -> 30.0   JP64 105.8 -> 108.6 -> 77.4
//   ASCII classes level across the three (Ascii8 9.3..9.5, Ascii24 14.4..14.5, Ascii100 23.5..23.8)
// VERDICT: adopted with the 256-byte window (512 bytes of stack in a leaf frame, SkipLocalsInit).
//
// FOURTH ROUND (2026-12-16; Json2's second hand-over, item 1): ASCII widened into the string itself. Latin1.GetString
// comes to the widening by way of the encoding, which it asks for the length and then for the chars, each through its
// vtable. WidenIntoString allocates the string at its length and writes it (nobody else holds it yet): 1 to 15 bytes
// by two loads and two stores that overlap, in the caller; 16 and more by blocks of 16 in a method of its own
// (AsciiWiden below; in the library AsciiToString in MessagePackPrimitives.ReadString.cs). Nothing else of TryReadString changes.
// Rows: V4 = the library, Latin1Utf8GetString = round two's route written in this file (0.90-1.02 of the library
// while that was its route), WidenIntoString = the candidate.
//
// MEASURED (Core i7-13700KF, .NET 11.0.0, --iterations=10; ns, Latin1Utf8GetString -> WidenIntoString, two runs):
//   Ascii8 9.7 | 10.7 -> 7.0 | 7.8   Ascii24 15.3 | 16.8 -> 7.2 | 7.0   Ascii100 26.0 | 29.3 -> 16.6 | 19.9
//   JP8, JP16, JP64, Mixed24: 0.96-1.03 of V4 (their route is the same)
// The library with it against the library without, the same rows by turns (with, without, with; --iterations=10;
// DeserializeV4Array | DeserializeV4Map, ratio to without; the last of four such runs, on a quiet machine):
//   apache_builds 0.76-0.77 | 0.77   update-center 0.79-0.81 | 0.83   gsoc-2018 0.89 | 0.88-0.89
//   random 0.90-0.92 | 0.93   github_events 0.92-0.93 | 0.95-0.96   twitter 0.96-0.97 | 0.97
//   citm_catalog 0.97 | 0.97   canada 1.00 | 1.00   AnswerBenchmark 0.96-0.98   AnswerMapBenchmark 0.97-0.98
// (the three runs before it: apache_builds 0.73-0.82, update-center 0.74-0.90, gsoc-2018 0.82-0.99, Answer 0.93-1.01)
// (This paragraph measured the library while it wrote into the new string, WidenIntoString's way.)
//
// StringCreate (the same day, on neuecc's remark that writing to a string is not a thing to be proud of): the string
// from string.Create, whose callback gets the chars to fill and, since .NET 9, a span as its state. One delegate call
// a string, and the short lengths can no longer be widened in the caller. It is not slower, it is ahead
// (ns, Latin1Utf8GetString | WidenIntoString | StringCreate, two runs):
//   Ascii8 9.9 | 7.0 | 6.2 and 10.3 | 7.3 | 6.2   Ascii24 15.8 | 7.0 | 6.0 and 15.4 | 7.1 | 6.0
//   Ascii100 26.6 | 16.5 | 15.5 and 26.6 | 16.5 | 15.0
// and the library with it (V4) reads 6.3, 6.0 and 16.0. RedoxBenchmark's deserialize with it, against the "without"
// of the run above: apache_builds 0.71 | 0.74, update-center 0.77 | 0.81, gsoc-2018 0.90 | 0.91, random 0.90 | 0.94,
// github_events 0.90 | 0.94, twitter 0.98 | 0.97, canada 1.00 | 1.00 (one run; Answer 1.02 in it, 0.96-0.98 above).
// VERDICT: string.Create in the library on net9+ (AsciiToString in MessagePackPrimitives.ReadString.cs); no string is written to.
// Not measured: Native AOT, where Json2 saw the larger gain (28-38%).
//
// WHERE Latin1.GetString's TIME GOES (--ascii-string-ab, the same day: the string alone, without TryReadString around
// it; one process, every row in every place of the round in turn; ns a string, two runs alike). The JIT compiles its
// route as four methods that call each other, two of them through the vtable: Encoding.GetString(ReadOnlySpan<byte>)
// -> Latin1Encoding.GetCharCount(byte*, int) -> (the allocation) -> Latin1Encoding.GetChars(byte*, int, char*, int)
// -> Latin1Utility.WidenLatin1ToUtf16_Sse2.
//                      Latin1.GetString | string.Create, nothing written | string.Create + the widening here
//   8 bytes, always          3.3        |        2.3        |    2.8
//   1 to 8 bytes             4.0-4.2    |        2.1-2.2    |    3.1
//   24 bytes, always         5.0-5.2    |        2.9-3.4    |    4.5-4.8
//   16 to 32 bytes           6.8-7.0    |        3.0        |    4.8-4.9
//   100 bytes, always       10.3-10.6   |        6.2-6.4    |   11.7      <- behind GetString
//   64 to 128 bytes         15.5        |        6.4-6.5    |   12.0-12.3
// So: the allocation is half of it or more, and the same for all. The calls are NOT where the rest goes: with one
// length they and the widening together are 1 ns at 8 bytes and 2 ns at 24, and the widening here saves half a ns.
// What costs is the length: with lengths drawn from a range GetString takes 0.8, 1.9 and 5 ns more than with one
// length, and the widening here 0.3, 0.2 and 0.4 ns more. The runtime's routine takes a length apart by branches
// (an unaligned head, a loop of aligned vectors, a tail by 8, 4, 2 and 1), which a predictor follows for one length
// and not for many; here the last block is placed at the end of the string and 1 to 15 bytes are two overlapping
// stores, so the length decides two branches at most. (Inferred from the two columns; mispredictions were not counted.)
// A document has many lengths, hence RedoxBenchmark's 10-29%. With ONE long length the runtime's routine is ahead.
// The two other rows: string.Create with Latin1.GetChars(span, span) or Ascii.ToUtf16 in the callback are both BEHIND
// GetString (1.05-1.45 of it): the hand-written widening is what this needs, not string.Create by itself.
//
// WHY Latin-1 AND NOT ASCII, as the encoding of round two (the same run, with rows for the two other decoders; ns,
// Latin1.GetString | ASCII.GetString | UTF8.GetString, five runs): 8 bytes 3.2-3.5 | 3.7-4.2 | 6.5; 1 to 8: 3.9-4.1 |
// 3.8-4.3 | 7.1; 24: 4.8-5.1 | 5.7-6.2 | 8.9-9.2; 16 to 32: 6.9-7.4 | 8.5-9.5 | 15.8-17.0; 100: 10.4-10.8 | 12.6-13.3 |
// 13.5-14.6; 64 to 128: 15.2-17.1 | 21.6-23.7 | 33-37. Latin-1 is the encoding whose byte IS the code point, for all
// 256 values, so its decoder has nothing to test; ASCII's has to find and replace a byte of 0x80 or more, which
// TryReadString has already ruled out before it asks.
//
// THE STATE OF string.Create (the same run): when the rows above were added, "string.Create + own widening" fell
// behind for the short strings (8 bytes 2.8 -> 3.6-4.0, 1 to 8: 3.1 -> 4.1-5.0), with no change to it. Three rows now
// called string.Create<ReadOnlySpan<byte>> with three callbacks, and that one piece of code makes its call of the
// callback a direct one for one of them. With a state type of its own (CreateStringOwnState) the row is back:
// 8 bytes 2.9, 1 to 8: 2.9-3.2, 24: 4.5-4.7, 16 to 32: 4.9-5.0 (100 and 64 to 128: 11.4-12.5, as before or 1 ns
// behind). The library passes a ref struct of its own for that reason.
public class TryReadStringBenchmark
{
    const int Count = 10_000;

    [Params("Ascii8", "Ascii24", "Ascii100", "JP8", "JP16", "JP64", "Mixed24")]
    public string Class = "Ascii8";

    byte[] buffer = default!;

    [GlobalSetup]
    public void Setup()
    {
        var rand = new Random(42);
        string Next()
        {
            int len = Class switch
            {
                "Ascii8" => rand.Next(1, 9),
                "Ascii24" => rand.Next(16, 33),
                "Mixed24" => rand.Next(16, 33),
                "Ascii100" => rand.Next(64, 129),
                "JP16" => rand.Next(11, 22), // 33..63 bytes
                "JP64" => rand.Next(22, 86), // 66..255 bytes: above the 64-byte window
                _ => rand.Next(4, 9),
            };
            var chars = new char[len];
            for (int i = 0; i < len; i++)
            {
                chars[i] = Class is "JP8" or "JP16" or "JP64" ? (char)rand.Next(0x3042, 0x3094) : (char)rand.Next('a', 'z' + 1);
            }
            if (Class == "Mixed24")
            {
                chars[rand.Next(len)] = (char)rand.Next(0x3042, 0x3094); // one kana somewhere: the ASCII test fails
            }
            return new string(chars);
        }

        buffer = new byte[Count * 260 + 32];
        int offset = 0;
        for (int n = 0; n < Count; n++)
        {
            offset += MessagePack.MessagePackPrimitives.UnsafeWriteString(ref buffer[offset], Next());
        }

        // both implementations must agree on every message
        int o0 = 0, o1 = 0;
        for (int n = 0; n < Count; n++)
        {
            var r0 = MessagePack.MessagePackPrimitives.TryReadString(buffer.AsSpan(o0), out var v0, out var c0);
            var r1 = TryReadStringStack(buffer.AsSpan(o1), out var v1, out var c1);
            if (r0 != MessagePack.DecodeResult.Success || r1 != r0 || v0 != v1 || c0 != c1)
            {
                throw new InvalidOperationException($"verify failed at message {n}");
            }
            var r2 = TryReadStringUtf8(buffer.AsSpan(o0), out var v2, out var c2);
            var r3 = TryReadStringLatin1(buffer.AsSpan(o0), out var v3, out var c3);
            var r4 = TryReadStringLatin1Utf8(buffer.AsSpan(o0), out var v4, out var c4, 0);
            var r5 = TryReadStringLatin1Utf8(buffer.AsSpan(o0), out var v5, out var c5, 32);
            var r6 = TryReadStringLatin1Utf8(buffer.AsSpan(o0), out var v6, out var c6, 256);
            var r7 = TryReadStringWiden<IntoNewString>(buffer.AsSpan(o0), out var v7, out var c7);
            var r8 = TryReadStringWiden<ViaStringCreate>(buffer.AsSpan(o0), out var v8, out var c8);
            if (r8 != r0 || v8 != v0 || c8 != c0) throw new InvalidOperationException($"verify failed at message {n} (string.Create)");
            if (r7 != r0 || v7 != v0 || c7 != c0) throw new InvalidOperationException($"verify failed at message {n} (widen)");
            if (r2 != r0 || v2 != v0 || c2 != c0 || r3 != r0 || v3 != v0 || c3 != c0
                || r4 != r0 || v4 != v0 || c4 != c0 || r5 != r0 || v5 != v0 || c5 != c0 || r6 != r0 || v6 != v0 || c6 != c0)
            {
                throw new InvalidOperationException($"verify failed at message {n} (utf8 / latin1)");
            }
            o0 += c0; o1 += c1;
        }
    }

    // candidate: single-pass transcode into a stack window, string ctor copies out
    static MessagePack.DecodeResult TryReadStringStack(ReadOnlySpan<byte> source, out string? value, out int tokenSize)
    {
        value = null;
        if (!source.IsEmpty && source[0] == 0xc0) // nil
        {
            tokenSize = 1;
            return MessagePack.DecodeResult.Success;
        }
        var r = MessagePack.MessagePackPrimitives.TryReadStringHeader(source, out int byteCount, out int headerSize);
        if (r != MessagePack.DecodeResult.Success)
        {
            tokenSize = headerSize;
            return r;
        }
        tokenSize = headerSize + byteCount;
        if (source.Length - headerSize < byteCount)
        {
            return MessagePack.DecodeResult.InsufficientBuffer;
        }
        var payload = source.Slice(headerSize, byteCount);
        if (byteCount <= 256)
        {
            Span<char> chars = stackalloc char[byteCount]; // utf8 byteCount >= charCount
            Utf8.ToUtf16(payload, chars, out _, out int charsWritten, replaceInvalidSequences: true);
            value = new string(chars[..charsWritten]);
            return MessagePack.DecodeResult.Success;
        }
        value = Encoding.UTF8.GetString(payload);
        return MessagePack.DecodeResult.Success;
    }

    // the former TryReadString: every payload through the UTF-8 decoder
    static MessagePack.DecodeResult TryReadStringUtf8(ReadOnlySpan<byte> source, out string? value, out int tokenSize)
    {
        value = null;
        if (!source.IsEmpty && source[0] == 0xc0) // nil
        {
            tokenSize = 1;
            return MessagePack.DecodeResult.Success;
        }
        var r = MessagePack.MessagePackPrimitives.TryReadStringHeader(source, out int byteCount, out int headerSize);
        if (r != MessagePack.DecodeResult.Success)
        {
            tokenSize = headerSize;
            return r;
        }
        tokenSize = headerSize + byteCount;
        if (source.Length - headerSize < byteCount)
        {
            return MessagePack.DecodeResult.InsufficientBuffer;
        }
        value = Encoding.UTF8.GetString(source.Slice(headerSize, byteCount));
        return MessagePack.DecodeResult.Success;
    }

    // the ASCII test left to Ascii.IsValid at every length (TryReadString tests up to 16 bytes with one vector)
    static MessagePack.DecodeResult TryReadStringLatin1(ReadOnlySpan<byte> source, out string? value, out int tokenSize)
    {
        value = null;
        if (!source.IsEmpty && source[0] == 0xc0) // nil
        {
            tokenSize = 1;
            return MessagePack.DecodeResult.Success;
        }
        var r = MessagePack.MessagePackPrimitives.TryReadStringHeader(source, out int byteCount, out int headerSize);
        if (r != MessagePack.DecodeResult.Success)
        {
            tokenSize = headerSize;
            return r;
        }
        tokenSize = headerSize + byteCount;
        if (source.Length - headerSize < byteCount)
        {
            return MessagePack.DecodeResult.InsufficientBuffer;
        }
        var payload = source.Slice(headerSize, byteCount);
        value = Ascii.IsValid(payload) ? Encoding.Latin1.GetString(payload) : Encoding.UTF8.GetString(payload);
        return MessagePack.DecodeResult.Success;
    }

    // TryReadString's ASCII test, then the UTF-8 decoder: GetString above shortBytes, GetChars into a stack window up to it
    // (shortBytes 0 = the first Latin-1 round, every non-ASCII payload through GetString)
    static MessagePack.DecodeResult TryReadStringLatin1Utf8(ReadOnlySpan<byte> source, out string? value, out int tokenSize, int shortBytes)
    {
        value = null;
        if (!source.IsEmpty && source[0] == 0xc0) // nil
        {
            tokenSize = 1;
            return MessagePack.DecodeResult.Success;
        }
        var r = MessagePack.MessagePackPrimitives.TryReadStringHeader(source, out int byteCount, out int headerSize);
        if (r != MessagePack.DecodeResult.Success)
        {
            tokenSize = headerSize;
            return r;
        }
        tokenSize = headerSize + byteCount;
        if (source.Length - headerSize < byteCount)
        {
            return MessagePack.DecodeResult.InsufficientBuffer;
        }
        var utf8 = source.Slice(headerSize, byteCount);
        bool ascii;
        if (utf8.Length <= 16 && source.Length - headerSize >= 16 && System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
        {
            var bytes = System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(utf8));
            ascii = (System.Runtime.Intrinsics.Vector128.ExtractMostSignificantBits(bytes) & ((1u << utf8.Length) - 1)) == 0;
        }
        else
        {
            ascii = Ascii.IsValid(utf8);
        }
        if (ascii)
        {
            value = Encoding.Latin1.GetString(utf8);
        }
        else if (utf8.Length <= shortBytes)
        {
            value = DecodeShortWindow(utf8);
        }
        else
        {
            value = Encoding.UTF8.GetString(utf8);
        }
        return MessagePack.DecodeResult.Success;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    [System.Runtime.CompilerServices.SkipLocalsInit]
    static string DecodeShortWindow(ReadOnlySpan<byte> utf8)
    {
        Span<char> chars = stackalloc char[256];
        int written = Encoding.UTF8.GetChars(utf8, chars);
        return new string(chars.Slice(0, written));
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Count)]
    public int V4()
    {
        ReadOnlySpan<byte> buf = buffer;
        int sum = 0;
        int offset = 0;
        for (int n = 0; n < Count; n++)
        {
            if (MessagePack.MessagePackPrimitives.TryReadString(buf.Slice(offset), out var v, out var consumed) == MessagePack.DecodeResult.Success)
            {
                sum += v!.Length;
            }
            offset += consumed;
        }
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public int StackTranscode()
    {
        ReadOnlySpan<byte> buf = buffer;
        int sum = 0;
        int offset = 0;
        for (int n = 0; n < Count; n++)
        {
            if (TryReadStringStack(buf.Slice(offset), out var v, out var consumed) == MessagePack.DecodeResult.Success)
            {
                sum += v!.Length;
            }
            offset += consumed;
        }
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public int Utf8GetString()
    {
        ReadOnlySpan<byte> buf = buffer;
        int sum = 0;
        int offset = 0;
        for (int n = 0; n < Count; n++)
        {
            if (TryReadStringUtf8(buf.Slice(offset), out var v, out var consumed) == MessagePack.DecodeResult.Success)
            {
                sum += v!.Length;
            }
            offset += consumed;
        }
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public int Latin1IsValid()
    {
        ReadOnlySpan<byte> buf = buffer;
        int sum = 0;
        int offset = 0;
        for (int n = 0; n < Count; n++)
        {
            if (TryReadStringLatin1(buf.Slice(offset), out var v, out var consumed) == MessagePack.DecodeResult.Success)
            {
                sum += v!.Length;
            }
            offset += consumed;
        }
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public int Latin1Utf8GetString()
    {
        ReadOnlySpan<byte> buf = buffer;
        int sum = 0;
        int offset = 0;
        for (int n = 0; n < Count; n++)
        {
            if (TryReadStringLatin1Utf8(buf.Slice(offset), out var v, out var consumed, 0) == MessagePack.DecodeResult.Success)
            {
                sum += v!.Length;
            }
            offset += consumed;
        }
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public int ShortUtf8Window32()
    {
        ReadOnlySpan<byte> buf = buffer;
        int sum = 0;
        int offset = 0;
        for (int n = 0; n < Count; n++)
        {
            if (TryReadStringLatin1Utf8(buf.Slice(offset), out var v, out var consumed, 32) == MessagePack.DecodeResult.Success)
            {
                sum += v!.Length;
            }
            offset += consumed;
        }
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public int WidenIntoString()
    {
        ReadOnlySpan<byte> buf = buffer;
        int sum = 0;
        int offset = 0;
        for (int n = 0; n < Count; n++)
        {
            if (TryReadStringWiden<IntoNewString>(buf.Slice(offset), out var v, out var consumed) == MessagePack.DecodeResult.Success)
            {
                sum += v!.Length;
            }
            offset += consumed;
        }
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public int StringCreate()
    {
        ReadOnlySpan<byte> buf = buffer;
        int sum = 0;
        int offset = 0;
        for (int n = 0; n < Count; n++)
        {
            if (TryReadStringWiden<ViaStringCreate>(buf.Slice(offset), out var v, out var consumed) == MessagePack.DecodeResult.Success)
            {
                sum += v!.Length;
            }
            offset += consumed;
        }
        return sum;
    }

    /// <summary>
    /// --ascii-string-ab: where the time of Encoding.Latin1.GetString goes for an ASCII payload. Strings of ASCII bytes
    /// made six ways, in one process, every row in every place of the round in turn; ns a string. Each class once
    /// with ONE length (the branches on the length are learned) and once with 1,024 payloads of lengths drawn from
    /// a range (they are not), which is what a document is.
    /// </summary>
    public static void CompareAsciiToString()
    {
        var random = new Random(42);
        foreach (var (low, high) in new[] { (8, 8), (1, 8), (24, 24), (16, 32), (100, 100), (64, 128) })
        {
            var payloads = new byte[1024][];
            for (int n = 0; n < payloads.Length; n++)
            {
                payloads[n] = new byte[random.Next(low, high + 1)];
                for (int i = 0; i < payloads[n].Length; i++) payloads[n][i] = (byte)('a' + i % 26);
            }
            foreach (var bytes in payloads)
            {
                var expected = Encoding.Latin1.GetString(bytes);
                if (AsciiWiden.CreateString(bytes) != expected || AsciiWiden.CreateStringOwnState(bytes) != expected || AsciiWiden.GetString(bytes) != expected || ViaLatin1GetChars(bytes) != expected || ViaAsciiToUtf16(bytes) != expected) throw new InvalidOperationException("verify failed");
            }
            Console.WriteLine(low == high ? $"{low} ASCII bytes, every string" : $"{low} to {high} ASCII bytes");
            InProcessComparison.Run(
            [
                ("Encoding.Latin1.GetString", () => { foreach (var bytes in payloads) Encoding.Latin1.GetString(new ReadOnlySpan<byte>(bytes)); }), // the span overload, TryReadString's
                ("Encoding.ASCII.GetString", () => { foreach (var bytes in payloads) Encoding.ASCII.GetString(new ReadOnlySpan<byte>(bytes)); }),
                ("Encoding.UTF8.GetString", () => { foreach (var bytes in payloads) Encoding.UTF8.GetString(new ReadOnlySpan<byte>(bytes)); }),
                ("string.Create, nothing written", () => { foreach (var bytes in payloads) string.Create(bytes.Length, 0, static (chars, _) => { }); }),
                ("string.Create + own widening", () => { foreach (var bytes in payloads) AsciiWiden.CreateString(bytes); }),
                ("string.Create<own state> + own", () => { foreach (var bytes in payloads) AsciiWiden.CreateStringOwnState(bytes); }),
                ("new string + own widening", () => { foreach (var bytes in payloads) AsciiWiden.GetString(bytes); }),
                ("string.Create + Latin1.GetChars", () => { foreach (var bytes in payloads) ViaLatin1GetChars(bytes); }),
                ("string.Create + Ascii.ToUtf16", () => { foreach (var bytes in payloads) ViaAsciiToUtf16(bytes); }),
            ], pair: false, rounds: 30, calls: 300, rotate: true, nanoseconds: true, perCall: payloads.Length);
            Console.WriteLine();
        }

        static string ViaLatin1GetChars(ReadOnlySpan<byte> ascii) => string.Create(ascii.Length, ascii, static (chars, ascii) => Encoding.Latin1.GetChars(ascii, chars));

        static string ViaAsciiToUtf16(ReadOnlySpan<byte> ascii) => string.Create(ascii.Length, ascii, static (chars, ascii) => Ascii.ToUtf16(ascii, chars, out _));
    }

    struct IntoNewString;

    struct ViaStringCreate;

    // round four: TryReadString as it is (the ASCII test, the stack window for short non-ASCII), with the ASCII payload
    // widened into a string allocated at its length instead of handed to Encoding.Latin1.GetString: written into a
    // `new string('\0', length)` (IntoNewString), or by string.Create's callback (ViaStringCreate)
    internal static MessagePack.DecodeResult TryReadStringWiden<TMode>(ReadOnlySpan<byte> source, out string? value, out int tokenSize)
        where TMode : struct
    {
        value = null;
        if (!source.IsEmpty && source[0] == 0xc0) // nil
        {
            tokenSize = 1;
            return MessagePack.DecodeResult.Success;
        }
        var r = MessagePack.MessagePackPrimitives.TryReadStringHeader(source, out int byteCount, out int headerSize);
        if (r != MessagePack.DecodeResult.Success)
        {
            tokenSize = headerSize;
            return r;
        }
        tokenSize = headerSize + byteCount;
        if (source.Length - headerSize < byteCount)
        {
            return MessagePack.DecodeResult.InsufficientBuffer;
        }
        var utf8 = source.Slice(headerSize, byteCount);
        bool ascii;
        if (utf8.Length <= 16 && source.Length - headerSize >= 16 && System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
        {
            var bytes = System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(utf8));
            ascii = (System.Runtime.Intrinsics.Vector128.ExtractMostSignificantBits(bytes) & ((1u << utf8.Length) - 1)) == 0;
        }
        else
        {
            ascii = Ascii.IsValid(utf8);
        }
        if (ascii)
        {
            value = typeof(TMode) == typeof(ViaStringCreate) ? AsciiWiden.CreateString(utf8) : AsciiWiden.GetString(utf8);
        }
        else if (utf8.Length <= 256)
        {
            value = DecodeShortWindow(utf8);
        }
        else
        {
            value = Encoding.UTF8.GetString(utf8);
        }
        return MessagePack.DecodeResult.Success;
    }
}

/// <summary>
/// ASCII bytes to a string, widened into the string itself (Json2's JsonPrimitives.GetStringAscii, 1d1dd2d): the string
/// is allocated at its length and nobody else holds it until it is returned. 1 to 15 bytes are widened in the caller
/// (two overlapping loads and stores, no loop), 16 and more by a method of their own.
/// </summary>
static class AsciiWiden
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static string GetString(ReadOnlySpan<byte> ascii)
    {
        if (ascii.IsEmpty)
        {
            return ""; // new string('\0', 0) is the shared empty string: never written to
        }
        ref var source = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(ascii);
        return ascii.Length < 16 ? CreateShort(ref source, ascii.Length) : Create(ref source, ascii.Length);
    }

    /// <summary>
    /// The same string without writing to one that exists: string.Create allocates it and hands its chars to the
    /// callback (the state may be a span since .NET 9). One delegate call a string; no part of the widening can be in
    /// the caller, so the lengths are told apart in the callback.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static string CreateString(ReadOnlySpan<byte> ascii) =>
        string.Create(ascii.Length, ascii, static (chars, ascii) => Fill(
            ref System.Runtime.InteropServices.MemoryMarshal.GetReference(ascii),
            ref System.Runtime.CompilerServices.Unsafe.As<char, ushort>(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(chars)),
            chars.Length));

    /// <summary>
    /// As <see cref="CreateString"/>, with a state type of its own. string.Create&lt;ReadOnlySpan&lt;byte&gt;&gt; is one
    /// piece of code for everybody in the process who passes a span of bytes, and its call of the callback is made a
    /// direct one (and inlined) for the callback its profile saw most; a type nobody else has makes that this one.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static string CreateStringOwnState(ReadOnlySpan<byte> ascii) =>
        string.Create(ascii.Length, new AsciiBytes(ascii), static (chars, source) => Fill(
            ref System.Runtime.InteropServices.MemoryMarshal.GetReference(source.Bytes),
            ref System.Runtime.CompilerServices.Unsafe.As<char, ushort>(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(chars)),
            chars.Length));

    readonly ref struct AsciiBytes(ReadOnlySpan<byte> bytes)
    {
        public readonly ReadOnlySpan<byte> Bytes = bytes;
    }

    static void Fill(ref byte source, ref ushort destination, nint n)
    {
        if (!System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
        {
            for (nint i = 0; i < n; i++)
            {
                System.Runtime.CompilerServices.Unsafe.Add(ref destination, i) = System.Runtime.CompilerServices.Unsafe.Add(ref source, i);
            }
        }
        else if (n >= 16)
        {
            nint at = 0;
            nint last = n - 16;
            do
            {
                Widen16(ref System.Runtime.CompilerServices.Unsafe.Add(ref source, at), ref System.Runtime.CompilerServices.Unsafe.Add(ref destination, at));
                at += 16;
            }
            while (at <= last);
            if (at < n)
            {
                Widen16(ref System.Runtime.CompilerServices.Unsafe.Add(ref source, last), ref System.Runtime.CompilerServices.Unsafe.Add(ref destination, last));
            }
        }
        else if (n >= 8)
        {
            nint last = n - 8;
            var head = System.Runtime.Intrinsics.Vector128.WidenLower(System.Runtime.Intrinsics.Vector128.CreateScalarUnsafe(System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(ref source)).AsByte());
            var tail = System.Runtime.Intrinsics.Vector128.WidenLower(System.Runtime.Intrinsics.Vector128.CreateScalarUnsafe(System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(ref System.Runtime.CompilerServices.Unsafe.Add(ref source, last))).AsByte());
            head.StoreUnsafe(ref destination);
            tail.StoreUnsafe(ref System.Runtime.CompilerServices.Unsafe.Add(ref destination, last));
        }
        else if (n >= 4)
        {
            nint last = n - 4;
            var head = System.Runtime.Intrinsics.Vector128.WidenLower(System.Runtime.Intrinsics.Vector128.CreateScalarUnsafe(System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(ref source)).AsByte()).AsUInt64().ToScalar();
            var tail = System.Runtime.Intrinsics.Vector128.WidenLower(System.Runtime.Intrinsics.Vector128.CreateScalarUnsafe(System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(ref System.Runtime.CompilerServices.Unsafe.Add(ref source, last))).AsByte()).AsUInt64().ToScalar();
            System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref System.Runtime.CompilerServices.Unsafe.As<ushort, byte>(ref destination), head);
            System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref System.Runtime.CompilerServices.Unsafe.As<ushort, byte>(ref System.Runtime.CompilerServices.Unsafe.Add(ref destination, last)), tail);
        }
        else if (n > 0)
        {
            nint last = n - 1;
            nint middle = n >> 1;
            destination = source;
            System.Runtime.CompilerServices.Unsafe.Add(ref destination, middle) = System.Runtime.CompilerServices.Unsafe.Add(ref source, middle);
            System.Runtime.CompilerServices.Unsafe.Add(ref destination, last) = System.Runtime.CompilerServices.Unsafe.Add(ref source, last);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static string Create(ref byte source, int length)
    {
        var result = new string('\0', length);
        ref var destination = ref System.Runtime.CompilerServices.Unsafe.As<char, ushort>(ref System.Runtime.CompilerServices.Unsafe.AsRef(in result.GetPinnableReference()));
        if (!System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
        {
            for (nint i = 0; i < length; i++)
            {
                System.Runtime.CompilerServices.Unsafe.Add(ref destination, i) = System.Runtime.CompilerServices.Unsafe.Add(ref source, i);
            }
            return result;
        }
        // blocks of 16, and the last 16 once more where the length is not a multiple
        nint at = 0;
        nint last = length - 16;
        do
        {
            Widen16(ref System.Runtime.CompilerServices.Unsafe.Add(ref source, at), ref System.Runtime.CompilerServices.Unsafe.Add(ref destination, at));
            at += 16;
        }
        while (at <= last);
        if (at < length)
        {
            Widen16(ref System.Runtime.CompilerServices.Unsafe.Add(ref source, last), ref System.Runtime.CompilerServices.Unsafe.Add(ref destination, last));
        }
        return result;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    static string CreateShort(ref byte source, int length)
    {
        var result = new string('\0', length);
        ref var destination = ref System.Runtime.CompilerServices.Unsafe.As<char, ushort>(ref System.Runtime.CompilerServices.Unsafe.AsRef(in result.GetPinnableReference()));
        nint n = length;
        if (!System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
        {
            for (nint i = 0; i < n; i++)
            {
                System.Runtime.CompilerServices.Unsafe.Add(ref destination, i) = System.Runtime.CompilerServices.Unsafe.Add(ref source, i);
            }
        }
        else if (n >= 8)
        {
            // the first 8 and the last 8, which are the same 8 or overlap
            nint last = n - 8;
            var head = System.Runtime.Intrinsics.Vector128.WidenLower(System.Runtime.Intrinsics.Vector128.CreateScalarUnsafe(System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(ref source)).AsByte());
            var tail = System.Runtime.Intrinsics.Vector128.WidenLower(System.Runtime.Intrinsics.Vector128.CreateScalarUnsafe(System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(ref System.Runtime.CompilerServices.Unsafe.Add(ref source, last))).AsByte());
            head.StoreUnsafe(ref destination);
            tail.StoreUnsafe(ref System.Runtime.CompilerServices.Unsafe.Add(ref destination, last));
        }
        else if (n >= 4)
        {
            nint last = n - 4;
            var head = System.Runtime.Intrinsics.Vector128.WidenLower(System.Runtime.Intrinsics.Vector128.CreateScalarUnsafe(System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(ref source)).AsByte()).AsUInt64().ToScalar();
            var tail = System.Runtime.Intrinsics.Vector128.WidenLower(System.Runtime.Intrinsics.Vector128.CreateScalarUnsafe(System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(ref System.Runtime.CompilerServices.Unsafe.Add(ref source, last))).AsByte()).AsUInt64().ToScalar();
            System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref System.Runtime.CompilerServices.Unsafe.As<ushort, byte>(ref destination), head);
            System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref System.Runtime.CompilerServices.Unsafe.As<ushort, byte>(ref System.Runtime.CompilerServices.Unsafe.Add(ref destination, last)), tail);
        }
        else
        {
            // 1 to 3: the first, the middle and the last, which are one, two or three places
            nint last = n - 1;
            nint middle = n >> 1;
            destination = source;
            System.Runtime.CompilerServices.Unsafe.Add(ref destination, middle) = System.Runtime.CompilerServices.Unsafe.Add(ref source, middle);
            System.Runtime.CompilerServices.Unsafe.Add(ref destination, last) = System.Runtime.CompilerServices.Unsafe.Add(ref source, last);
        }
        return result;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    static void Widen16(ref byte source, ref ushort destination)
    {
        var bytes = System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref source);
        if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated)
        {
            System.Runtime.Intrinsics.Vector256.WidenLower(bytes.ToVector256Unsafe()).StoreUnsafe(ref destination);
        }
        else
        {
            var (lower, upper) = System.Runtime.Intrinsics.Vector128.Widen(bytes);
            lower.StoreUnsafe(ref destination);
            upper.StoreUnsafe(ref System.Runtime.CompilerServices.Unsafe.Add(ref destination, 8));
        }
    }
}
