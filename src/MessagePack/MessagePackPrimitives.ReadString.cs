#if NET9_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif
using System.Text;

namespace MessagePack;

public static partial class MessagePackPrimitives
{
    /// <summary>Reads a str as a string, and nil as null. On InsufficientBuffer, tokenSize reports header plus payload so one fetch completes the token.</summary>
    public static DecodeResult TryReadString(ReadOnlySpan<byte> source, out string? value, out int tokenSize)
    {
        value = null;
        if (!source.IsEmpty && source[0] == MessagePackCode.Nil)
        {
            tokenSize = 1;
            return DecodeResult.Success;
        }
        var r = TryReadStringHeader(source, out int byteCount, out int headerSize);
        if (r != DecodeResult.Success)
        {
            tokenSize = headerSize; // header's own requirement (or 0 on mismatch)
            return r;
        }
        if (byteCount > int.MaxValue - headerSize) // overflow guard, see TryReadBinary
        {
            tokenSize = 0;
            return DecodeResult.TokenMismatch;
        }
        tokenSize = headerSize + byteCount;
        if (source.Length - headerSize < byteCount)
        {
            return DecodeResult.InsufficientBuffer;
        }

        var utf8 = source.Slice(headerSize, byteCount);
        if (ExceedsStringLength(utf8))
        {
            // more characters than a string can hold (GetString would fail with OutOfMemoryException): not a value this
            // reader can produce
            tokenSize = 0;
            return DecodeResult.TokenMismatch;
        }
#if NET9_0_OR_GREATER
        value = DecodeString(utf8, source.Length - headerSize);
#else
        value = Encoding.UTF8.GetString(utf8);
#endif
        return DecodeResult.Success;
    }

    /// <summary>Reads a str payload as a UTF-8 slice of source without copying. Nil is a mismatch. On InsufficientBuffer, tokenSize reports header plus payload.</summary>
    public static DecodeResult TryReadStringSpan(ReadOnlySpan<byte> source, out ReadOnlySpan<byte> utf8Value, out int tokenSize)
    {
        utf8Value = default;
        var r = TryReadStringHeader(source, out int byteCount, out int headerSize);
        if (r != DecodeResult.Success)
        {
            tokenSize = headerSize; // header's own requirement (or 0 on mismatch)
            return r;
        }
        if (byteCount > int.MaxValue - headerSize) // overflow guard, see TryReadBinary
        {
            tokenSize = 0;
            return DecodeResult.TokenMismatch;
        }
        tokenSize = headerSize + byteCount;
        if (source.Length - headerSize < byteCount)
        {
            return DecodeResult.InsufficientBuffer;
        }
        utf8Value = source.Slice(headerSize, byteCount);
        return DecodeResult.Success;
    }

    // the longest string the runtime allocates (0x3FFFFFDF characters); a str of more bytes may still decode to fewer
    const int MaxStringLength = 0x3FFFFFDF;

    internal static bool ExceedsStringLength(ReadOnlySpan<byte> utf8) =>
        utf8.Length > MaxStringLength && Utf8CharCount(utf8) > MaxStringLength;

