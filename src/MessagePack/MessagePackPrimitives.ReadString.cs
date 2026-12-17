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
        if (byteCount > MaxStringLength && Utf8CharCount(utf8) > MaxStringLength)
        {
            // more characters than a string can hold (GetString would fail with OutOfMemoryException): not a value this
            // reader can produce
            tokenSize = 0;
            return DecodeResult.TokenMismatch;
        }
#if NET8_0_OR_GREATER
        value = DecodeString(utf8, source.Length - headerSize);
#else
        value = Encoding.UTF8.GetString(utf8);
#endif
        return DecodeResult.Success;
    }

#if NET8_0_OR_GREATER
    // ASCII, the usual content of a str, is widened as Latin-1: one pass into the new string, where the UTF-8 decoder
    // counts the characters first and decodes second. Every other payload goes through the UTF-8 decoder, so the string
    // is the same for every input. Up to 16 bytes are tested with one vector when 16 bytes are there to load (available counts
    // the bytes from the payload's first to the end of the window); the bits of the bytes after the payload are masked off.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    static string DecodeString(ReadOnlySpan<byte> utf8, int available)
    {
        bool ascii;
        if (utf8.Length <= 16 && available >= 16 && System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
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
            return Encoding.Latin1.GetString(utf8);
        }
        return utf8.Length <= ShortUtf8Bytes ? DecodeShortUtf8(utf8) : Encoding.UTF8.GetString(utf8);
    }

    // A payload of up to 256 bytes that is not ASCII is decoded into a stack window and copied into the string: GetString
    // would count the characters first, a walk that costs more than the copy (measured up to 255 bytes). UTF-8 never
    // decodes to more chars than it has bytes (a malformed byte becomes one U+FFFD), so the window always holds the result.
    // The frame is a leaf (512 bytes, not zeroed), never on a recursive path.
    const int ShortUtf8Bytes = 256;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    [System.Runtime.CompilerServices.SkipLocalsInit]
    static string DecodeShortUtf8(ReadOnlySpan<byte> utf8)
    {
        Span<char> chars = stackalloc char[ShortUtf8Bytes];
        int written = Encoding.UTF8.GetChars(utf8, chars);
        return new string(chars.Slice(0, written));
    }
#endif

    // the longest string the runtime allocates (0x3FFFFFDF characters); a str of more bytes may still decode to fewer
    const int MaxStringLength = 0x3FFFFFDF;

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
}
