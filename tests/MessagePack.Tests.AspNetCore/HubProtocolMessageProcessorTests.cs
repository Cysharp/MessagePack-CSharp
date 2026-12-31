extern alias V3;
using System.Buffers;
using System.Buffers.Binary;
using MessagePack.SignalR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SerializerFoundation;
using V3Compression = V3::MessagePack.MessagePackCompression;
using V3Options = V3::MessagePack.MessagePackSerializerOptions;
using V3Reader = V3::MessagePack.MessagePackReader;
using V3Resolvers = V3::MessagePack.Resolvers;
using V3Serializer = V3::MessagePack.MessagePackSerializer;
using V3Writer = V3::MessagePack.MessagePackWriter;

namespace MessagePack.Tests.AspNetCore;

// Issue 2399. The official protocol on MessagePack-CSharp v2 and v3 calls the serializer once per argument, stream item
// and completion result, and that serializer applied the options' LZ4 compression per call: each value of 64 bytes or
// more is its own ext 99 (Lz4Block) or array-with-ext-98 (Lz4BlockArray), smaller values are bare. The v4 protocol
// applies the options' MessageProcessor the same way, so it talks to those peers.
public class HubProtocolMessageProcessorTests
{
    static readonly MessagePackSerializerOptions HubDefaults = MessagePackHubProtocolOptions.CreateDefaultSerializerOptions();
    static readonly MessagePackHubProtocol Plain = new(HubDefaults);
    static readonly MessagePackHubProtocol Block = new(HubDefaults.WithLz4Block());
    static readonly MessagePackHubProtocol BlockArray = new(HubDefaults.WithLz4BlockArray());

    public static TheoryData<string> Envelopes => ["Lz4Block", "Lz4BlockArray"];

    static MessagePackHubProtocol Protocol(string envelope) => envelope == "Lz4Block" ? Block : BlockArray;

    const string Small = "below the threshold";
    static readonly string Large = string.Concat(Enumerable.Repeat("compressible hub argument ", 80)); // 2080 bytes

    static Person LargePerson() => new() { Name = "Alice", Age = 30, Tags = Enumerable.Repeat("administrator", 40).ToArray() };

    static PlainDto[] Dtos() => Enumerable.Range(0, 40).Select(i => new PlainDto { Id = i, Level = Level.High }).ToArray();

    // more than one segment of the staging buffer, so Lz4BlockArray writes more than one block
    static int[] Huge()
    {
        var data = new int[100_000];
        for (var i = 0; i < data.Length; i++) data[i] = i % 100;
        return data;
    }

    static HubMessage[] Messages() =>
    [
        new InvocationMessage("1", "Send", [Small, Large, 42, null, LargePerson(), Dtos(), Huge()], ["s1", "s2"]),
        new InvocationMessage("Send", [Large]),
        new InvocationMessage("Send", [Small, 1, true]),
        new StreamInvocationMessage("2", "Stream", [Large, Small, LargePerson()]),
        new StreamItemMessage("3", Large),
        new StreamItemMessage("3", Small),
        new StreamItemMessage("3", LargePerson()),
        new StreamItemMessage("3", null),
        CompletionMessage.WithResult("4", Large),
        CompletionMessage.WithResult("4", Huge()),
        CompletionMessage.WithResult("4", 42),
        CompletionMessage.WithResult("4", null),
        CompletionMessage.WithError("4", "failed"),
        CompletionMessage.Empty("4"),
    ];

    [Theory]
    [MemberData(nameof(Envelopes))]
    public void ArgumentsItemsAndResults_RoundTrip(string envelope)
    {
        var protocol = Protocol(envelope);
        foreach (var message in Messages())
        {
            var framed = protocol.GetMessageBytes(message).ToArray();
            var writer = new ArrayBufferWriter<byte>();
            protocol.WriteMessage(message, writer);
            Assert.Equal(framed, writer.WrittenSpan.ToArray());

            // as one segment, and in pieces small enough that every envelope header straddles two
            AssertSameMessage(message, Parse(protocol, new ReadOnlySequence<byte>(framed), new Binder(message)));
            AssertSameMessage(message, Parse(protocol, Segmented(framed, 7), new Binder(message)));
            // the two v3 envelopes read each other
            AssertSameMessage(message, Parse(protocol == Block ? BlockArray : Block, new ReadOnlySequence<byte>(framed), new Binder(message)));
        }
    }

