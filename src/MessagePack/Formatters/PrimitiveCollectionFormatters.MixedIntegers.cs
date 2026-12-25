#if NET9_0_OR_GREATER
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MessagePack.Formatters;

// AVX2 mixed-width fallback for int and uint. The signedness is constant at each call site.
internal static class MixedInt32Tokens
{
    // All 16 values are in 0..255, so both narrows are exact and the wire is a run of byte tokens.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int WriteBytes16(Vector256<int> a, Vector256<int> b, ref byte d)
    {
        var words = Vector256.Narrow(a, b);
        var bytes = Vector256.Narrow(words, words).GetLower().AsByte();
        return MixedByteTokens.Write16(ref d, bytes, bytes.ExtractMostSignificantBits(), MessagePackCode.UInt8);
    }

    // A lane holds three tokens even at their widest (15 bytes). The two lanes consume six
    // elements and write at most 31 bytes. Two calls start with 16 elements left in a region,
    // so both the second load (elements 6..13) and any scratch after the 12 tokens fit.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Write6(Vector256<int> v, ref byte d, bool unsigned)
    {
        v = Avx2.PermuteVar8x32(v, Vector256.Create(0, 1, 2, 3, 3, 4, 5, 6));
        var nonFix = unsigned ? Vector256.GreaterThan(v.AsUInt32(), Vector256.Create(127u))
            : Vector256.GreaterThan((v + Vector256.Create(32)).AsUInt32(), Vector256.Create(159u));
        var atLeast16 = unsigned ? Vector256.GreaterThan(v.AsUInt32(), Vector256.Create(255u))
            : Vector256.GreaterThan((v + Vector256.Create(128)).AsUInt32(), Vector256.Create(383u));
        var wide = unsigned ? Vector256.GreaterThan(v.AsUInt32(), Vector256.Create(65535u))
            : Vector256.GreaterThan((v + Vector256.Create(32768)).AsUInt32(), Vector256.Create(98303u));

        // Two bits per element: 00 fixint, 01 byte, 10 word, 11 dword. Each 128-bit lane's
        // first six mask bits select the layout for its three elements, independent of sign.
        var kinds = Avx2.Blend((nonFix ^ atLeast16 ^ wide).AsInt16(), atLeast16.AsInt16(), 0xaa);
        uint index = Avx2.PackSignedSaturate(kinds, kinds).ExtractMostSignificantBits();
        var lo = MixedMasks.Table[(int)(index & 63)];
        var hi = MixedMasks.Table[(int)((index >> 16) & 63)];

        // 0xcc or 0xd0 by sign, then add one per threshold crossed (true masks are -1).
        var code = unsigned ? Vector256.Create(0xcc) : Vector256.Create(0xcc) ^ ((v >> 31) & Vector256.Create(0x1c));
        var codes = code - atLeast16.AsInt32() - wide.AsInt32();
        var payload = Vector256.Create(lo, hi);
        var tags = payload ^ Vector256.Create((byte)0x80);
        var tokens = Avx2.Shuffle(v.AsByte(), payload) | Avx2.Shuffle(codes.AsByte(), tags);
        tokens.GetLower().StoreUnsafe(ref d);
        tokens.GetUpper().StoreUnsafe(ref d, lo.GetElement(15));
        return lo.GetElement(15) + hi.GetElement(15);
    }

    // Each selector's high bit zeros one shuffle and enables the other. Byte 15 is
    // outside every triple and doubles as its length. Only the mixed writer needs this KiB.
    [InlineArray(64)]
    struct MixedMasks
    {
        Vector128<byte> first;
        internal static readonly MixedMasks Table = Build();

