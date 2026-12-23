using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

public class OpenUnionReflectionTests
{
    // Omit the generated factory so even [MessagePackObject] roots use ReflectionUnionFormatter.
    static readonly MessagePackSerializerOptions Options = new(new MessagePackFormatterResolver(
    [
        BuiltInFormatterFactory.Instance,
        GenericFormatterFactory.Instance,
        new ReflectionFormatterFactory(annotatedOnly: true),
    ]));

    [Fact]
    public void KnownTag_UsesTheOrdinaryUnionWireFormat()
    {
        var square = new SweepSquare { Side = 5, Label = "square" };
        var bytes = V4.Serialize<ISweepShape>(square, Options);
        Assert.Equal(bytes, V4.Serialize(new OpenUnion<ISweepShape>(square), Options));

        var shape = V4.Deserialize<OpenUnion<ISweepShape>>(bytes, Options);
        Assert.False(shape.IsUnknown);
        Assert.Null(shape.Tag);
        Assert.True(shape.RawValue.IsEmpty);
        var back = Assert.IsType<SweepSquare>(shape.Value);
        Assert.Equal(5, back.Side);
        Assert.Equal("square", back.Label);
    }

    [Fact]
    public void V3UnionAttributes_RecognizeKnownTags()
    {
        var bytes = V4.Serialize<V3Shape>(new V3Circle { Radius = 1.5 }, Options);
        var shape = V4.Deserialize<OpenUnion<V3Shape>>(bytes, Options);
        Assert.Equal(1.5, Assert.IsType<V3Circle>(shape.Value).Radius);
        Assert.Equal(bytes, V4.Serialize(shape, Options));
    }

    [Fact]
    public void UnknownTag_OnlyTheOpenUnionRetainsThePayload()
    {
        byte[] payload = [0x92, 0xcc, 0x01, 0xc0]; // [1, nil], with 1 encoded as uint8
        byte[] bytes = [0x92, 0x63, .. payload];
        Assert.Null(V4.Deserialize<ISweepShape>(bytes, Options));

        var shape = V4.Deserialize<OpenUnion<ISweepShape>>(bytes, Options);
        Assert.True(shape.IsUnknown);
        Assert.Null(shape.Value);
        Assert.Equal(99, shape.Tag);
        Assert.Equal(payload, shape.RawValue.ToArray());
        Assert.Equal(bytes, V4.Serialize(shape, Options));
    }

    [Fact]
    public void Nil_ClearsAnUnknownTagWithANilPayload()
    {
        byte[] taggedNil = [0x92, 0x63, 0xc0];
        var shape = V4.Deserialize<OpenUnion<ISweepShape>>(taggedNil, Options);
        Assert.True(shape.IsUnknown);
        Assert.Equal([0xc0], shape.RawValue.ToArray());
        Assert.Equal(taggedNil, V4.Serialize(shape, Options));

        byte[] nil = [0xc0];
        V4.Deserialize(nil, ref shape, Options);
        Assert.False(shape.IsUnknown);
        Assert.Null(shape.Value);
        Assert.Null(shape.Tag);
        Assert.True(shape.RawValue.IsEmpty);
        Assert.Equal(nil, V4.Serialize(shape, Options));
    }
}
