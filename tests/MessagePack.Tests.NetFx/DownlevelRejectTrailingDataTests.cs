using System.Buffers;
using MessagePack;

namespace MessagePack.Tests.NetFx;

// MessagePackSerializerOptions.RejectTrailingData on the netstandard2.0 assets: the serializer finds the end of an
// envelope with the Compatible read buffers there (a pinned view of the span, memory windows of the sequence), which
// only this project runs. The behaviour itself is pinned in MessagePack.Tests (RejectTrailingDataTests).
public class DownlevelRejectTrailingDataTests
{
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

    static ReadOnlySequence<byte> Split(byte[] bytes)
    {
        var first = new Segment(bytes.AsMemory(0, bytes.Length / 2), null);
        var last = new Segment(bytes.AsMemory(bytes.Length / 2), first);
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    static byte[] Append(byte[] bytes, byte extra)
    {
        var result = new byte[bytes.Length + 1];
        bytes.CopyTo(result, 0);
        result[bytes.Length] = extra;
        return result;
    }

    static void AssertOneMessageOnly(MessagePackSerializerOptions lenient)
    {
        var strict = lenient with { RejectTrailingData = true };
        var text = new string('a', 4000);
        var one = MessagePackSerializer.Serialize(text, lenient);
        var stray = Append(one, 0x02);

        Assert.Equal(text, MessagePackSerializer.Deserialize<string>(one, strict));
        Assert.Equal(text, MessagePackSerializer.Deserialize<string>(Split(one), strict));
        Assert.Equal(text, MessagePackSerializer.Deserialize(typeof(string), one, strict));

        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<string>(stray, strict));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<string>(Split(stray), strict));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize(typeof(string), stray, strict));
    }

    [Fact]
    public void WithoutAProcessor()
    {
        AssertOneMessageOnly(MessagePackSerializerOptions.Default);
    }

    [Fact]
    public void UnderEachProcessor()
    {
        AssertOneMessageOnly(MessagePackSerializerOptions.Default.WithFraming());
        AssertOneMessageOnly(MessagePackSerializerOptions.Default.WithLz4Block());
        AssertOneMessageOnly(MessagePackSerializerOptions.Default.WithLz4BlockArray());
        AssertOneMessageOnly(MessagePackSerializerOptions.Default.WithLz4Frame());
        AssertOneMessageOnly(MessagePackSerializerOptions.Default.WithZstandardFrame());
    }

    [Fact]
    public void SecondValueInsideAnEnvelope()
    {
        // a framing envelope (one ext32 whose payload is the message) around two values, built by hand: the header of
        // a real frame with its length changed
        var lenient = MessagePackSerializerOptions.Default.WithFraming();
        var strict = lenient with { RejectTrailingData = true };
        var frame = MessagePackSerializer.Serialize(1, lenient);
        Assert.Equal(7, frame.Length); // c9, four length bytes, the type code, the value
        var two = Append(frame, 0x02);
        two[4] = 2;

        Assert.Equal(1, MessagePackSerializer.Deserialize<int>(two, lenient));
        var exception = Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<int>(two, strict));
        Assert.Contains("1 more byte", exception.Message);
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<int>(Split(two), strict));
    }
}