        static MixedMasks Build()
        {
            MixedMasks table = default;
            Span<byte> mask = stackalloc byte[16];
            mask.Clear();
            for (int index = 0; index < 64; index++)
            {
                int offset = 0;
                for (int j = 0; j < 3; j++)
                {
                    int kind = (index >> (j * 2)) & 3;
                    if (kind != 0)
                    {
                        mask[offset++] = (byte)(0x80 | (j * 4)); // code from the low byte of dword j
                    }
                    int width = kind switch { 3 => 4, 2 => 2, _ => 1 };
                    for (int k = width - 1; k >= 0; k--)
                    {
                        mask[offset++] = (byte)((j * 4) + k);
                    }
                }
                mask[15] = (byte)offset;
                table[index] = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(mask));
            }
            return table;
        }
    }

    // The window contains at least 20 bytes. Each byte in positions 0..15 is a possible
    // token start. Describe it by length (bits 0..2), sign-extension shift (3..4), and
    // signedness (bit 7). Zero rejects everything else, including 64-bit tokens which
    // need the scalar reader's narrowing checks.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int TryRead4(ref byte w0, Vector128<byte> w, ref int dst, bool unsigned)
    {
        const byte Fix = 1 | 24 | 128;
        const byte U8 = 2 | 24, U16 = 3 | 16, U32 = 5;
        const byte I8 = U8 | 128, I16 = U16 | 128, I32 = U32 | 128;
        var table = Vector128.Create(U8, U16, U32, (byte)0, I8, I16, I32, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var delta = w - Vector128.Create(MessagePackCode.UInt8);
        // For uint let the scalar reader handle any signed encoding, including negative fixints.
        var descriptor = Ssse3.Shuffle(table, delta) & Vector128.LessThan(delta, Vector128.Create((byte)(unsigned ? 3 : 8)));
        var fix = unsigned ? Vector128.LessThanOrEqual(w, Vector128.Create((byte)127))
            : Vector128.LessThanOrEqual(w + Vector128.Create((byte)32), Vector128.Create((byte)159));
        descriptor |= fix & Vector128.Create(Fix);

        // next[p] = p + length at p. Composing this map with itself locates the end
        // of four tokens in two shuffles. At most 5 bytes per step, so every start
        // visited from byte zero is in 0..15. Only these four descriptors matter.
        var next = Vector128<byte>.Indices + (descriptor & Vector128.Create((byte)7));
        var next2 = Ssse3.Shuffle(next, next);
        var next3 = Ssse3.Shuffle(next, next2);
        var next4 = Ssse3.Shuffle(next2, next2);
        var starts = Sse2.UnpackLow(Sse2.UnpackLow(Vector128<byte>.Zero, next).AsUInt16(), Sse2.UnpackLow(next2, next3).AsUInt16()).AsByte();
        var kinds = Avx2.ConvertToVector128Int32(Ssse3.Shuffle(descriptor, starts).AsSByte());
        var ends = Ssse3.Shuffle(next, starts);

        // Gather the last four bytes before each end in reverse order. Negative
        // indices shuffle to zero and indices past byte 15 come from bytes 4..19.
        var repeated = Ssse3.Shuffle(ends, Vector128.Create(0, 0x01010101, 0x02020202, 0x03030303).AsByte());
        var positions = repeated - Vector128.Create(0x04030201).AsByte();
        var lo = Ssse3.Shuffle(w, positions);
        var hi = Ssse3.Shuffle(Vector128.LoadUnsafe(ref w0, 4), positions - Vector128.Create((byte)4));
        var bits = Sse41.BlendVariable(lo, hi, Vector128.GreaterThan(positions.AsSByte(), Vector128.Create((sbyte)15)).AsByte()).AsInt32();

        // Reject invalid codes before storing anything. For an int destination the top bit of a
        // uint32 is an overflow. In both cases the scalar reader reports the original error.
        var invalid = Vector128.Equals(kinds, Vector128<int>.Zero);
        if (!unsigned)
        {
            invalid |= Vector128.Equals(kinds, Vector128.Create((int)U32)) & bits;
        }
        if (invalid.ExtractMostSignificantBits() != 0)
        {
            return 0;
        }

        var shift = kinds.AsUInt32() & Vector128.Create(24u);
        var mask = Avx2.ShiftRightLogicalVariable(Vector128<uint>.AllBitsSet, shift).AsInt32();
        if (!unsigned)
        {
            bits = Avx2.ShiftRightArithmeticVariable(Avx2.ShiftLeftLogicalVariable(bits, shift), shift);
            mask |= kinds >> 31;
        }
        (bits & mask).StoreUnsafe(ref dst);
        return next4.ToScalar();
    }
}

