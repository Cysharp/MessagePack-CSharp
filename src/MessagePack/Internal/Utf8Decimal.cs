using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MessagePack.Formatters;

namespace MessagePack.Internal;

// decimal <-> its invariant text, for the values the general number formatting of the BCL is overkill for: a mantissa
// that fits 64 bits (prices, quantities, percentages, totals). Utf8Formatter / Utf8Parser go through the NumberBuffer
// machinery shared with every numeric type and format (15 ns per value each way on a document of prices, more than
// the rest of the document's fields together); here a short value is a handful of multiplications on one register.
//
// The text is the BCL's, byte for byte, and so is the parsed value, bit for bit (scale included): both functions
// decline whatever they do not cover and the caller falls back to the BCL, so the wire format does not change and
// nothing new is accepted or rejected. DecimalTextTests holds the two to that against the BCL on every target.
internal static class Utf8Decimal
{
    /// <summary>The longest text: a sign, 29 digits and a point, or "-0." and 28 decimals.</summary>
    internal const int MaxLength = 31;

    const ulong AsciiZeros = 0x3030303030303030;

    // decimal in memory: flags (bit 31 the sign, bits 16-23 the scale), the high 32 bits, the low 64 bits of the mantissa.
    // CoreLib declares the low half as one ulong; .NET Framework and Mono declare it as two ints (lo, mid), which are
    // the same bytes on a little-endian machine. Not a documented contract, so it is verified once per process.
    //
    // The value is read in place (TryFormat takes it by reference), with the field widths of CoreLib, so that a load
    // is never wider than the store that wrote those bytes. Taking the address of a by-value decimal instead makes
    // the JIT of .NET 10 copy it first: 16 bytes loaded right after stores of 4, 4 and 8, which the store buffer
    // cannot forward. That stall cost about 8 ns a value inside a generated formatter, more than the conversion
    // itself (.NET 11 does not emit the copy). Splitting Low into two 32-bit loads costs 1 ns on .NET 11.
    [StructLayout(LayoutKind.Sequential)]
    struct Bits
    {
        public int Flags;
        public uint High;
        public ulong Low;
    }

    static readonly bool LayoutKnown = CheckLayout();

    static bool CheckLayout()
    {
        if (Unsafe.SizeOf<decimal>() != Unsafe.SizeOf<Bits>())
        {
            return false;
        }
        var sample = new decimal(unchecked((int)0x89ABCDEF), 0x01234567, 0x0000002A, isNegative: true, scale: 5);
        var bits = Unsafe.As<decimal, Bits>(ref sample);
        return bits.Flags == unchecked((int)0x80050000) && bits.High == 0x0000002A && bits.Low == 0x0123456789ABCDEF;
    }

    /// <summary>
    /// Writes the invariant text of <paramref name="value"/>, the bytes <c>Utf8Formatter.TryFormat</c> writes.
    /// </summary>
    /// <param name="value">The value to write, read where it is (see <see cref="Bits"/>).</param>
    /// <param name="destination">At least <see cref="MaxLength"/> bytes; the bytes past the returned length are scratch.</param>
    /// <returns>The number of bytes written, or 0 when the value is left to the BCL (a mantissa over 64 bits).</returns>
    internal static int TryFormat(in decimal value, Span<byte> destination)
    {
        if (!LayoutKnown)
        {
            DecimalCodec.GetValidatedScale(decimal.GetBits(value)[3]);
            return 0;
        }

        // A decimal from raw memory may have bypassed its constructor. Validate the exact scale
        // used for FormatLong's unchecked copies before writing or handing the value to the BCL.
        ref var bits = ref Unsafe.As<decimal, Bits>(ref Unsafe.AsRef(in value));
        var flags = bits.Flags;
        var scale = DecimalCodec.GetValidatedScale(flags);
        if (bits.High != 0 || destination.Length < MaxLength)
        {
            return 0;
        }
        var mantissa = bits.Low;
        // a negative zero is written without its sign ("0.00"), like decimal.ToString.
        // Arithmetic (the top bit of the flags, and of m | -m: set for every m but 0), so signs in any order cost no branch
        var sign = (int)(((uint)flags & (uint)((mantissa | (0 - mantissa)) >> 32)) >> 31);

        ref var start = ref MemoryMarshal.GetReference(destination);
        start = (byte)'-';
        start = ref Unsafe.Add(ref start, sign);

        if (mantissa >= 100_000_000 || scale > 7)
        {
            return sign + FormatLong(mantissa, scale, ref start);
        }

        // Up to 8 digits and 7 decimals, without a branch on the number of digits (which is what a document of
        // prices and quantities makes unpredictable): the 8 digits zero-padded in one register, shifted down past
        // the leading zeros, stored whole, and the decimals stored once more one byte further to open the point.
        var digits = EightDigits((uint)mantissa);
        // the leading zeros go, but one digit stays in front of the point: "0.05" is 3 digits of 00000005.
        // That digit is marked as if it were not a zero, so the count stops there by itself (a zero is as common
        // a value as any, and a comparison here would be a branch nobody can predict)
        var stop = (7 - scale) << 3;
        var skipBits = BitOperations.TrailingZeroCount(digits | (1UL << stop)) & ~7;
        var text = (digits | AsciiZeros) >> skipBits;
        var count = 8 - (skipBits >> 3);
        var whole = count - scale;

        WriteLittleEndian(ref start, text);
        // without decimals these two stores land past the text, in the scratch (as does whatever the wrapped shift of 8 digits leaves)
        Unsafe.Add(ref start, whole) = (byte)'.';
        WriteLittleEndian(ref Unsafe.Add(ref start, whole + 1), text >> (whole << 3));
        return sign + count + (int)((uint)-scale >> 31); // the point, when there are decimals
    }

