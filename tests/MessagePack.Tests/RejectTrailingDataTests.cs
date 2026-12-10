using System.Buffers;
using System.IO.Pipelines;
using MessagePack;
using SerializerFoundation;
using Xunit;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

// The whole-message entries read the first value and leave what follows unread (v3 did the same, and the Stream and
// PipeReader entries are built on it). A consumer that receives one complete message per buffer has to refuse anything
// more, and with a message processor it could not ask: the entries that report a position reject such options.
// MessagePackSerializerOptions.RejectTrailingData turns the leftover into an error, at both levels of an envelope.
// Issue 2338.
public partial class RejectTrailingDataTests
{
    static readonly MessagePackSerializerOptions Strict = MessagePackSerializerOptions.Default with { RejectTrailingData = true };

    sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, Segment? previous)
        {
            Memory = memory;
            if (previous is not null)
            {
                RunningIndex = previous.RunningIndex + previous.Memory.Length;
                previous.Next = this;
            }
        }
    }

    static ReadOnlySequence<byte> Split(byte[] bytes, int at)
    {
        var first = new Segment(bytes.AsMemory(0, at), null);
        var last = new Segment(bytes.AsMemory(at), first);
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    // every whole-input entry, by name
    static IEnumerable<(string Entry, Func<byte[], MessagePackSerializerOptions, object?> Read)> Entries<T>() =>
    [
        ("span", static (bytes, options) => V4.Deserialize<T>(bytes, options)),
        ("span, into an existing value", static (bytes, options) =>
        {
            T value = default!;
            V4.Deserialize(bytes.AsSpan(), ref value, options);
            return value;
        }),
        ("sequence of one segment", static (bytes, options) => V4.Deserialize<T>(new ReadOnlySequence<byte>(bytes), options)),
        ("sequence of two segments", static (bytes, options) => V4.Deserialize<T>(Split(bytes, bytes.Length / 2), options)),
        ("sequence, into an existing value", static (bytes, options) =>
        {
            T value = default!;
            V4.Deserialize(Split(bytes, bytes.Length / 2), ref value, options);
            return value;
        }),
        ("Type, span", static (bytes, options) => V4.Deserialize(typeof(T), bytes, options)),
        ("Type, sequence", static (bytes, options) => V4.Deserialize(typeof(T), Split(bytes, bytes.Length / 2), options)),
    ];

    [Fact]
    public void TheDefault_ReadsTheFirstValue_AndLeavesTheRest()
    {
        // the code of the issue
        var body = new ReadOnlySequence<byte>(new byte[] { 1, 2 });
        Assert.Equal(1, V4.Deserialize<int>(body, MessagePackSerializerOptions.DefaultAot));
        Assert.False(MessagePackSerializerOptions.Default.RejectTrailingData);

        foreach (var (entry, read) in Entries<int>())
        {
            Assert.True(1.Equals(read([1, 2], MessagePackSerializerOptions.Default)), entry);
        }
    }

    [Fact]
    public void WithoutAProcessor_ASecondValue_IsRejected_ByEveryWholeInputEntry()
    {
        foreach (var (entry, read) in Entries<int>())
        {
            Assert.True(1.Equals(read([1], Strict)), entry);
            var exception = Assert.Throws<MessagePackSerializationException>(() => read([1, 2], Strict));
            Assert.Contains("1 more byte", exception.Message);
        }

        // a larger value, so that the two-segment split falls inside it
        var text = new string('a', 100);
        byte[] one = V4.Serialize(text);
        byte[] two = [.. one, .. V4.Serialize(7)];
        foreach (var (entry, read) in Entries<string>())
        {
            Assert.True(text.Equals(read(one, Strict)), entry);
            Assert.Throws<MessagePackSerializationException>(() => read(two, Strict));
        }
    }

    // a formatter that writes two values: the only way to get a second value inside an envelope through the public API
    [MessagePackFormatter(typeof(TwoValuesFormatter<,>))]
    public readonly struct TwoValues
    {
    }

    public sealed partial class TwoValuesFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, TwoValues>
    {
        public void Initialize(MessagePackFormatterResolver resolver)
        {
        }

        public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, TwoValues value)
        {
#pragma warning disable MsgPack104 // the tokens are the point here, not a string as a formatter chain would write it
            buffer.WriteString(new string('a', 4000));
#pragma warning restore MsgPack104
            buffer.WriteInt32(2);
        }

        public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref TwoValues value)
        {
            buffer.Skip();
            buffer.Skip();
        }
    }

    public static IEnumerable<object[]> Processors() =>
    [
        ["framing", MessagePackSerializerOptions.Default.WithFraming()],
        ["LZ4 block", MessagePackSerializerOptions.Default.WithLz4Block()],
        ["LZ4 block array", MessagePackSerializerOptions.Default.WithLz4BlockArray()],
        ["LZ4 frame", MessagePackSerializerOptions.Default.WithLz4Frame()],
        ["Zstandard frame", MessagePackSerializerOptions.Default.WithZstandardFrame()],
        ["a processor of the application", MessagePackSerializerOptions.Default with { MessageProcessor = new BinEnvelopeProcessor() }],
    ];

    [Theory]
    [MemberData(nameof(Processors))]
    public void UnderAProcessor_BothLevelsAreChecked(string processor, MessagePackSerializerOptions lenient)
    {
        _ = processor;
        var strict = lenient with { RejectTrailingData = true };
        var text = new string('a', 4000); // large enough for the compressing processors to wrap it

        byte[] one = V4.Serialize(text, lenient);
        byte[] strayAfterTheEnvelope = [.. one, 0x02];
        byte[] twoValuesInside = V4.Serialize(default(TwoValues), lenient);

        foreach (var (entry, read) in Entries<string>())
        {
            // exactly one value in one envelope
            Assert.True(text.Equals(read(one, strict)), entry);

            // something after the envelope
            var after = Assert.Throws<MessagePackSerializationException>(() => read(strayAfterTheEnvelope, strict));
            Assert.True(after.Message.Contains("1 more byte", StringComparison.Ordinal), $"{entry}: {after.Message}");

            // a second value inside the envelope, which the default reads past
            Assert.True(text.Equals(read(twoValuesInside, lenient)), entry);
            var inside = Assert.Throws<MessagePackSerializationException>(() => read(twoValuesInside, strict));
            Assert.True(inside.Message.Contains("1 more byte", StringComparison.Ordinal), $"{entry}: {inside.Message}");
        }
    }

    [Theory]
    [MemberData(nameof(Processors))]
    public void UnderAProcessor_AMessageWithoutEnvelope_IsCheckedLikeAnyOther(string processor, MessagePackSerializerOptions lenient)
    {
        // a processor may pass a message through as it is (below a compression threshold); the frame processors never do
        var strict = lenient with { RejectTrailingData = true };
        byte[] one = V4.Serialize(5, lenient);
        if (processor is "LZ4 frame" or "Zstandard frame" or "framing" or "a processor of the application")
        {
            return; // these wrap every message
        }
        Assert.Equal(new byte[] { 5 }, one);
        foreach (var (entry, read) in Entries<int>())
        {
            Assert.True(5.Equals(read(one, strict)), entry);
            Assert.Throws<MessagePackSerializationException>(() => read([5, 2], strict));
        }
    }

    [Theory]
    [MemberData(nameof(Processors))]
    public void UnderAProcessor_AnIncompleteMessage_IsStillAnError(string processor, MessagePackSerializerOptions lenient)
    {
        // "exactly one message" has a lower bound too: an envelope cut short is refused, by the processor's own decode
        // where the boundary search only says that more bytes are needed
        _ = processor;
        var strict = lenient with { RejectTrailingData = true };
        byte[] one = V4.Serialize(new string('a', 4000), lenient);
        foreach (var cut in new[] { 1, 2, 5, one.Length / 2 })
        {
            var truncated = one[..^cut];
            foreach (var (entry, read) in Entries<string>())
            {
                var exception = Record.Exception(() => read(truncated, strict));
                Assert.True(exception is MessagePackSerializationException, $"{entry}, {cut} bytes cut: {exception?.GetType().Name ?? "no exception"}: {exception?.Message}");
            }
        }
    }

    [Fact]
    public async Task EntriesThatReadOneValueAndLeaveTheRest_AreUnaffected()
    {
        byte[] two = [1, 2];

        // a seekable stream gets the second value handed back
        var stream = new MemoryStream(two);
        Assert.Equal(1, V4.Deserialize<int>(stream, Strict));
        Assert.Equal(1, stream.Position);
        Assert.Equal(2, V4.Deserialize<int>(stream, Strict));

        // message streams are several values by definition
        var read = new List<int>();
        await foreach (var value in V4.DeserializeMessagesAsync<int>(PipeReader.Create(new ReadOnlySequence<byte>(two)), Strict))
        {
            read.Add(value);
        }
        Assert.Equal([1, 2], read);

        // the reader keeps its position for the caller
        using var reader = new MessagePackReader(two);
        Assert.Equal(1, reader.Deserialize<int>(Strict));
        Assert.False(reader.End);
        Assert.Equal(2, reader.Deserialize<int>(Strict));
        Assert.True(reader.End);
    }

    [Theory]
    [MemberData(nameof(Processors))]
    public async Task UnderAProcessor_TheStreamAndPipeEntries_AreUnaffectedToo(string processor, MessagePackSerializerOptions lenient)
    {
        // 4.1.0: the PipeReader entries (and the async Stream entries built on them) passed the message they had
        // located through the whole-input entry, so the option reached inside the envelope there and nowhere else:
        // the same data was a value through the sync Stream entry and an exception through the async ones.
        var strict = lenient with { RejectTrailingData = true };
        var text = new string('a', 4000);
        byte[] twoValuesInside = V4.Serialize(default(TwoValues), lenient);
        byte[] oneMessage = V4.Serialize(text, lenient);
        byte[] twoMessages = [.. oneMessage, .. oneMessage];

        static PipeReader Pipe(byte[] bytes) => PipeReader.Create(new ReadOnlySequence<byte>(bytes));

        // a second value inside the envelope: every streaming entry reads the first, as without the option
        Assert.True(text == V4.Deserialize<string>(new MemoryStream(twoValuesInside), strict), $"{processor}: Stream");
        Assert.True(text == (string?)V4.Deserialize(typeof(string), new MemoryStream(twoValuesInside), strict), $"{processor}: Stream by Type");
        Assert.True(text == await V4.DeserializeAsync<string>(new MemoryStream(twoValuesInside), strict), $"{processor}: async Stream");
        Assert.True(text == (string?)await V4.DeserializeAsync(typeof(string), new MemoryStream(twoValuesInside), strict), $"{processor}: async Stream by Type");
        Assert.True(text == await V4.DeserializeAsync<string>(Pipe(twoValuesInside), strict), $"{processor}: PipeReader");
        Assert.True(text == (string?)await V4.DeserializeAsync(typeof(string), Pipe(twoValuesInside), strict), $"{processor}: PipeReader by Type");
        var messages = new List<string>();
        await foreach (var value in V4.DeserializeMessagesAsync<string>(Pipe(twoValuesInside), strict))
        {
            messages.Add(value);
        }
        Assert.True(messages.Count == 1 && messages[0] == text, $"{processor}: DeserializeMessagesAsync over a PipeReader");
        messages.Clear();
        await foreach (var value in V4.DeserializeMessagesAsync<string>(new MemoryStream(twoValuesInside), strict))
        {
            messages.Add(value);
        }
        Assert.True(messages.Count == 1 && messages[0] == text, $"{processor}: DeserializeMessagesAsync over a Stream");

        // the entries that are given the whole input still refuse it
        Assert.Throws<MessagePackSerializationException>(() => V4.Deserialize<string>(twoValuesInside, strict));
        Assert.Throws<MessagePackSerializationException>(() => V4.Deserialize<string>(new ReadOnlySequence<byte>(twoValuesInside), strict));

        // messages back to back: one buffer is two messages (refused), a pipe is read message by message
        Assert.Throws<MessagePackSerializationException>(() => V4.Deserialize<string>(twoMessages, strict));
        var pipe = Pipe(twoMessages);
        Assert.True(text == await V4.DeserializeAsync<string>(pipe, strict), $"{processor}: first of two");
        Assert.True(text == await V4.DeserializeAsync<string>(pipe, strict), $"{processor}: second of two");
        messages.Clear();
        await foreach (var value in V4.DeserializeMessagesAsync<string>(Pipe(twoMessages), strict))
        {
            messages.Add(value);
        }
        Assert.True(messages.Count == 2 && messages[1] == text, $"{processor}: two messages enumerated");
    }

    // an envelope this library knows nothing about: the message as the payload of one bin token. A processor whose
    // envelope is a MessagePack value needs no code of its own for the check
    sealed class BinEnvelopeProcessor : MessagePackMessageProcessor
    {
        public override bool TryEncode(ref BufferSegments message, IBufferWriter<byte> output)
        {
            var length = checked((int)message.Length);
            var header = output.GetSpan(5);
            header[0] = 0xc6; // bin32
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.Slice(1), length);
            output.Advance(5);
            while (message.TryGetNext(out var segment))
            {
                output.Write(segment);
            }
            return true;
        }