    [Theory]
    [MemberData(nameof(Envelopes))]
    public void LargeValues_AreCompressedOneByOne(string envelope)
    {
        var protocol = Protocol(envelope);
        var large = new InvocationMessage("Send", [Large, Small, Large]);
        var compressed = protocol.GetMessageBytes(large).ToArray();
        var plain = Plain.GetMessageBytes(large).ToArray();
        Assert.True(compressed.Length < plain.Length / 4, $"{compressed.Length} of {plain.Length} bytes");

        // each large argument is an envelope of its own, with the bare small one between them: what a peer on the
        // official protocol steps over as three values
        var payload = Unframe(compressed);
        var reader = new V3Reader(payload);
        Assert.Equal(6, reader.ReadArrayHeader());
        Assert.Equal(1, reader.ReadInt32());
        Assert.Equal(0, reader.ReadMapHeader());
        Assert.True(reader.TryReadNil());
        Assert.Equal("Send", reader.ReadString());
        Assert.Equal(3, reader.ReadArrayHeader());
        AssertEnvelope(ref reader, envelope);
        Assert.Equal(Small, reader.ReadString());
        AssertEnvelope(ref reader, envelope);
        Assert.Equal(0, reader.ReadArrayHeader());
        Assert.True(reader.End);

        static void AssertEnvelope(ref V3Reader reader, string envelope)
        {
            var declared = Large.Length + 3; // the str16 the argument is
            if (envelope == "Lz4Block")
            {
                // ext 99 { int32 uncompressed length, lz4 }
                var header = reader.ReadExtensionFormatHeader();
                Assert.Equal(99, header.TypeCode);
                var body = new V3Reader(reader.ReadRaw(header.Length));
                Assert.Equal(declared, body.ReadInt32());
            }
            else
            {
                // [ext 98 { int32 uncompressed length per block }, bin lz4 per block]
                var blocks = reader.ReadArrayHeader() - 1;
                Assert.True(blocks >= 1);
                var header = reader.ReadExtensionFormatHeader();
                Assert.Equal(98, header.TypeCode);
                var sizes = new V3Reader(reader.ReadRaw(header.Length));
                var total = 0;
                for (var i = 0; i < blocks; i++)
                {
                    total += sizes.ReadInt32();
                    reader.ReadBytes();
                }
                Assert.Equal(declared, total);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Envelopes))]
    public void ValuesBelowTheThreshold_AreWrittenBare(string envelope)
    {
        var protocol = Protocol(envelope);

        // nothing to compress: the message is byte for byte the one a protocol without a processor writes
        foreach (var message in new HubMessage[]
        {
            new InvocationMessage("1", "Send", [Small, 42, null, true, new Person { Name = "Bob", Age = 4, Tags = [] }], ["s1"]),
            new StreamItemMessage("3", Small),
            CompletionMessage.WithResult("4", Small),
        })
        {
            Assert.Equal(Plain.GetMessageBytes(message).ToArray(), protocol.GetMessageBytes(message).ToArray());
        }

        // the threshold is 64 bytes of serialized value: a str8 of 61 characters is 63, of 62 characters 64
        var below = new StreamItemMessage("3", new string('x', 61));
        Assert.Equal(Plain.GetMessageBytes(below).ToArray(), protocol.GetMessageBytes(below).ToArray());

        var at = new StreamItemMessage("3", new string('x', 62));
        var plain = Plain.GetMessageBytes(at).ToArray();
        var enveloped = protocol.GetMessageBytes(at).ToArray();
        var item = plain.AsSpan().IndexOf(new byte[] { 0xd9, 62 }); // the item's str8 header
        Assert.True(item > 0);
        Assert.Equal(plain.AsSpan(1, item - 1).ToArray(), enveloped.AsSpan(1, item - 1).ToArray()); // same up to the item, past the length prefix
        if (envelope == "Lz4Block")
        {
            Assert.Equal(0xc7, enveloped[item]); // ext8
            Assert.Equal(99, enveloped[item + 2]);
        }
        else
        {
            Assert.Equal(0x92, enveloped[item]); // [sizes, block]
            Assert.Equal(0xc7, enveloped[item + 1]); // ext8
            Assert.Equal(98, enveloped[item + 3]);
        }
        AssertSameMessage(at, Parse(protocol, new ReadOnlySequence<byte>(enveloped), new Binder(at)));
    }