    // Any 64 bit mantissa (20 digits) at any scale (28): the digits right-aligned in 32 zeros, then the two sides of the point copied out.
    [MethodImpl(MethodImplOptions.NoInlining)]
    [SkipLocalsInit]
    static int FormatLong(ulong mantissa, int scale, ref byte destination)
    {
        Span<byte> digits = stackalloc byte[32];
        ref var first = ref MemoryMarshal.GetReference(digits);
        var high = mantissa / 10_000_000_000_000_000; // at most 1844
        var rest = mantissa - (high * 10_000_000_000_000_000);
        var middle = rest / 100_000_000;
        var low = rest - (middle * 100_000_000);
        WriteLittleEndian(ref first, AsciiZeros);
        WriteLittleEndian(ref Unsafe.Add(ref first, 8), EightDigits((uint)high) | AsciiZeros);
        WriteLittleEndian(ref Unsafe.Add(ref first, 16), EightDigits((uint)middle) | AsciiZeros);
        WriteLittleEndian(ref Unsafe.Add(ref first, 24), EightDigits((uint)low) | AsciiZeros);

        // the first digit to write: the first that is not a zero, or the one in front of the point
        var limit = 31 - scale;
        var from = 12;
        while (from < limit && digits[from] == (byte)'0')
        {
            from++;
        }
        if (from > limit)
        {
            from = limit;
        }

        var whole = 32 - scale - from;
        Unsafe.CopyBlockUnaligned(ref destination, ref Unsafe.Add(ref first, from), (uint)whole);
        if (scale == 0)
        {
            return whole;
        }
        Unsafe.Add(ref destination, whole) = (byte)'.';
        Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref destination, whole + 1), ref Unsafe.Add(ref first, 32 - scale), (uint)scale);
        return whole + 1 + scale;
    }

    /// <summary>
    /// Parses what <see cref="TryFormat"/> writes: an optional minus sign, digits, and optionally a point and more
    /// digits, 19 digits at most. The value is the one <c>Utf8Parser.TryParse</c> gives for that text, scale included.
    /// </summary>
    /// <param name="window">The readable bytes from the start of the text; may run past it (a longer window lets a short text be read as one word).</param>
    /// <param name="length">The length of the text.</param>
    /// <param name="value">The parsed value.</param>
    /// <returns>False for anything else (a plus sign, an exponent, no digit on a side of the point, more digits, a negative zero): left to the BCL.</returns>
    internal static bool TryParse(ReadOnlySpan<byte> window, int length, out decimal value)
    {
        value = default;
        if ((uint)length > (uint)window.Length || length == 0)
        {
            return false;
        }

        ref var text = ref MemoryMarshal.GetReference(window);
        var negative = text == (byte)'-';
        if (negative)
        {
            text = ref Unsafe.Add(ref text, 1);
            length--;
            window = window.Slice(1);
        }

        ulong mantissa;
        int scale;
        if ((uint)(length - 1) < 8 && window.Length >= 8)
        {
            // Up to 8 characters in one word, again without a branch on their number: moved to the top of the word,
            // the point (if any) closed by moving the digits in front of it up one byte, the freed bytes at the bottom
            // filled with zeros, and the 8 digits that leaves converted together.
            var shift = (8 - length) << 3;
            var mask = ulong.MaxValue << shift; // the bytes of the text
            var word = ReadLittleEndian(ref text) << shift;

            // With or without a point is as unpredictable as the number of digits ("21", "383.29"), so there is no
            // branch on it either: without one, every mask below comes out as "nothing in front, nothing to close".
            var dots = word ^ 0x2E2E2E2E2E2E2E2E;
            dots = (dots - 0x0101010101010101) & ~dots & 0x8080808080808080; // its lowest set bit marks the first '.'
            var pointBits = BitOperations.TrailingZeroCount(dots) & ~7;       // the bit the point's byte starts at, 64 without one
            scale = 7 - (pointBits >> 3);                                     // -1 without one
            // "5." and ".5": the BCL reads them, but nothing writes them
            if (scale == 0 || pointBits == shift)
            {
                return false;
            }
            var point = dots & (0 - dots);                                    // 0x80 in the point's byte, 0 without one
            var hasPoint = (int)((dots | (0 - dots)) >> 63);
            var front = (point >> 7) - (ulong)hasPoint;                       // the bytes in front of the point, none without one
            var pointByte = point | (point - (point >> 7));
            word = ((word & front) << 8) | (word & ~front & ~pointByte) | (~(mask << (hasPoint << 3)) & AsciiZeros);
            scale &= ~(scale >> 31);

            // 8 digits or not at all: a second point, a sign in the middle, an exponent all fail here
            if (((word & 0xF0F0F0F0F0F0F0F0) | (((word + 0x0606060606060606) & 0xF0F0F0F0F0F0F0F0) >> 4)) != 0x3333333333333333)
            {
                return false;
            }
            word = ((word & 0x0F0F0F0F0F0F0F0F) * 2561) >> 8;                 // pairs of digits
            word = ((word & 0x00FF00FF00FF00FF) * 6553601) >> 16;             // fours
            mantissa = (uint)(((word & 0x0000FFFF0000FFFF) * 42949672960001) >> 32);
        }
        else
        {
            // 19 digits and a point: whatever is longer may not fit 64 bits
            if ((uint)(length - 1) >= 20)
            {
                return false;
            }

            mantissa = 0;
            var i = 0;
            for (; i < length; i++)
            {
                var digit = (uint)(Unsafe.Add(ref text, i) - '0');
                if (digit > 9)
                {
                    break;
                }
                mantissa = (mantissa * 10) + digit;
            }
            var whole = i;
            scale = 0;
            if (i < length)
            {
                if (Unsafe.Add(ref text, i) != (byte)'.')
                {
                    return false;
                }
                i++;
                scale = length - i;
                for (; i < length; i++)
                {
                    var digit = (uint)(Unsafe.Add(ref text, i) - '0');
                    if (digit > 9)
                    {
                        return false;
                    }
                    mantissa = (mantissa * 10) + digit;
                }
            }
            // 20 digits may have wrapped around; "5." and ".5" as above
            if (whole == 0 || whole + scale > 19 || (i != whole && scale == 0))
            {
                return false;
            }
        }

        // "-0": the sign a zero keeps differs between runtimes, so the BCL of this one decides
        if (negative && mantissa == 0)
        {
            return false;
        }
        value = new decimal((int)mantissa, (int)(mantissa >> 32), 0, negative, (byte)scale);
        return true;
    }

    // The 8 decimal digits of a value below 100,000,000 as 8 bytes of 0-9, the first digit in the lowest byte:
    // two halves of 4 digits, each split into 2 and 2, each of those into 1 and 1, all lanes in one multiplication per step.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong EightDigits(uint value)
    {
        var top = value / 10000;
        ulong lanes = top | ((ulong)(value - (top * 10000)) << 32);
        var hundreds = ((lanes * 5243) >> 19) & 0x0000007F0000007F;           // n / 100 for n < 10,000
        lanes = hundreds | ((lanes - (hundreds * 100)) << 16);
        var tens = ((lanes * 103) >> 10) & 0x000F000F000F000F;                // n / 10 for n < 100
        return tens | ((lanes - (tens * 10)) << 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void WriteLittleEndian(ref byte destination, ulong value)
    {
        Unsafe.WriteUnaligned(ref destination, BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong ReadLittleEndian(ref byte source)
    {
        var value = Unsafe.ReadUnaligned<ulong>(ref source);
        return BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value);
    }
}
