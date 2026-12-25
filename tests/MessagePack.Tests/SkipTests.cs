extern alias V3;
using System.Buffers;
using MessagePack;
using Xunit;
using Oracle = V3::MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

public class SkipTests
{
    // [marker, VALUE-TO-SKIP, marker] — Skip must land exactly on the trailing marker
    static byte[] Payload(object? value)
    {
        var seq = new object?[] { 111, value, 222 };
        return Oracle.Serialize(seq, V3::MessagePack.Resolvers.ContractlessStandardResolver.Options);
    }

    static readonly object?[][] Cases =
    [
        [42], [-5], [128], [-33], [70000], [-70000], [3.5], [1.5f], [true], [null],
        ["short"], [new string('あ', 100)], [new byte[] { 1, 2, 3 }], [new byte[300]],
        [new object?[] { 1, "two", new object?[] { 3, 4 }, null }],
        [new Dictionary<object, object> { ["a"] = 1, ["b"] = new object?[] { 1, 2 } }],
        [DateTime.UtcNow], // ext (timestamp)
        [new object?[0]], [new Dictionary<object, object>()],
    ];

    public static IEnumerable<object?[]> SkipCases() => Cases;

    [Theory]
    [MemberData(nameof(SkipCases))]
    public void Skip_LandsExactlyPastOneValue(object? value)
    {
        var bytes = Payload(value);

        // span buffer
        {
            var buffer = new SerializerFoundation.ReadOnlySpanReadBuffer(bytes);
            Assert.Equal(3, buffer.ReadArrayHeader());
            Assert.Equal(111, buffer.ReadInt32());
            buffer.Skip();
            Assert.Equal(222, buffer.ReadInt32());
            Assert.Equal(0, buffer.BytesRemaining);
        }

        // sequence buffer, adversarially chunked
        foreach (var chunkSize in (int[])[1, 3, 16])
        {
            var buffer = new SerializerFoundation.ReadOnlySequenceReadBuffer(Chunk(bytes, chunkSize));
            Assert.Equal(3, buffer.ReadArrayHeader());
            Assert.Equal(111, buffer.ReadInt32());
            buffer.Skip();
            Assert.Equal(222, buffer.ReadInt32());
            Assert.Equal(0, buffer.BytesRemaining);
        }
    }

    [Fact]
    public void Skip_DeeplyNested_NoStackGrowth()
    {
        // 100_000 nested single-element arrays: recursion would overflow, counting must not
        var bytes = new byte[100_000 + 1];
        bytes.AsSpan(0, 100_000).Fill(0x91); // fixarray(1)
        bytes[100_000] = 0x7f;               // innermost value
        var buffer = new SerializerFoundation.ReadOnlySpanReadBuffer(bytes);
        buffer.Skip();
        Assert.Equal(0, buffer.BytesRemaining);
    }

    [Fact]
    public void Skip_TruncatedAndAdversarial_Throws()
    {
        // truncated str payload
        var truncated = new byte[] { 0xa5, (byte)'a', (byte)'b' }; // fixstr(5) but 2 bytes
        Assert.Throws<MessagePackSerializationException>(() =>
        {
            var buffer = new SerializerFoundation.ReadOnlySpanReadBuffer(truncated);
            buffer.Skip();
        });

        // bin32 claiming ~2GB with 3 bytes of data must throw, not skip past the end
        var lying = new byte[] { 0xc6, 0x7f, 0xff, 0xff, 0xff, 1, 2, 3 };
        Assert.Throws<MessagePackSerializationException>(() =>
        {
            var buffer = new SerializerFoundation.ReadOnlySpanReadBuffer(lying);
            buffer.Skip();
        });

        // 0xc1 is never a valid code
        Assert.Throws<MessagePackSerializationException>(() =>
        {
            var buffer = new SerializerFoundation.ReadOnlySpanReadBuffer([0xc1]);
            buffer.Skip();
        });

        // empty buffer
        Assert.Throws<MessagePackSerializationException>(() =>
        {
            var buffer = new SerializerFoundation.ReadOnlySpanReadBuffer(ReadOnlySpan<byte>.Empty);
            buffer.Skip();
        });
    }

