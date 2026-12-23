using MessagePack;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests.NativeAot;

[MessagePackObject, MessagePackTypeId("game.player.v1")]
public class AotPlayer
{
    [Key(0)] public int Id { get; set; }
}

[MessagePackObject, MessagePackTypeId("game.enemy.v1")]
public class AotEnemy
{
    [Key(0)] public int Id { get; set; }
}

[MessagePackObject]
public class AotAnyEnvelope
{
    [Key(0)] public MessagePackAny? Body { get; set; }
}

public class AotMessagePackAnyTests
{
    static readonly MessagePackSerializerOptions Options = new(new MessagePackFormatterResolver(
    [
        MessagePack.Generated.GeneratedMessagePackFormatterFactory.Instance,
        BuiltInFormatterFactory.Instance,
    ]));

    [Fact]
    public void EnvelopeRoundtripUsesDeclaredTypeId()
    {
        var envelope = new AotAnyEnvelope { Body = MessagePackAny.Pack(new AotPlayer { Id = 42 }, Options) };
        var bytes = V4.Serialize(envelope, Options);
        byte[] expected = [0x91, 0x92, 0xae, .. "game.player.v1"u8, 0xc4, 0x02, 0x91, 0x2a];
        Assert.Equal(expected, bytes);

        var body = V4.Deserialize<AotAnyEnvelope>(SplitSegment.CreateSplit(bytes, 6), Options)!.Body!;
        Assert.Equal("game.player.v1", body.TypeId);
        Assert.True(body.Is<AotPlayer>());
        Assert.True(body.TryUnpack<AotPlayer>(out var player, Options));
        Assert.Equal(42, player!.Id);
        Assert.Equal(42, body.Unpack<AotPlayer>(Options)!.Id);

        // Both DTOs have the same wire shape, so only their type IDs distinguish them.
        Assert.False(body.Is<AotEnemy>());
        Assert.False(body.TryUnpack<AotEnemy>(out var enemy, Options));
        Assert.Null(enemy);
    }

    [Fact]
    public void UnknownTypeIdPreservesPayloadBytes()
    {
        // A non-minimal encoding of [42] makes re-encoding the payload observable.
        byte[] bytes = [0x92, 0xa9, .. "future.v1"u8, 0xc4, 0x03, 0x91, 0xcc, 0x2a];
        var body = V4.Deserialize<MessagePackAny>(bytes, Options)!;
        Assert.Equal("future.v1", body.TypeId);
        Assert.Equal([0x91, 0xcc, 0x2a], body.Payload.ToArray());
        Assert.False(body.TryUnpack<AotPlayer>(out _, Options));
        Assert.Equal(bytes, V4.Serialize(body, Options));
        var byType = V4.Deserialize(typeof(MessagePackAny), SplitSegment.CreateSplit(bytes, 14), Options);
        Assert.Equal(bytes, V4.Serialize(typeof(MessagePackAny), byType, Options));
    }

    [Fact]
    public void NullBodyRoundtrip()
    {
        var bytes = V4.Serialize(new AotAnyEnvelope(), Options);
        Assert.Equal([0x91, 0xc0], bytes);
        Assert.Null(V4.Deserialize<AotAnyEnvelope>(bytes, Options)!.Body);
    }
}