    static int Utf8CharCount(ReadOnlySpan<byte> utf8)
    {
#if NETSTANDARD2_0
        unsafe
        {
            fixed (byte* p = utf8)
            {
                return Encoding.UTF8.GetCharCount(p, utf8.Length);
            }
        }
#else
        return Encoding.UTF8.GetCharCount(utf8);
#endif
    }

#if NET9_0_OR_GREATER
    // The string of a str payload. It is the UTF-8 decoder's for every input; what differs is the route to it.
    // Encoding.UTF8.GetString walks the bytes twice, once to count the chars and once to decode, so the two common
    // cases get a route with one walk:
    //   ASCII, the usual content: every byte is one char, so the bytes are widened straight into the new string.
    //   Other text of up to 1024 bytes: decoded into a stack window and copied into the string from there.
    // Up to 16 bytes are tested for ASCII with one vector when 16 bytes are there to load (available counts the bytes
    // from the payload's first to the end of the window); the bits of the bytes after the payload are masked off.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static string DecodeString(ReadOnlySpan<byte> utf8, int available)
    {
        bool ascii;
        if (utf8.Length <= 16 && available >= 16 && Vector128.IsHardwareAccelerated)
        {
            var bytes = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(utf8));
            ascii = (Vector128.ExtractMostSignificantBits(bytes) & ((1u << utf8.Length) - 1)) == 0;
        }
        else
        {
            ascii = Ascii.IsValid(utf8);
        }
        if (ascii)
        {
            return AsciiToString(utf8);
        }
        return utf8.Length <= ShortUtf8Bytes ? DecodeShortUtf8(utf8) : Encoding.UTF8.GetString(utf8);
    }

    // UTF-8 never decodes to more chars than it has bytes (a malformed byte becomes one U+FFFD), so a window of as many
    // chars as the longest payload has bytes always holds the result. The frame is a leaf (2 KB, not zeroed),
    // never on a recursive path.
    //
    // 1024 bytes, because the window is ahead of GetString wherever it was measured: a quarter of the time is saved on
    // text of 3-byte chars and a third and more on text in a Latin script with accents, at 258 bytes as at 1023, and a
    // long ASCII text with one other char in it reads as fast as before. Above the window the same holds for a
    // buffer from a pool, except for that last text, which loses a fifth to the copy; so above it GetString stays.
    const int ShortUtf8Bytes = 1024;

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SkipLocalsInit]
    static string DecodeShortUtf8(ReadOnlySpan<byte> utf8)
    {
        Span<char> chars = stackalloc char[ShortUtf8Bytes];
        int written = Encoding.UTF8.GetChars(utf8, chars);
        return new string(chars.Slice(0, written));
    }

    // ASCII bytes (the caller has tested them) to a string. string.Create allocates the string and hands its chars to the callback, so the bytes
    // are widened into the string itself, in one pass, without ever writing to a string that already exists.
    //
    // The widening is written out here instead of left to Encoding.Latin1.GetString. That routine takes a length
    // apart by many branches (an unaligned head, a loop of aligned vectors, a tail of 8, 4, 2 and 1 bytes), and the
    // strings of a document have every length, so those branches are mispredicted. Here the length picks one of four
    // cases and each is straight-line code: loads and stores that overlap cover 1 to 3, 4 to 7 and 8 to 15 bytes, and
    // 16 and more are blocks of 16 with the last block placed at the end of the text.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static string AsciiToString(ReadOnlySpan<byte> ascii)
    {
        return string.Create(ascii.Length, new AsciiSource(ascii), static (chars, source) => WidenAscii(
            ref MemoryMarshal.GetReference(source.Bytes),
            ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(chars)),
            chars.Length));
    }

    // The state of string.Create is a type of this library's own on purpose. string.Create<TState> is compiled once
    // for each TState, for every caller in the process, and the JIT makes the callback a direct call only for the one
    // it sees most. With a common type such as ReadOnlySpan<byte> that code would be shared with unrelated callers and
    // their callbacks; with a type nobody else has, the callback is always this one.
    readonly ref struct AsciiSource
    {
        public readonly ReadOnlySpan<byte> Bytes;

        public AsciiSource(ReadOnlySpan<byte> bytes) => Bytes = bytes;
    }

    // one char for each of the n bytes, and none beyond them
    static void WidenAscii(ref byte source, ref ushort destination, nint n)
    {
        if (!Vector128.IsHardwareAccelerated)
        {
            for (nint i = 0; i < n; i++)
            {
                Unsafe.Add(ref destination, i) = Unsafe.Add(ref source, i);
            }
        }
        else if (n >= 16)
        {
            // blocks of 16, and the last 16 once more where the length is not a multiple
            nint at = 0;
            nint last = n - 16;
            do
            {
                Widen16(ref Unsafe.Add(ref source, at), ref Unsafe.Add(ref destination, at));
                at += 16;
            }
            while (at <= last);
            if (at < n)
            {
                Widen16(ref Unsafe.Add(ref source, last), ref Unsafe.Add(ref destination, last));
            }
        }
        else if (n >= 8)
        {
            // the first 8 and the last 8, which are the same 8 or overlap
            nint last = n - 8;
            var head = Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref source)).AsByte());
            var tail = Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, last))).AsByte());
            head.StoreUnsafe(ref destination);
            tail.StoreUnsafe(ref Unsafe.Add(ref destination, last));
        }
        else if (n >= 4)
        {
            // the first 4 and the last 4
            nint last = n - 4;
            var head = Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref source)).AsByte()).AsUInt64().ToScalar();
            var tail = Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, last))).AsByte()).AsUInt64().ToScalar();
            Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref destination), head);
            Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref destination, last)), tail);
        }
        else if (n > 0)
        {
            // 1 to 3: the first, the middle and the last, which are one, two or three places
            nint last = n - 1;
            nint middle = n >> 1;
            destination = source;
            Unsafe.Add(ref destination, middle) = Unsafe.Add(ref source, middle);
            Unsafe.Add(ref destination, last) = Unsafe.Add(ref source, last);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void Widen16(ref byte source, ref ushort destination)
    {
        var bytes = Vector128.LoadUnsafe(ref source);
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256.WidenLower(bytes.ToVector256Unsafe()).StoreUnsafe(ref destination);
        }
        else
        {
            var (lower, upper) = Vector128.Widen(bytes);
            lower.StoreUnsafe(ref destination);
            upper.StoreUnsafe(ref Unsafe.Add(ref destination, 8));
        }
    }
#endif
}
