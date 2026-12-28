using System.Diagnostics;
using System.Numerics;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif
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
    //
    // Fewer than 8 chars (names, codes, tags) are written here when all of them are ASCII; every other string goes
    // on to UnsafeWriteLongString. That writer keeps seven registers and calls the transcoder for a
    // string this short, which costs more than the bytes do: measured 2.5 ns a string (StringLengthWriteBenchmark).
    // This one needs no frame. It is a method of its own, and not a branch in the other, so that the code of the
    // other stays what it was: as a branch there it cost the strings of 8 to 16 chars 0.4 ns each (a register more
    // to keep).
    // The chars are read and the bytes stored as two blocks that overlap, so no length needs a loop: four chars each
    // for 4 to 7 chars, and for 1 to 3 the first, the middle and the last char, which are the same char once or
    // twice where there are fewer than three. Nothing is read behind the last char or stored behind its byte, and
    // with a char that is not ASCII nothing is stored at all.
    // No NoInlining here: the JIT does not turn the call at the end into a jump in a method that has it, and then
    // every longer string pays for a second call. Without it the call at the end is a jump, and where a caller is
    // hot the JIT inlines this into it: a short string is then written without a call and a longer one with the one
    // call it always had. That is paid in code: 170 to 250 bytes for each string member of a generated formatter
    // that the profile has seen short strings in.
    internal static int UnsafeWriteString(ref byte destination, string? value)
    {
#if NET8_0_OR_GREATER
        // Every little-endian target (x64, Arm64, wasm): the code is plain integer arithmetic, and four chars read as
        // one integer have the first char lowest. Measured on x64 only.
        if (BitConverter.IsLittleEndian && value != null && value.Length < ShortAsciiChars)
        {
            nint length = value.Length;
            // An empty span has no first character to read, even when backed by a string.
            if (length == 0)
            {
                destination = MessagePackCode.MinFixStr;
                return 1;
            }

            ref var chars = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(value.AsSpan()));
            // A string that begins with a char that is not ASCII (text of another script) leaves here, before the
            // split at four chars: lengths that vary would otherwise cost it a misprediction for nothing.
            if (chars >= 0x80)
            {
                return UnsafeWriteLongString(ref destination, value);
            }
            if (length >= 4)
            {
                ulong first = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref chars));
                ulong last = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref chars, length - 4)));
                if (((first | last) & 0xFF80FF80FF80FF80) == 0)
                {
                    // four ASCII chars (little-endian: the first char is the lowest 16 bits) to their four bytes
                    first = (first | (first >> 8)) & 0x0000FFFF0000FFFF;
                    last = (last | (last >> 8)) & 0x0000FFFF0000FFFF;
                    destination = (byte)(MessagePackCode.MinFixStr | length);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 1), (uint)(first | (first >> 16)));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, length - 3), (uint)(last | (last >> 16)));
                    return (int)length + 1;
                }
            }
            else
            {
                uint head = chars;
                uint middle = Unsafe.Add(ref chars, length >> 1);
                uint tail = Unsafe.Add(ref chars, length - 1);
                if ((head | middle | tail) < 0x80)
                {
                    destination = (byte)(MessagePackCode.MinFixStr | length);
                    Unsafe.Add(ref destination, 1) = (byte)head;
                    Unsafe.Add(ref destination, (length >> 1) + 1) = (byte)middle;
                    Unsafe.Add(ref destination, length) = (byte)tail;
                    return (int)length + 1;
                }
            }
        }
#endif
        return UnsafeWriteLongString(ref destination, value);
    }

#if NET8_0_OR_GREATER
    // the strings UnsafeWriteString writes itself are shorter than this (its larger step is two loads of four)
    const int ShortAsciiChars = 8;
#endif

    // Every length and every text; UnsafeWriteString is the way in.
    static int UnsafeWriteLongString(ref byte destination, string? value) // no inlining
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
        // and only non-ASCII near a class boundary pays for moving the payload up (MovePayloadUp below),
        // cheaper than a second UTF8 walk (GetByteCount).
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
#elif NET8_0_OR_GREATER
        // the ASCII in front is narrowed here, without a call; the transcoder has what follows it (WriteUtf8 below)
        int byteCount = WriteUtf8(value, ref Unsafe.Add(ref destination, headerSize));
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
#elif NET8_0_OR_GREATER
            MovePayloadUp(ref Unsafe.Add(ref destination, headerSize), actualHeaderSize - headerSize, byteCount);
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

