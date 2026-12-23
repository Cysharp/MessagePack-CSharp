using MessagePack;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests.NativeAot;

// This member is the only place the generated factory learns it must close OpenUnion<IAotShape>.
[MessagePackObject]
public class AotOpenUnionHolder
{
    [Key(0)] public OpenUnion<IAotShape> Shape { get; set; }
    [Key(1)] public int Count { get; set; }
}

public class AotOpenUnionTests
{
    static readonly MessagePackSerializerOptions Options = new(new MessagePackFormatterResolver(
    [
        MessagePack.Generated.GeneratedMessagePackFormatterFactory.Instance,
        BuiltInFormatterFactory.Instance,
    ]));

    [Fact]
    public void KnownTag_UsesTheOrdinaryUnionWireFormat()
    {
        var square = new AotSquare { Side = 2.5 };
        var holder = new AotOpenUnionHolder { Shape = new(square), Count = 3 };
        byte[] bytes = [0x92, .. V4.Serialize<IAotShape>(square, Options), 0x03];
        Assert.Equal(bytes, V4.Serialize(holder, Options));

        var shape = V4.Deserialize<AotOpenUnionHolder>(bytes, Options).Shape;
        Assert.Equal(2.5, Assert.IsType<AotSquare>(shape.Value).Side);
        Assert.False(shape.IsUnknown);
        Assert.Null(shape.Tag);
        Assert.True(shape.RawValue.IsEmpty);
    }

    [Fact]
    public void UnknownTag_RelaysASegmentedPayloadVerbatim()
    {
        // The deliberately wide encoding of 7 must survive, and the next member must still be readable.
        byte[] payload = [0x81, 0xa1, (byte)'x', 0xcd, 0x00, 0x07];
        byte[] bytes = [0x92, 0x92, 0x63, .. payload, 0x03];
        var split = SplitSegment.CreateSplit(bytes, bytes.Length - 2); // inside the uint16
        var holder = V4.Deserialize<AotOpenUnionHolder>(split, Options);

        Assert.True(holder.Shape.IsUnknown);
        Assert.Null(holder.Shape.Value);
        Assert.Equal(99, holder.Shape.Tag);
        Assert.Equal(payload, holder.Shape.RawValue.ToArray());
        Assert.Equal(3, holder.Count);
        Assert.Equal(bytes, V4.Serialize(holder, Options));
    }

    [Fact]
    public void Nil_RoundtripsAsAnEmptyUnion()
    {
        byte[] bytes = [0x92, 0xc0, 0x03];
        var holder = V4.Deserialize<AotOpenUnionHolder>(bytes, Options);
        Assert.False(holder.Shape.IsUnknown);
        Assert.Null(holder.Shape.Value);
        Assert.Null(holder.Shape.Tag);
        Assert.True(holder.Shape.RawValue.IsEmpty);
        Assert.Equal(bytes, V4.Serialize(holder, Options));
    }
}