    [Theory]
    [MemberData(nameof(Envelopes))]
    public void ReaderWithAProcessor_ReadsWhatAProtocolWithoutOneWrote(string envelope)
    {
        // v3 read a value without an envelope as it is whether compression was on or not, so one side could turn
        // compression on before the other
        foreach (var message in Messages())
        {
            var framed = Plain.GetMessageBytes(message).ToArray();
            AssertSameMessage(message, Parse(Protocol(envelope), new ReadOnlySequence<byte>(framed), new Binder(message)));
            AssertSameMessage(message, Parse(Protocol(envelope), Segmented(framed, 7), new Binder(message)));
        }
    }

    // ---- against the real v3 runtime, used the way the official protocol uses it ----

    public static TheoryData<string, string> EnvelopePairs => new()
    {
        { "Lz4Block", "Lz4Block" },
        { "Lz4Block", "Lz4BlockArray" },
        { "Lz4BlockArray", "Lz4Block" },
        { "Lz4BlockArray", "Lz4BlockArray" },
    };

    // the official protocol's resolver (enum names, then contractless) with the application's compression
    static V3Options OracleOptions(string envelope) => V3Options.Standard
        .WithResolver(V3Resolvers.CompositeResolver.Create(V3Resolvers.DynamicEnumAsStringResolver.Instance, V3Resolvers.ContractlessStandardResolver.Instance))
        .WithCompression(envelope == "Lz4Block" ? V3Compression.Lz4Block : V3Compression.Lz4BlockArray);

    static object?[] OracleArguments() => [Large, Small, 7, null, Dtos(), Huge(), new PlainDto { Id = 1, Level = Level.High }];

    [Theory]
    [MemberData(nameof(EnvelopePairs))]
    public void V3Writes_ThisReads(string v3Envelope, string envelope)
    {
        var options = OracleOptions(v3Envelope);
        var protocol = Protocol(envelope);

        var invocation = new InvocationMessage("1", "Send", OracleArguments(), ["s1"]);
        var written = OracleWrite(invocation, options);
        // v3 compressed the large arguments: this is not the message a protocol without compression writes
        Assert.True(written.Length < Unframe(Plain.GetMessageBytes(invocation).ToArray()).Length / 4);
        AssertSameMessage(invocation, Parse(protocol, new ReadOnlySequence<byte>(Frame(written)), new Binder(invocation)));
        AssertSameMessage(invocation, Parse(protocol, Segmented(Frame(written), 7), new Binder(invocation)));

        foreach (var value in OracleArguments())
        {
            var item = new StreamItemMessage("3", value);
            AssertSameMessage(item, Parse(protocol, new ReadOnlySequence<byte>(Frame(OracleWrite(item, options))), new Binder(item)));
            var completion = CompletionMessage.WithResult("4", value);
            AssertSameMessage(completion, Parse(protocol, new ReadOnlySequence<byte>(Frame(OracleWrite(completion, options))), new Binder(completion)));
        }
    }

    [Theory]
    [MemberData(nameof(EnvelopePairs))]
    public void ThisWrites_V3Reads(string v3Envelope, string envelope)
    {
        var options = OracleOptions(v3Envelope);
        var protocol = Protocol(envelope);

        var invocation = new InvocationMessage("1", "Send", OracleArguments(), ["s1"]);
        AssertSameMessage(invocation, OracleRead(Unframe(protocol.GetMessageBytes(invocation).ToArray()), options, new Binder(invocation)));

        foreach (var value in OracleArguments())
        {
            var item = new StreamItemMessage("3", value);
            AssertSameMessage(item, OracleRead(Unframe(protocol.GetMessageBytes(item).ToArray()), options, new Binder(item)));
            var completion = CompletionMessage.WithResult("4", value);
            AssertSameMessage(completion, OracleRead(Unframe(protocol.GetMessageBytes(completion).ToArray()), options, new Binder(completion)));
        }
    }