#if NET9_0_OR_GREATER
        public override bool TryEncode<TWriteBuffer>(ref BufferSegments message, ref TWriteBuffer output)
        {
            var length = checked((int)message.Length);
            var header = output.GetSpan(5);
            header[0] = 0xc6;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.Slice(1), length);
            output.Advance(5);
            while (message.TryGetNext(out var segment))
            {
                segment.CopyTo(output.GetSpan(segment.Length));
                output.Advance(segment.Length);
            }
            return true;
        }
#endif

        public override bool TryDecode(ReadOnlySpan<byte> source, out DecodedMessage message)
        {
            if (source.Length < 5 || source[0] != 0xc6)
            {
                message = default;
                return false;
            }
            var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(source.Slice(1));
            if (length < 0 || length > source.Length - 5)
            {
                throw new MessagePackSerializationException("truncated bin envelope");
            }
            message = new DecodedMessage(5, length);
            return true;
        }

        public override bool TryDecode(in ReadOnlySequence<byte> source, out DecodedMessage message)
        {
            if (source.IsSingleSegment)
            {
                return TryDecode(source.FirstSpan, out message);
            }
            var flat = source.ToArray();
            if (!TryDecode(flat, out var slice))
            {
                message = default;
                return false;
            }
            slice.TryGetValue(out DecodedMessage.SourceSlice where);
            message = new DecodedMessage(new ReadOnlySequence<byte>(flat, where.Offset, where.Length));
            return true;
        }
    }
}