    [Fact]
    public void Skip_FixintRun_StopsAtOtherCodesAndAtTheDeclaredCount()
    {
        // Put the first non-fixint at every position in the scalar prefix and the 32-byte probe.
        for (var count = 1; count <= 65; count++)
        {
            var run = Enumerable.Range(0, count).Select(i => (byte)(i % 2 == 0 ? 0x7f : 0xe0)).ToArray();
            // The first run ends at a container, the second leads straight into more fixints from the next message.
            byte[] data = [0xdc, 0, (byte)(2 * count + 1), .. run, 0x81, 0xa1, 0xc1, 0xc0, .. run, .. run];
            CheckSkip(data, count);

            // Leave enough items after a short run to test dispatching the next code during lookahead.
            CheckSkip([0xdc, 0, (byte)(count + 65), .. run, 0x81, 0xa1, 0xc1, 0xc0, .. new byte[64], 0xc1], 1);
            byte[] invalid = [0xdc, 0, (byte)(count + 65), .. run, 0xc1, .. new byte[64]];
            CheckReservedCode(invalid, 3 + count);
        }
    }

    [Fact]
    public void Skip_SplitStringOrBinaryBody_StopsAtDeclaredLength()
    {
        foreach (var header in (byte[][])[[0xd9, 11], [0xda, 0, 11], [0xc4, 11], [0xc5, 0, 11]])
        {
            byte[] prefix = [0x92, 0xe0, .. header];
            byte[] value = [.. prefix, .. Enumerable.Repeat((byte)0xc1, 11)];
            byte[] pair = [.. value, .. value];
            var truncated = value[..^1];
            // The header fits in the first segment. Split at every point in the body.
            for (int chunk = prefix.Length; chunk < value.Length; chunk++)
            {
                Assert.Equal(value.Length, SkipSequence(pair, chunk));
                Assert.Throws<MessagePackSerializationException>(() => SkipSequence(truncated, chunk));
            }
        }
    }

    [Fact]
    public void Skip_NilAndBooleanRun_StopsAtReservedCodeAndDeclaredCount()
    {
        byte[] flags = [MessagePackCode.Nil, MessagePackCode.True, MessagePackCode.False];
        var run = Enumerable.Range(0, 65).Select(i => flags[i % flags.Length]).ToArray();
        byte[] data = [0xdc, 0, 65, .. run, .. run];
        CheckSkip(data, run.Length);

        // The reserved byte lies inside the nil-to-true range, including at the first lookahead.
        foreach (int index in (int[])[1, 31, 32, 64])
        {
            data[3 + index] = MessagePackCode.NeverUsed;
            CheckReservedCode(data, 3 + index);
            data[3 + index] = run[index];
        }
    }

    [Fact]
    public void Skip_FixedWidths_IgnoreBodiesAndLeaveAnIdenticalTrailer()
    {
        // Each body is made of reserved bytes: reading any of it as a code must fail.
        foreach (var (code, width) in ((byte, int)[])[
            (0xc0, 1), (0xc2, 1), (0xc3, 1), (0xca, 5), (0xcb, 9),
            (0xcc, 2), (0xcd, 3), (0xce, 5), (0xcf, 9), (0xd0, 2), (0xd1, 3), (0xd2, 5), (0xd3, 9),
            (0xd4, 3), (0xd5, 4), (0xd6, 6), (0xd7, 10), (0xd8, 18)])
        {
            // The first token leaves 32 outstanding. A bin interrupts a group of four,
            // then the original width resumes and continues past the array boundary.
            var bytes = new List<byte> { 0xdc, 0, 33 };
            for (var i = 0; i < 33 + 8; i++)
            {
                if (i == 11)
                {
                    bytes.AddRange([0xc4, 1, 0xc1]);
                    continue;
                }
                bytes.Add(code);
                bytes.AddRange(Enumerable.Repeat((byte)0xc1, width - 1));
            }
            CheckSkip(bytes.ToArray(), 8 * width);
        }
    }