#if NET8_0_OR_GREATER
    // The payload of a str whose header was guessed a class too small, moved up to make room for the larger header:
    // the byteCount bytes at source go to source + shift (shift is 1 from fixstr to str8 and from str8 to str16, and 2
    // from str16 to str32). Text that is not ASCII comes here wherever its chars and its bytes count into different
    // classes: 11 to 31 chars, 86 to 255, 21846 to 65535.
    //
    // The two ranges overlap, and for ranges that overlap the runtime's Memmove (Span.CopyTo) leaves managed code: a
    // P/Invoke of the C library's memmove, with its frame and its GC transition, which costs several times what moving
    // some tens of bytes does. So up to 65535 bytes, the first two cases, are moved here, a block at a time from the
    // last down to the first. A block is stored above where it was loaded, so it never lands on bytes that are still
    // to be loaded; the first block, which the others may reach into, is loaded before anything is stored and stored
    // last. A payload that comes here has 32 bytes or more, so it holds a whole block, and no store leaves it.
    //
    // Out of line: a string whose guess holds never gets here.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void MovePayloadUp(ref byte source, nint shift, nint byteCount)
    {
        Debug.Assert(shift > 0 && byteCount > MessagePackRange.MaxFixStringLength);
        ref byte destination = ref Unsafe.Add(ref source, shift);
        if (byteCount > ushort.MaxValue || !Vector128.IsHardwareAccelerated)
        {
            // from str16 to str32, where the call is nothing next to 64 KB and more; or no vectors to move with
            MemoryMarshal.CreateSpan(ref source, (int)byteCount).CopyTo(MemoryMarshal.CreateSpan(ref destination, (int)byteCount));
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            var first = Vector256.LoadUnsafe(ref source);
            for (nint at = byteCount - 32; at > 0; at -= 32)
            {
                Vector256.LoadUnsafe(ref source, (nuint)at).StoreUnsafe(ref destination, (nuint)at);
            }
            first.StoreUnsafe(ref destination);
        }
        else
        {
            var first = Vector128.LoadUnsafe(ref source);
            for (nint at = byteCount - 16; at > 0; at -= 16)
            {
                Vector128.LoadUnsafe(ref source, (nuint)at).StoreUnsafe(ref destination, (nuint)at);
            }
            first.StoreUnsafe(ref destination);
        }
    }

    // The body of a str: the chars of a string as UTF-8.
    //
    // Most strings are ASCII and short, and for those the call of the transcoder (Utf8.FromUtf16) and its way in cost
    // more than the bytes do. So the ASCII in front of a string is narrowed here, inside UnsafeWriteString and without
    // a call, which for a string that is ASCII is all there is to do. The transcoder gets what follows the first char
    // that is not ASCII. A string of fewer than 8 chars (one with a char that is not ASCII: UnsafeWriteString wrote the
    // others), a string that begins with a char that is not ASCII, and every target but x64 take the transcoder alone.
    //
    // The bytes are the transcoder's for every input: ASCII is one byte a char either way, and everything else is the
    // transcoder's own. No byte is stored that the transcoder would not store.

    // the fewest chars NarrowAsciiHead takes (its smallest step is two loads of eight)
    const int AsciiHeadMinimumChars = 8;

    // the most chars narrowed in place; longer strings go to the runtime's routine (NarrowLongAsciiHead)
    const int AsciiHeadInlineChars = 64;

    /// <summary>
    /// Writes <paramref name="value"/> as UTF-8 at <paramref name="destination"/>, where 3 bytes for each char are
    /// writable, and returns the bytes written.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int WriteUtf8(string value, ref byte destination)
    {
        int length = value.Length;
        if (length >= AsciiHeadMinimumChars && Sse2.IsSupported)
        {
            ref var chars = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(value.AsSpan()));
            if (chars < 0x80)
            {
                int head = length <= AsciiHeadInlineChars
                    ? (int)NarrowAsciiHead(ref chars, ref destination, length)
                    : NarrowLongAsciiHead(value, ref destination);
                return head == length ? head : head + WriteUtf8Rest(value, ref destination, head);
            }
        }

        // a string of fewer than 8 chars, or one that begins with a char that is not ASCII: the transcoder alone
        Utf8.FromUtf16(value, MemoryMarshal.CreateSpan(ref destination, 3 * length), out _, out int byteCount);
        return byteCount;
    }

    // What follows the ASCII head. Out of line, because it is the rare case: inline, its start that varies would be
    // bookkeeping in UnsafeWriteString for the strings that never get here.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int WriteUtf8Rest(string value, ref byte destination, int start)
    {
        Utf8.FromUtf16(value.AsSpan(start), MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, start), 3 * (value.Length - start)), out _, out int byteCount);
        return byteCount;
    }

    // More than 64 chars: the runtime's routine, which has wider vectors. Out of line, so that its span and the count
    // it hands out by reference are not slots in UnsafeWriteString's frame, cleared on entry for every string.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int NarrowLongAsciiHead(string value, ref byte destination)
    {
        Ascii.FromUtf16(value, MemoryMarshal.CreateSpan(ref destination, value.Length), out int narrowed);
        return narrowed;
    }

    // Narrows the chars in front of the first that is not ASCII and returns how many they are. 8 chars or more, and
    // as many bytes writable at the destination; no byte behind those is stored.
    // Sixteen chars at a time, the last sixteen placed at the end of the text (over the ones before), so there is no
    // tail to finish char by char. Of the sixteen that hold the first char that is not ASCII all sixteen bytes are
    // stored; those from that char on are overwritten by the transcoder, which has a byte or more for each of them.
    // Inlined into UnsafeWriteString: it needs no call and no register saved.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static nint NarrowAsciiHead(ref ushort chars, ref byte destination, nint length)
    {
        var notAscii = Vector128.Create((ushort)0xFF80);
        Vector128<ushort> first;
        Vector128<ushort> second;
        nint at = 0;
        if (length < 16)
        {
            // 8 to 15 chars: the first eight and the last eight, which overlap
            first = Vector128.LoadUnsafe(ref chars);
            second = Vector128.LoadUnsafe(ref chars, (nuint)(length - 8));
            if (((first | second) & notAscii) == Vector128<ushort>.Zero)
            {
                Unsafe.WriteUnaligned(ref destination, Sse2.PackUnsignedSaturate(first.AsInt16(), first.AsInt16()).AsUInt64().ToScalar());
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, length - 8), Sse2.PackUnsignedSaturate(second.AsInt16(), second.AsInt16()).AsUInt64().ToScalar());
                return length;
            }
            Unsafe.WriteUnaligned(ref destination, Sse2.PackUnsignedSaturate(first.AsInt16(), first.AsInt16()).AsUInt64().ToScalar());
            var inFirst = (uint)Sse2.MoveMask(Vector128.Equals(first & notAscii, Vector128<ushort>.Zero).AsByte()) ^ 0xFFFF;
            if (inFirst != 0)
            {
                return BitOperations.TrailingZeroCount(inFirst) >> 1;
            }
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, length - 8), Sse2.PackUnsignedSaturate(second.AsInt16(), second.AsInt16()).AsUInt64().ToScalar());
            var inSecond = (uint)Sse2.MoveMask(Vector128.Equals(second & notAscii, Vector128<ushort>.Zero).AsByte()) ^ 0xFFFF;
            return length - 8 + (BitOperations.TrailingZeroCount(inSecond) >> 1);
        }
        while (true)
        {
            first = Vector128.LoadUnsafe(ref chars, (nuint)at);
            second = Vector128.LoadUnsafe(ref chars, (nuint)at + 8);
            Sse2.PackUnsignedSaturate(first.AsInt16(), second.AsInt16()).StoreUnsafe(ref destination, (nuint)at);
            if (((first | second) & notAscii) != Vector128<ushort>.Zero)
            {
                break;
            }
            at += 16;
            if (at == length)
            {
                return length;
            }
            if (length - at < 16)
            {
                at = length - 16; // the last sixteen once more: those in front of them are ASCII and stored again as they are
            }
        }
        var ascii = (uint)Sse2.MoveMask(Vector128.Equals(first & notAscii, Vector128<ushort>.Zero).AsByte())
            | ((uint)Sse2.MoveMask(Vector128.Equals(second & notAscii, Vector128<ushort>.Zero).AsByte()) << 16);
        return at + (BitOperations.TrailingZeroCount(~ascii) >> 1);
    }
#endif
}