// A minimal byte or sbyte token is the value byte, optionally preceded by a tag (0xcc or 0xd0).
// One bit per non-fixint selects a shuffle instead of branching on each unpredictable width.
// The masks are local to the codec. Each direction has one 4 KiB table shared by both types.
internal static class MixedByteTokens
{
    // Interleave a tag before every value, then keep only the tags selected by the mask.
    // Both 16-byte stores fit the existing 32-byte reservation for these 16 values. The second
    // starts at the first shuffle's actual end. Only the useful prefix is committed to the buffer.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Write16(ref byte destination, Vector128<byte> values, uint mask, byte tag)
    {
        var tags = Vector128.Create(tag);
        var lo = Ssse3.Shuffle(Sse2.UnpackLow(tags, values), Encode.Table[(byte)mask]);
        var hi = Ssse3.Shuffle(Sse2.UnpackHigh(tags, values), Encode.Table[(byte)(mask >> 8)]);
        lo.StoreUnsafe(ref destination);
        hi.StoreUnsafe(ref destination, (nuint)(8 + BitOperations.PopCount((byte)mask)));
        return 16 + BitOperations.PopCount(mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int TryRead(ref byte destination, ref int i, Vector128<byte> source, uint mask, byte tag)
    {
        uint tags = Vector128.ExtractMostSignificantBits(Vector128.Equals(source, Vector128.Create(tag)));
        if ((tags & 0x5555) == 0x5555) // eight two-byte tokens
        {
            Ssse3.Shuffle(source, Vector128.Create((byte)1, 3, 5, 7, 9, 11, 13, 15, 0, 0, 0, 0, 0, 0, 0, 0)).GetLower().StoreUnsafe(ref destination, (nuint)i);
            i += 8;
            return 16;
        }

        // Check every non-fixint at a token boundary before changing the output or the cursor.
        // Payload bytes are unrestricted, including the tag itself and non-minimal encodings.
        var plan = Decode.Table[(byte)mask];
        if ((plan[Decode.RequiredTags] & ~tags) != 0) return 0;

        // The plan produces 4..8 values. Two overlapping stores of the first and last four
        // touch exactly those values, even when a later error interrupts a populate operation.
        var data = Ssse3.Shuffle(source, plan).AsUInt32();
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, i), data[0]);
        i += plan[Decode.ValueCount];
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, i - 4), data[2]);
        return plan[Decode.ByteCount];
    }

    // Decode positive fixint/uint8 runs into either int or uint. The two overlapping
    // stores widen the first and last four values, touching exactly the decoded prefix.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int TryReadInt32(ref int destination, Vector128<byte> source, out int count)
    {
        uint tags = Vector128.Equals(source, Vector128.Create(MessagePackCode.UInt8)).ExtractMostSignificantBits();
        var plan = Decode.Table[(byte)source.ExtractMostSignificantBits()];
        count = plan[Decode.ValueCount];
        if ((plan[Decode.RequiredTags] & ~tags) != 0) return 0;

        var data = Ssse3.Shuffle(source, plan);
        Sse41.ConvertToVector128Int32(data).StoreUnsafe(ref destination);
        Sse41.ConvertToVector128Int32(Sse2.ShiftRightLogical128BitLane(data, 8)).StoreUnsafe(ref destination, (nuint)(count - 4));
        return plan[Decode.ByteCount];
    }

    static class Encode
    {
        public static readonly Vector128<byte>[] Table = Build();

        static Vector128<byte>[] Build()
        {
            var table = new Vector128<byte>[256];
            Span<byte> indices = stackalloc byte[16];
            indices.Clear();
            for (int mask = 0; mask < table.Length; mask++)
            {
                int n = 0;
                for (int j = 0; j < 8; j++)
                {
                    if ((mask & (1 << j)) != 0) indices[n++] = (byte)(2 * j);
                    indices[n++] = (byte)(2 * j + 1);
                }
                table[mask] = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(indices));
            }
            return table;
        }
    }

    static class Decode
    {
        // The shuffle uses bytes 0..3 and 8..11. Its unused suffix holds the plan's metadata.
        public const int RequiredTags = 12;
        public const int ValueCount = 13;
        public const int ByteCount = 14;

        public static readonly Vector128<byte>[] Table = Build();

        static Vector128<byte>[] Build()
        {
            var table = new Vector128<byte>[256];
            Span<byte> indices = stackalloc byte[16];
            indices.Clear();
            for (int mask = 0; mask < table.Length; mask++)
            {
                // Visit each token that starts in the first eight bytes. A tag at position 7
                // takes its payload from position 8, still within the caller's 16-byte window.
                int n = 0, p = 0, tags = 0;
                while (p < 8)
                {
                    if ((mask & (1 << p)) != 0)
                    {
                        tags |= 1 << p;
                        p++;
                    }
                    indices[n++] = (byte)p++;
                }
                indices.Slice(n - 4, 4).CopyTo(indices.Slice(8));
                indices[RequiredTags] = (byte)tags;
                indices[ValueCount] = (byte)n;
                indices[ByteCount] = (byte)p;
                table[mask] = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(indices));
            }
            return table;
        }
    }
}
#endif