    // DefaultMessagePackHubProtocolWorker's write side for the three messages that carry values: the envelope through
    // v3's MessagePackWriter, each value through MessagePackSerializer.Serialize(Type, ref MessagePackWriter, ...)
    static byte[] OracleWrite(HubMessage message, V3Options options)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new V3Writer(output);
        switch (message)
        {
            case InvocationMessage invocation:
                writer.WriteArrayHeader(6);
                writer.Write(HubProtocolConstants.InvocationMessageType);
                writer.WriteMapHeader(0);
                if (string.IsNullOrEmpty(invocation.InvocationId)) writer.WriteNil(); else writer.Write(invocation.InvocationId);
                writer.Write(invocation.Target);
                writer.WriteArrayHeader(invocation.Arguments.Length);
                foreach (var argument in invocation.Arguments)
                {
                    WriteValue(ref writer, argument, options);
                }
                writer.WriteArrayHeader(invocation.StreamIds?.Length ?? 0);
                foreach (var id in invocation.StreamIds ?? [])
                {
                    writer.Write(id);
                }
                break;
            case StreamItemMessage item:
                writer.WriteArrayHeader(4);
                writer.Write(HubProtocolConstants.StreamItemMessageType);
                writer.WriteMapHeader(0);
                writer.Write(item.InvocationId);
                WriteValue(ref writer, item.Item, options);
                break;
            case CompletionMessage completion:
                writer.WriteArrayHeader(5);
                writer.Write(HubProtocolConstants.CompletionMessageType);
                writer.WriteMapHeader(0);
                writer.Write(completion.InvocationId);
                writer.Write(3); // NonVoidResult
                WriteValue(ref writer, completion.Result, options);
                break;
            default:
                throw new NotSupportedException();
        }
        writer.Flush();
        return output.WrittenSpan.ToArray();

