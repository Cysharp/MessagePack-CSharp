using BenchmarkDotNet.Attributes;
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
}
