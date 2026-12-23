using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

public class MessagePackAnyTests
{
    [MessagePackObject, MessagePackTypeId("player")]
    public class Player
    {
        [Key(0)] public int Id { get; set; }
    }

    [MessagePackObject, MessagePackTypeId("Player")]
    public readonly record struct Other([property: Key(0)] int Id);

    public sealed class Derived : Player { }

    [Fact]
    public void PackUsesTheDeclaredContractAndAnOrdinaryBinaryPayload()
    {
        var value = new Derived { Id = 42 };
        var any = MessagePackAny.Pack<Player>(value);
        Assert.Equal("player", any.TypeId);
        Assert.Equal(V4.Serialize<Player>(value), any.Payload.ToArray());
        Assert.True(any.Is<Player>());
        Assert.True(any.TryUnpack<Player>(out var player));
        Assert.Equal(42, player!.Id);
        Assert.Equal(42, any.Unpack<Player>()!.Id);

        // IDs are explicit even for a subtype with the same layout.
        Assert.False(any.Is<Derived>());
        Assert.False(any.TryUnpack<Derived>(out _));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackAny.Pack(value));
    }

    [Fact]
    public void IdComparisonIsOrdinalEvenForIdenticalPayloadShapes()
    {
        var any = MessagePackAny.Pack(new Player { Id = 42 });
        var other = MessagePackAny.Pack(new Other(42));
        Assert.Equal(any.Payload.ToArray(), other.Payload.ToArray());
        Assert.False(any.Is<Other>());
        Assert.False(any.TryUnpack<Other>(out var wrong));
        Assert.Equal(default, wrong);
        Assert.Throws<MessagePackSerializationException>(() => any.Unpack<Other>());
        Assert.True(other.TryUnpack<Other>(out var match));
        Assert.Equal(42, match.Id);
    }

    [Fact]
    public void UnknownTypeCanBeForwardedWithoutLookingUpATypeOrParsingItsPayload()
    {
        // An assembly-qualified CLR name has no special meaning here.
        var id = typeof(Player).AssemblyQualifiedName!;
        byte[] payload = [0x91, 0xcd, 0x00, 0x2a];
        var bytes = V4.Serialize((id, payload));
        var any = V4.Deserialize<MessagePackAny>(bytes);
        Array.Clear(bytes);
        Assert.Equal(id, any.TypeId);
        Assert.False(any.TryUnpack<Player>(out var player));
        Assert.Null(player);
        Assert.Equal(payload, any.Payload.ToArray());
        Assert.Equal(V4.Serialize((id, payload)), V4.Serialize(any));
    }

    [Fact]
    public void OnlyAMatchingTypeOpensThePayload_AndRequiresExactlyOneValue()
    {
        Check([0x91]); // truncated
        Check([0x91, 0x01, 0x02]); // trailing data
        Check([0xc1]); // invalid code

        static void Check(byte[] payload)
        {
            var bytes = V4.Serialize(("player", payload));
            var any = V4.Deserialize<MessagePackAny>(bytes);
            Assert.Equal(bytes, V4.Serialize(any));
            Assert.True(any.Is<Player>());
            Assert.False(any.TryUnpack<Other>(out _));
            Assert.Throws<MessagePackSerializationException>(() => any.TryUnpack<Player>(out _));
            Assert.Throws<MessagePackSerializationException>(() => any.Unpack<Player>());
        }
    }

    [Fact]
    public void AWholeMessageProcessorAppliesOnlyToTheEnvelope()
    {
        var options = MessagePackSerializerOptions.Default.WithFraming();
        var player = new Player { Id = 7 };
        var any = MessagePackAny.Pack(player, options);
        Assert.Equal(V4.Serialize(player), any.Payload.ToArray());
        var wire = V4.Serialize(any, options);
        Assert.Equal(V4.Serialize(("player", V4.Serialize(player)), options), wire);
        var back = V4.Deserialize<MessagePackAny>(wire, options);
        Assert.Equal(7, back.Unpack<Player>(options)!.Id);
    }

    [Fact]
    public void ThePayloadUsesTheSuppliedResolverAndDepthLimit()
    {
        var options = new MessagePackSerializerOptions(new MessagePackFormatterResolver(
            [BuiltInFormatterFactory.Instance, new ReflectionFormatterFactory(annotatedOnly: true)]));
        var node = new Node { Next = new Node() };
        var any = MessagePackAny.Pack(node, options);
        Assert.NotNull(any.Unpack<Node>(options)!.Next);
        var shallow = options with { MaxDepth = 1 };
        Assert.Throws<MessagePackSerializationException>(() => MessagePackAny.Pack(node, shallow));
        Assert.Throws<MessagePackSerializationException>(() => any.Unpack<Node>(shallow));
    }

    [MessagePackObject, MessagePackTypeId("ノード")]
    public sealed class Node
    {
        [Key(0)] public Node? Next { get; set; }
    }

    [Fact]
    public void AnEnvelopeContainingNilIsDistinctFromANilEnvelope()
    {
        var any = MessagePackAny.Pack<Player?>(null);
        Assert.Equal([0xc0], any.Payload.ToArray());
        Assert.True(any.TryUnpack<Player?>(out var value));
        Assert.Null(value);
        V4.Deserialize(new byte[] { 0xc0 }, ref any);
        Assert.Null(any);
    }

    [Fact]
    public void InvalidEnvelopeIsRejected()
    {
        Reject([0x91, 0xa1, 65]); // wrong arity
        Reject([0x92, 0xc0, 0xc4, 1, 0xc0]); // nil ID
        Reject([0x92, 0xa0, 0xc4, 1, 0xc0]); // empty ID
        Reject([0x92, 0xa1, 32, 0xc4, 1, 0xc0]); // blank ID
        Reject([0x92, 0xa1, 0xff, 0xc4, 1, 0xc0]); // invalid UTF-8
        Reject([0x92, 0xa1, 65, 0xc0]); // nil payload
        Reject([0x92, 0xa1, 65, 0xa1, 0x01]); // str in place of bin
        Reject([0x92, 0xa1, 65, 0xc4, 0]); // empty bin
        Reject([0x92, 0xa1, 65, 0xc6, 0x7f, 0xff, 0xff, 0xff]); // truncated bin32

        static void Reject(byte[] bytes) =>
            Assert.Throws<MessagePackSerializationException>(() => V4.Deserialize<MessagePackAny>(bytes));
    }
}