        static void WriteValue(ref V3Writer writer, object? value, V3Options options)
        {
            if (value is null)
            {
                writer.WriteNil();
            }
            else
            {
                V3Serializer.Serialize(value.GetType(), ref writer, value, options);
            }
        }
    }

    // and its read side: MessagePackSerializer.Deserialize(Type, ref MessagePackReader, ...) per value
    static HubMessage OracleRead(byte[] payload, V3Options options, IInvocationBinder binder)
    {
        var reader = new V3Reader(payload);
        var itemCount = reader.ReadArrayHeader();
        var messageType = reader.ReadInt32();
        Assert.Equal(0, reader.ReadMapHeader());
        HubMessage message;
        switch (messageType)
        {
            case HubProtocolConstants.InvocationMessageType:
                {
                    var invocationId = reader.TryReadNil() ? null : reader.ReadString();
                    var target = reader.ReadString()!;
                    var types = binder.GetParameterTypes(target);
                    var arguments = new object?[reader.ReadArrayHeader()];
                    for (var i = 0; i < arguments.Length; i++)
                    {
                        arguments[i] = V3Serializer.Deserialize(types[i], ref reader, options);
                    }
                    var streamIds = new string[reader.ReadArrayHeader()];
                    for (var i = 0; i < streamIds.Length; i++)
                    {
                        streamIds[i] = reader.ReadString()!;
                    }
                    message = new InvocationMessage(invocationId, target, arguments, streamIds);
                    break;
                }
            case HubProtocolConstants.StreamItemMessageType:
                {
                    var invocationId = reader.ReadString()!;
                    message = new StreamItemMessage(invocationId, V3Serializer.Deserialize(binder.GetStreamItemType(invocationId), ref reader, options));
                    break;
                }
            case HubProtocolConstants.CompletionMessageType:
                {
                    var invocationId = reader.ReadString()!;
                    Assert.Equal(5, itemCount);
                    Assert.Equal(3, reader.ReadInt32());
                    message = CompletionMessage.WithResult(invocationId, V3Serializer.Deserialize(binder.GetReturnType(invocationId), ref reader, options));
                    break;
                }
            default:
                throw new NotSupportedException();
        }
        Assert.True(reader.End);
        return message;
    }

    // ---- limits and the values the protocol does not touch ----

    [Theory]
    [MemberData(nameof(Envelopes))]
    public void ValueDeclaringMoreThanMaxDecompressedSize_IsRefused(string envelope)
    {
        var capped = new MessagePackHubProtocol(envelope == "Lz4Block" ? HubDefaults.WithLz4Block(1024) : HubDefaults.WithLz4BlockArray(1024));
        var uncapped = Protocol(envelope);

        var invocation = new InvocationMessage("1", "Send", [Small, Large]);
        var framed = uncapped.GetMessageBytes(invocation).ToArray();
        var failure = Assert.IsType<InvocationBindingFailureMessage>(Parse(capped, new ReadOnlySequence<byte>(framed), new Binder(invocation)));
        AssertRefused(failure.BindingFailure.SourceException);
        AssertSameMessage(invocation, Parse(uncapped, new ReadOnlySequence<byte>(framed), new Binder(invocation)));

        var item = new StreamItemMessage("3", Large);
        var itemFailure = Assert.IsType<StreamBindingFailureMessage>(Parse(capped, new ReadOnlySequence<byte>(uncapped.GetMessageBytes(item).ToArray()), new Binder(item)));
        AssertRefused(itemFailure.BindingFailure.SourceException);

        var completion = CompletionMessage.WithResult("4", Large);
        var parsed = Assert.IsType<CompletionMessage>(Parse(capped, new ReadOnlySequence<byte>(uncapped.GetMessageBytes(completion).ToArray()), new Binder(completion)));
        Assert.False(parsed.HasResult);
        Assert.Contains("Error trying to deserialize result to String", parsed.Error);

        // under the cap the same peer is read
        var small = new InvocationMessage("1", "Send", [new string('x', 500)]);
        AssertSameMessage(small, Parse(capped, new ReadOnlySequence<byte>(uncapped.GetMessageBytes(small).ToArray()), new Binder(small)));

        static void AssertRefused(Exception exception)
        {
            Exception? inner = exception;
            while (inner is not null and not MessagePackSerializationException)
            {
                inner = inner.InnerException;
            }
            Assert.Contains("exceeds the configured maximum (MaxDecompressedSize 1024)", Assert.IsType<MessagePackSerializationException>(inner).Message);
        }
    }

    [Theory]
    [MemberData(nameof(Envelopes))]
    public void RawResult_KeepsTheBytesOnTheWire(string envelope)
    {
        // a RawResult is the result as the peer sent it, envelope included, and goes out again as it is: a server
        // passes a client's result on to the caller without reading it
        var protocol = Protocol(envelope);
        var completion = CompletionMessage.WithResult("4", Large);
        var framed = protocol.GetMessageBytes(completion).ToArray();

        var parsed = Assert.IsType<CompletionMessage>(Parse(protocol, new ReadOnlySequence<byte>(framed), new Binder(completion, typeof(RawResult))));
        var raw = Assert.IsType<RawResult>(parsed.Result);
        Assert.True(raw.RawSerializedData.Length < Large.Length / 4);
        Assert.True(framed.AsSpan().EndsWith(raw.RawSerializedData.ToArray()));

        var forwarded = protocol.GetMessageBytes(CompletionMessage.WithResult("4", raw)).ToArray();
        Assert.Equal(framed, forwarded);
        AssertSameMessage(completion, Parse(protocol, new ReadOnlySequence<byte>(forwarded), new Binder(completion)));
    }

    [Fact]
    public void ProcessorThatNamesASliceOfItsSource_IsReadInPlace()
    {
        // DecodedMessage's other case: the envelope carries the value verbatim and the processor names where
        var protocol = new MessagePackHubProtocol(HubDefaults with { MessageProcessor = new TaggingProcessor() });
        foreach (var message in Messages())
        {
            var framed = protocol.GetMessageBytes(message).ToArray();
            AssertSameMessage(message, Parse(protocol, new ReadOnlySequence<byte>(framed), new Binder(message)));
            AssertSameMessage(message, Parse(protocol, Segmented(framed, 7), new Binder(message)));
        }

        // every value went through it, and a protocol without the processor does not write that message
        var item = new StreamItemMessage("3", Small);
        var tagged = protocol.GetMessageBytes(item).ToArray();
        Assert.Equal(Plain.GetMessageBytes(item).ToArray().Length + 6, tagged.Length);
        // a value without the tag is read as it is
        AssertSameMessage(item, Parse(protocol, new ReadOnlySequence<byte>(Plain.GetMessageBytes(item).ToArray()), new Binder(item)));
    }

    // ext32 of type 42 around the value as it is
    sealed class TaggingProcessor : MessagePackMessageProcessor
    {
        const int HeaderLength = 6;

        static void WriteHeader(Span<byte> header, long length)
        {
            header[0] = 0xc9;
            BinaryPrimitives.WriteUInt32BigEndian(header.Slice(1), checked((uint)length));
            header[5] = 42;
        }

        public override bool TryEncode(ref BufferSegments message, IBufferWriter<byte> output)
        {
            var span = output.GetSpan(HeaderLength);
            WriteHeader(span, message.Length);
            output.Advance(HeaderLength);
            while (message.TryGetNext(out var segment))
            {
                output.Write(segment);
            }
            return true;
        }

        public override bool TryEncode<TWriteBuffer>(ref BufferSegments message, ref TWriteBuffer output)
        {
            WriteHeader(output.GetSpan(HeaderLength), message.Length);
            output.Advance(HeaderLength);
            while (message.TryGetNext(out var segment))
            {
                segment.CopyTo(output.GetSpan(segment.Length));
                output.Advance(segment.Length);
            }
            return true;
        }

        public override bool TryDecode(ReadOnlySpan<byte> source, out DecodedMessage message)
        {
            if (source.Length < HeaderLength || source[0] != 0xc9 || source[5] != 42)
            {
                message = default;
                return false;
            }
            message = new DecodedMessage(HeaderLength, checked((int)BinaryPrimitives.ReadUInt32BigEndian(source.Slice(1))));
            return true;
        }

        public override bool TryDecode(in ReadOnlySequence<byte> source, out DecodedMessage message)
        {
            Span<byte> header = stackalloc byte[HeaderLength];
            if (source.Length < HeaderLength)
            {
                message = default;
                return false;
            }
            source.Slice(0, HeaderLength).CopyTo(header);
            return TryDecode(header, out message);
        }
    }

    // ---- helpers ----

    static HubMessage Parse(MessagePackHubProtocol protocol, ReadOnlySequence<byte> input, IInvocationBinder binder)
    {
        Assert.True(protocol.TryParseMessage(ref input, binder, out var message));
        Assert.True(input.IsEmpty);
        return message;
    }

    static void AssertSameMessage(HubMessage expected, HubMessage actual)
    {
        Assert.IsType(expected.GetType(), actual);
        Assert.Equal(((HubInvocationMessage)expected).InvocationId, ((HubInvocationMessage)actual).InvocationId);
        switch (expected)
        {
            case InvocationMessage e:
                var invocation = (InvocationMessage)actual;
                Assert.Equal(e.Target, invocation.Target);
                AssertSameValues(e.Arguments, invocation.Arguments);
                Assert.Equal(e.StreamIds ?? [], invocation.StreamIds ?? []);
                break;
            case StreamInvocationMessage e:
                var streamInvocation = (StreamInvocationMessage)actual;
                Assert.Equal(e.Target, streamInvocation.Target);
                AssertSameValues(e.Arguments, streamInvocation.Arguments);
                break;
            case StreamItemMessage e:
                AssertSameValue(e.Item, ((StreamItemMessage)actual).Item);
                break;
            case CompletionMessage e:
                var completion = (CompletionMessage)actual;
                Assert.Equal(e.Error, completion.Error);
                Assert.Equal(e.HasResult, completion.HasResult);
                AssertSameValue(e.Result, completion.Result);
                break;
            default:
                throw new NotSupportedException();
        }
    }

    static void AssertSameValues(object?[] expected, object?[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            AssertSameValue(expected[i], actual[i]);
        }
    }

    // by what the value serializes to: the DTOs have no equality of their own
    static void AssertSameValue(object? expected, object? actual)
    {
        if (expected is null)
        {
            Assert.Null(actual);
            return;
        }
        Assert.IsType(expected.GetType(), actual);
        Assert.Equal(MessagePackSerializer.Serialize(expected.GetType(), expected, HubDefaults), MessagePackSerializer.Serialize(expected.GetType(), actual, HubDefaults));
    }

    static byte[] Frame(byte[] payload)
    {
        var prefix = new List<byte>();
        var length = payload.Length;
        do
        {
            var current = (byte)(length & 0x7f);
            length >>= 7;
            if (length > 0) current |= 0x80;
            prefix.Add(current);
        }
        while (length > 0);
        return [.. prefix, .. payload];
    }

    static byte[] Unframe(byte[] framed)
    {
        var prefix = 0;
        while ((framed[prefix++] & 0x80) != 0)
        {
        }
        return framed[prefix..];
    }

    static ReadOnlySequence<byte> Segmented(byte[] bytes, int segmentLength)
    {
        Segment? first = null, last = null;
        for (var offset = 0; offset < bytes.Length; offset += segmentLength)
        {
            var segment = new Segment(bytes.AsMemory(offset, Math.Min(segmentLength, bytes.Length - offset)), last);
            first ??= segment;
            last = segment;
        }
        return new ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
    }

    sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, Segment? previous)
        {
            Memory = memory;
            if (previous != null)
            {
                RunningIndex = previous.RunningIndex + previous.Memory.Length;
                previous.Next = this;
            }
        }
    }

    // answers the binder's questions from the message the test expects
    sealed class Binder(HubMessage expected, Type? returnType = null) : IInvocationBinder
    {
        public IReadOnlyList<Type> GetParameterTypes(string methodName)
        {
            var arguments = expected switch
            {
                InvocationMessage m => m.Arguments,
                StreamInvocationMessage m => m.Arguments,
                _ => null,
            };
            return arguments?.Select(a => a?.GetType() ?? typeof(object)).ToArray() ?? [];
        }

        public Type GetReturnType(string invocationId)
            => returnType ?? (expected is CompletionMessage { Result: { } result } ? result.GetType() : typeof(object));

        public Type GetStreamItemType(string streamId)
            => expected is StreamItemMessage { Item: { } item } ? item.GetType() : typeof(object);

        public string? GetTarget(ReadOnlySpan<byte> utf8Bytes) => null;
    }
}

