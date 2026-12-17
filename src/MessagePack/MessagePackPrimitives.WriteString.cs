using System.Text;
using System.Text.Unicode;

namespace MessagePack;

public static partial class MessagePackPrimitives
{
    // above this length the O(1) worst-case bound 3n+5 no longer fits in int;
    // the huge paths below switch to an exact GetByteCount walk so any string whose UTF-8 fits in a byte[] stays
    // writable (instead of failing on an artificial worst-case limit)
    const int MaxWorstCaseStringLength = (int.MaxValue - 5) / 3; // 715,827,880

    // O(1) normally. For strings longer than 715,827,880 chars the worst-case bound overflows int,
    // so this walks the string once (O(n)) for an exact count instead.
    /// <summary>
    /// Destination size sufficient to write <paramref name="value"/> as a str, the largest header plus the UTF-8 worst case of 3 bytes per char, or 1 for null.
    /// Throws <see cref="OverflowException"/> or <see cref="ArgumentException"/> only when the encoded bytes cannot fit in an array at all.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetMaxStringByteCount(string? value)
    {
        if (value == null)
        {
            return 1;
        }
        int length = value.Length;
        if (length > MaxWorstCaseStringLength)
        {
            return GetHugeStringByteCount(value);
        }
        return length * 3 + 5;

        // cold, out of line to keep the hot path within inlining budget.
        // GetByteCount throws ArgumentException when the utf8 length itself exceeds int.MaxValue;
        // checked catches the +5 wraparound just below that (a negative return would pass callers' capacity checks and
        // turn into an out-of-bounds write inside UnsafeWriteString)
        [MethodImpl(MethodImplOptions.NoInlining)]
        static int GetHugeStringByteCount(string value) => checked(Encoding.UTF8.GetByteCount(value) + 5);
    }

    /// <summary>
    /// Writes a string in the smallest msgpack str format, or nil when null. Requires only the encoded size, the exact UTF-8 byte count plus header.
    /// A destination sized with <see cref="GetMaxStringByteCount"/> takes the single-pass fast path; a tighter one falls back to counting the bytes first.
    /// </summary>
    public static bool TryWriteString(Span<byte> destination, string? value, out int bytesWritten)
    {
        if (value == null)
        {
            return TryWriteNil(destination, out bytesWritten);
        }
        // fast path: with worst-case room the single-pass speculative writer (the same code behind buffer.WriteString)
        // runs instead of the two-pass exact-count fallback. The bound is checked against the actual span,
        // and value is read once as a parameter, so a caller-side stale size can only send us down the slow path,
        // never past the end of destination.
        int length = value.Length;
        if (length <= MaxWorstCaseStringLength && destination.Length >= length * 3 + 5)
        {
            bytesWritten = UnsafeWriteString(ref MemoryMarshal.GetReference(destination), value);
            return true;
        }
        // a destination holds at most int.MaxValue bytes, a string of more than that many characters' worth of UTF-8
        // never fits (and GetByteCount throws ArgumentException when the count overflows int)
        if (length > destination.Length)
        {
            bytesWritten = 0;
            return false;
        }
        int byteCount;
        if (length <= MaxWorstCaseStringLength)
        {
            byteCount = Encoding.UTF8.GetByteCount(value);
        }
        else
        {
            try
            {
                byteCount = Encoding.UTF8.GetByteCount(value);
            }
            catch (ArgumentException)
            {
                // more than int.MaxValue bytes of UTF-8: no span is that long
                bytesWritten = 0;
                return false;
            }
        }
        int headerSize = byteCount <= MessagePackRange.MaxFixStringLength ? 1 : byteCount <= byte.MaxValue ? 2 : byteCount <= ushort.MaxValue ? 3 : 5;
        // subtraction form so headerSize + byteCount can't overflow int
        if (destination.Length - headerSize >= byteCount)
        {
            TryWriteStringHeader(destination, byteCount, out _);
            // GetByteCount (replacement fallback) and FromUtf16 (replace: true)
            // agree on U+FFFD for invalid surrogates, so the exact-size span is always filled exactly
            Utf8.FromUtf16(value, destination.Slice(headerSize, byteCount), out _, out _);
            bytesWritten = headerSize + byteCount;
            return true;
        }
        bytesWritten = 0;
        return false;
    }

    /// <summary>
    /// Writes a str from already-encoded UTF-8 bytes. Requires only the encoded size (header + utf8Value.Length bytes).
    /// utf8Value may overlap destination, so a payload already sitting at the start of the buffer can be wrapped in place.
    /// </summary>
    public static bool TryWriteString(Span<byte> destination, ReadOnlySpan<byte> utf8Value, out int bytesWritten)
    {
        int byteCount = utf8Value.Length;
        int headerSize = byteCount <= MessagePackRange.MaxFixStringLength ? 1 : byteCount <= byte.MaxValue ? 2 : byteCount <= ushort.MaxValue ? 3 : 5;
        // subtraction form so headerSize + byteCount can't overflow int
        if (destination.Length - headerSize >= byteCount)
        {
            // payload before header, see TryWriteBinary: overlap-safe at no cost in this layer
            utf8Value.CopyTo(destination.Slice(headerSize));
            TryWriteStringHeader(destination, byteCount, out _);
            bytesWritten = headerSize + byteCount;
            return true;
        }
        bytesWritten = 0;
        return false;
    }