    [Fact]
    public void Skip_MixedWidths_StopsAtTheDeclaredCountAcrossRunTransitions()
    {
        // Vary the position of the final run relative to the eight-value probe interval.
        // A reserved byte is valid inside a payload but must never be read as a tag.
        for (int tail = 1; tail <= 8; tail++)
        {
            var bytes = new List<byte> { 0xdc, 0, (byte)(80 + tail) };
            for (int i = 0; i < 24; i++)
            {
                bytes.AddRange([0xe0, 0xce, 0xc1, 0xc1, 0xc1, 0xc1]);
            }
            for (int i = 0; i < 16; i++) bytes.AddRange([0xcd, 0xc1, 0xc1]);
            for (int i = 0; i < 16 + tail; i++) bytes.AddRange([0xd0, 0xc1]);
            int end = bytes.Count;
            bytes.AddRange([0xd0, 0xc1, 0xc1]);

            var data = bytes.ToArray();
            CheckSkip(data, 3);
            var scanner = new MessagePackBoundaryScanner();
            var sequence = Chunk(data, 17);
            Assert.False(scanner.TryFindEnd(sequence.Slice(0, end - 1)));
            Assert.True(scanner.TryFindEnd(sequence));
            Assert.Equal(end, scanner.Consumed);
        }
    }

    [Fact]
    public void Skip_RejectsTruncationOrReservedCodeAfterACompletePrefix()
    {
        byte[] data = [
            0x96, 0xc4, 2, 0xc1, 0xc1, 0xd9, 1, 0x61,
            0xc5, 0, 1, 0xc1, 0xda, 0, 1, 0x62, 0xd6, 0xff, 0, 0, 0, 0,
            0xcb, 0, 0, 0, 0, 0, 0, 0, 0];
        for (var cut = 0; cut < data.Length; cut++)
        {
            Assert.Throws<MessagePackSerializationException>(() => SkipSpan(data[..cut]));
            Assert.Throws<MessagePackSerializationException>(() => SkipSequence(data[..cut], 3));
        }

        var last = data.Length - 9;
        data[last] = 0xc1;
        CheckReservedCode(data, last);

        static void SkipSpan(byte[] bytes)
        {
            var b = new SerializerFoundation.ReadOnlySpanReadBuffer(bytes);
            b.Skip();
        }
    }

    static void CheckReservedCode(byte[] data, int offset)
    {
        var buffer = new SerializerFoundation.ReadOnlySpanReadBuffer(data);
        try
        {
            buffer.Skip();
            Assert.Fail("Expected the reserved code to be rejected");
        }
        catch (MessagePackSerializationException)
        {
            Assert.Equal(offset, buffer.BytesConsumed);
        }
    }

    static void CheckSkip(byte[] bytes, int trailingBytes)
    {
        var span = new SerializerFoundation.ReadOnlySpanReadBuffer(bytes);
        span.Skip();
        Assert.Equal(trailingBytes, span.BytesRemaining);
        foreach (var chunk in (int[])[1, 17, 37, 101])
        {
            Assert.Equal(trailingBytes, SkipSequence(bytes, chunk));
        }
    }

    static long SkipSequence(byte[] bytes, int chunk)
    {
        var sequence = new SerializerFoundation.ReadOnlySequenceReadBuffer(Chunk(bytes, chunk));
        try
        {
            sequence.Skip();
            return sequence.BytesRemaining;
        }
        finally { sequence.Dispose(); }
    }

    sealed class Chunked : ReadOnlySequenceSegment<byte>
    {
        public Chunked(ReadOnlyMemory<byte> memory) => Memory = memory;
        public Chunked Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Chunked(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    static ReadOnlySequence<byte> Chunk(byte[] bytes, int chunkSize)
    {
        var first = new Chunked(bytes.AsMemory(0, Math.Min(chunkSize, bytes.Length)));
        var last = first;
        for (int i = chunkSize; i < bytes.Length; i += chunkSize)
        {
            last = last.Append(bytes.AsMemory(i, Math.Min(chunkSize, bytes.Length - i)));
        }
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }
}