// The same through a real connection: a hub on TestServer and a HubConnection client, both with LZ4 on.
public class SignalRLz4EndToEndTests
{
    [Theory]
    [MemberData(nameof(HubProtocolMessageProcessorTests.Envelopes), MemberType = typeof(HubProtocolMessageProcessorTests))]
    public async Task InvocationsResultsAndStreams_RoundTrip(string envelope)
    {
        var defaults = MessagePackHubProtocolOptions.CreateDefaultSerializerOptions();
        var options = envelope == "Lz4Block" ? defaults.WithLz4Block() : defaults.WithLz4BlockArray();

        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services => services.AddSignalR().AddMessagePackProtocol(options))
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapHub<TestHub>("/hub"));
                }))
            .StartAsync();
        var server = host.GetTestServer();
        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "hub"), http =>
            {
                http.HttpMessageHandlerFactory = _ => server.CreateHandler();
                http.Transports = HttpTransportType.LongPolling;
            })
            .AddMessagePackProtocol(options)
            .Build();
        await connection.StartAsync();

        // an argument and a result above the threshold, and ones below it
        var alice = new Person { Name = "Alice", Age = 30, Tags = Enumerable.Repeat("administrator", 40).ToArray() };
        var back = await connection.InvokeAsync<Person>("Echo", alice);
        Assert.Equal((alice.Name, alice.Age), (back.Name, back.Age));
        Assert.Equal(alice.Tags, back.Tags);

        var name = new string('n', 500);
        Assert.Equal("hello, " + name, await connection.InvokeAsync<string>("Greet", name));
        Assert.Equal(7, await connection.InvokeAsync<int>("Add", 3, 4));
        Assert.Null(await connection.InvokeAsync<Person?>("Nobody"));

        var items = new List<Person>();
        await foreach (var person in connection.StreamAsync<Person>("People", 3))
        {
            items.Add(person);
        }
        Assert.Equal(["p0", "p1", "p2"], items.Select(p => p.Name));

        await connection.StopAsync();
        await host.StopAsync();
    }
}
