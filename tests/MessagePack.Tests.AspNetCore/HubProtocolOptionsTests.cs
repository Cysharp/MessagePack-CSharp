using System.Buffers;
using MessagePack;
using MessagePack.SignalR;
using SerializerFoundation;

namespace MessagePack.Tests.AspNetCore;

public class HubProtocolOptionsTests
{
    [Fact]
    public void MessageProcessorOptions_AreRejectedAtConstruction()
    {
        // an argument is one MessagePack value among the envelope's own, so a processor whose output is a container
        // of its own (an LZ4 or Zstandard frame) cannot apply; the protocol says so up front instead of failing on
        // the first invocation
        var resolver = new MessagePackFormatterResolver([MessagePackFormatterFactory.Default]);
        MessagePackSerializerOptions[] refused =
        [
            new MessagePackSerializerOptions(resolver) { MessageProcessor = new StubProcessor(definesMessageBoundaries: true) },
            new MessagePackSerializerOptions(resolver).WithLz4Frame(),
        ];
        foreach (var options in refused)
        {
            var exception = Assert.Throws<ArgumentException>(() => new MessagePackHubProtocol(options));
            Assert.Contains("MessageProcessor", exception.Message);
            Assert.Contains(options.MessageProcessor!.GetType().Name, exception.Message);
            Assert.Equal("serializerOptions", exception.ParamName);

            exception = Assert.Throws<ArgumentException>(() => new MessagePackHubProtocol(Microsoft.Extensions.Options.Options.Create(new MessagePackHubProtocolOptions { SerializerOptions = options })));
            Assert.Equal("options", exception.ParamName);
        }
    }

    [Fact]
    public void MessageProcessorOptions_WhoseEnvelopeIsAValue_AreAccepted()
    {
        // the v3 block envelopes are MessagePack values (ext 99, an array that starts with ext 98), and so is the
        // output of any processor that leaves the message boundaries to MessagePack
        var resolver = new MessagePackFormatterResolver([MessagePackFormatterFactory.Default]);
        MessagePackSerializerOptions[] accepted =
        [
            new MessagePackSerializerOptions(resolver).WithLz4Block(),
            new MessagePackSerializerOptions(resolver).WithLz4BlockArray(),
            new MessagePackSerializerOptions(resolver) { MessageProcessor = new StubProcessor(definesMessageBoundaries: false) },
        ];
        foreach (var options in accepted)
        {
            Assert.Equal("messagepack", new MessagePackHubProtocol(options).Name);
            Assert.Equal("messagepack", new MessagePackHubProtocol(Microsoft.Extensions.Options.Options.Create(new MessagePackHubProtocolOptions { SerializerOptions = options })).Name);
        }
    }

    [Fact]
    public void PlainOptions_AreAccepted()
    {
        var options = new MessagePackSerializerOptions(new MessagePackFormatterResolver([MessagePackFormatterFactory.Default]));
        var protocol = new MessagePackHubProtocol(options);
        Assert.Equal("messagepack", protocol.Name);
    }

    sealed class StubProcessor(bool definesMessageBoundaries) : MessagePackMessageProcessor
    {
        public override bool DefinesMessageBoundaries => definesMessageBoundaries;

        public override bool TryEncode(ref BufferSegments message, IBufferWriter<byte> output) => throw new NotSupportedException();

        public override bool TryEncode<TWriteBuffer>(ref BufferSegments message, ref TWriteBuffer output) => throw new NotSupportedException();

        public override bool TryDecode(ReadOnlySpan<byte> source, out DecodedMessage message) => throw new NotSupportedException();

        public override bool TryDecode(in ReadOnlySequence<byte> source, out DecodedMessage message) => throw new NotSupportedException();
    }
}