    // Writes a string in the smallest msgpack str format (nil when null).
    // Destination must have GetMaxStringByteCount(value) bytes (utf8 worst case + largest header).
    // Internal only. Sizing and writing from two separate reads of a mutable field (TOCTOU)
    // would overflow the reservation. The safe entrances, buffer.WriteString and TryWriteString's worst-case fast path,
    // reach this exact code with size and data derived from one read of one parameter, so the speed is fully retained.
    internal static int UnsafeWriteString(ref byte destination, string? value) // no inlining
    {
        if (value == null)
        {
            return UnsafeWriteNil(ref destination);
        }

        int length = value.Length;
        if (length > MaxWorstCaseStringLength)
        {
            // the speculative path's 3 * length span would overflow int here
            return WriteHugeString(ref destination, value);
        }

        // Single pass, class-stability strategy: byteCount always lies in [length, 3*length],
        // so wherever class(length) == class(3*length) the guessed header size is provably exact (L in [0..10],
        // [32..85], [256..21845], [65536..]); in the straddle zones the guess is exact for ASCII (byteCount == length),
        // and only non-ASCII near a class boundary pays a payload memmove,
        // far cheaper than a second UTF8 walk (GetByteCount).
        int headerSize = length <= 31 ? 1
                       : length <= 255 ? 2
                       : length <= 65535 ? 3
                       : 5;

        // Utf8.FromUtf16 over Encoding.UTF8.GetBytes: both inline down to the same Utf8Utility.TranscodeToUtf8,
        // but GetBytes pays a frozen Encoding.UTF8 load plus a pointer-diff/2 chain to recompute charsConsumed;
        // FromUtf16's OperationStatus check is 2 instructions and charsRead is discarded (-0.3ns/op on short strings).
        // Invalid surrogates replace with U+FFFD in both, so output is identical.
#if NETSTANDARD2_0
        int byteCount;
        unsafe
        {
            fixed (char* chars = value)
            fixed (byte* bytes = &Unsafe.Add(ref destination, headerSize))
            {
                byteCount = Encoding.UTF8.GetBytes(chars, length, bytes, 3 * length);
            }
        }
#else
        Utf8.FromUtf16(value, MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, headerSize), 3 * length), out _, out int byteCount);
#endif

        int actualHeaderSize = byteCount <= 31 ? 1
                             : byteCount <= 255 ? 2
                             : byteCount <= 65535 ? 3
                             : 5;
        if (actualHeaderSize != headerSize)
        {
            // byteCount >= length implies the guess can only be too small: move forward
#if NETSTANDARD2_0
            // overlapping regions: Buffer.MemoryCopy has memmove semantics
            unsafe
            {
                fixed (byte* p = &destination)
                {
                    Buffer.MemoryCopy(p + headerSize, p + actualHeaderSize, byteCount, byteCount);
                }
            }
#else
            MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, headerSize), byteCount)
                .CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, actualHeaderSize), byteCount));
#endif
        }

        // header written after the payload, so no scratch bytes allowed (unlike UnsafeWriteStringHeader,
        // whose scratch would clobber the payload start): once per string.
        // must switch on actualHeaderSize: when the guess missed, the payload was moved and the header class is the
        // recomputed one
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
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 1), MessagePackEndian.ToBigEndian((ushort)byteCount));
                break;
            default:
                destination = MessagePackCode.Str32;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 1), MessagePackEndian.ToBigEndian((uint)byteCount));
                break;
        }

        return actualHeaderSize + byteCount;

        // byteCount >= length > 65535 means always str32: the header is known upfront, so no speculation needed,
        // one exact GetByteCount walk, then encode once at the final position. GetByteCount (replacement fallback)
        // and FromUtf16 (replace: true) agree on U+FFFD for invalid surrogates,
        // so the exact-size span is always filled exactly.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static int WriteHugeString(ref byte destination, string value)
        {
            int byteCount = Encoding.UTF8.GetByteCount(value);
            destination = MessagePackCode.Str32;
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 1), MessagePackEndian.ToBigEndian((uint)byteCount));
#if NETSTANDARD2_0
            unsafe
            {
                fixed (char* chars = value)
                fixed (byte* bytes = &Unsafe.Add(ref destination, 5))
                {
                    Encoding.UTF8.GetBytes(chars, value.Length, bytes, byteCount);
                }
            }
#else
            Utf8.FromUtf16(value, MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, 5), byteCount), out _, out _);
#endif
            return checked(5 + byteCount);
        }
    }

    // Writes a str from already-encoded UTF-8 bytes (the fast path for cached property names and u8 literals;
    // the caller guarantees the bytes are valid UTF-8, they are copied as-is).
    // Destination must have utf8Value.Length + 5 bytes. Internal only, see UnsafeWriteString(string?).
    // Generated code writes constant keys via UnsafeWriteRaw with the header pre-encoded into the blob instead.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int UnsafeWriteString(ref byte destination, ReadOnlySpan<byte> utf8Value)
    {
        // unlike the string overload no speculation is needed: the length is the byte count,
        // so the header class is exact upfront (same shape as UnsafeWriteBinary);
        // the fast header's scratch bytes land in [1..5) and are overwritten by the payload copy right after,
        // so utf8Value must not overlap destination (see UnsafeWriteBinary)
        int headerSize = UnsafeWriteStringHeader(ref destination, utf8Value.Length);
#if NETSTANDARD2_0
        if (utf8Value.Length > 0)
        {
            Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref destination, headerSize), ref MemoryMarshal.GetReference(utf8Value), (uint)utf8Value.Length);
        }
#else
        utf8Value.CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, headerSize), utf8Value.Length));
#endif
        return headerSize + utf8Value.Length;
    }
}
