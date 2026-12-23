using SerializerFoundation;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

public class OpenUnionTests
{
    [Fact]
    public void OlderReader_CanEditASiblingAndRelayANewerCase()
    {
        var bytes = V4.Serialize(new GenShapeHolder { Shape = new GenRectangle { Width = 7, Height = 4 }, Label = "before" });
        var relay = V4.Deserialize<OldShapeHolder>(bytes);
        Assert.True(relay.Shape.IsUnknown);
        Assert.Equal(1, relay.Shape.Tag);
        Assert.Null(relay.Shape.Value);
        Assert.Null(relay.Unknown); // The member itself is declared in both schemas.
        Assert.Equal("before", relay.Label);

        Array.Clear(bytes); // The retained payload belongs to the relay.
        relay.Label = "after";
        var back = V4.Deserialize<GenShapeHolder>(V4.Serialize(relay));
        Assert.Equal("after", back.Label);
        var rectangle = Assert.IsType<GenRectangle>(back.Shape);
        Assert.Equal(7, rectangle.Width);
        Assert.Equal(4, rectangle.Height);
    }

    [Fact]
    public void KnownCase_PopulatesInPlaceAndReplacesAnUnknownCase()
    {
        var circle = new GenCircle { Radius = 1 };
        var shape = new OpenUnion<IGenShape>(circle);
        var bytes = V4.Serialize<IGenShape>(new GenCircle { Radius = 2 });
        V4.Deserialize(bytes, ref shape);
        Assert.Same(circle, shape.Value);
        Assert.Equal(2, circle.Radius);
        Assert.Equal(bytes, V4.Serialize(shape));

        byte[] negativeTag = [0x92, 0xff, 0xc0];
        V4.Deserialize(negativeTag, ref shape);
        Assert.Equal(-1, shape.Tag);
        Assert.Null(shape.Value);
        Assert.Equal(negativeTag, V4.Serialize(shape));
        V4.Deserialize(bytes, ref shape);
        Assert.False(shape.IsUnknown);
        Assert.Null(shape.Tag);
        Assert.True(shape.RawValue.IsEmpty);
        Assert.IsType<GenCircle>(shape.Value);
    }

    [Fact]
    public void StructUnion_DistinguishesUnknownFromDefault()
    {
        UPet pet = new UDog { Bark = 7 };
        var bytes = V4.Serialize(pet);
        var known = V4.Deserialize<OpenUnion<UPet>>(bytes);
        Assert.Equal(7, Assert.IsType<UDog>(known.Value.Value).Bark);
        Assert.Equal(bytes, V4.Serialize(known));

        byte[] unrecognized = [0x92, 0x63, 0xc0];
        var unknown = V4.Deserialize<OpenUnion<UPet>>(unrecognized);
        Assert.True(unknown.IsUnknown);
        Assert.Equal(unrecognized, V4.Serialize(unknown));
        Assert.Equal([0xc0], V4.Serialize(default(OpenUnion<UPet>)));
    }

    [Fact]
    public void InvalidData_IsNeverCapturedAsAnUnknownCase()
    {
        // Bad arity, a non-integer tag, a malformed known case, a truncated unknown case, and a
        // nested back-reference whose id could silently bind to a different object after replay.
        Reject([0x93, 0x63, 0xc0, 0xc0]);
        Reject([0x92, 0xc0, 0x00]);
        Reject([0x92, 0x00, 0x01]);
        Reject([0x92, 0x63, 0x92, 0x01]);
        Reject([0x92, 0x63, 0x91, 0xd4, 97, 0x00]);

        static void Reject(byte[] bytes) =>
            Assert.Throws<MessagePackSerializationException>(() => V4.Deserialize<OpenUnion<IGenShape>>(bytes));
    }

    [Fact]
    public void DownlevelUnion_ReroutesTheWholeGraphToCompatibleBuffers()
    {
        var options = new MessagePackSerializerOptions(new MessagePackFormatterResolver(
            [new DownlevelFactory(), BuiltInFormatterFactory.Instance, GenericFormatterFactory.Instance]));
        var bytes = V4.Serialize(new OpenUnion<IOldShape>(new OldCircle { Radius = 2 }), options);
        var shape = V4.Deserialize<OpenUnion<IOldShape>>(bytes, options);
        Assert.Equal(2, Assert.IsType<OldCircle>(shape.Value).Radius);
    }

    // Simulate a generated union in a netstandard library. The wrapper comes from the generic factory.
#pragma warning disable MsgPack102
    sealed class DownlevelFactory : MessagePackFormatterFactory
    {
        public override object? CreateFormatter(Type writeBufferType, Type readBufferType, Type valueType)
        {
            if ((valueType == typeof(IOldShape) || valueType == typeof(OldCircle))
                && writeBufferType == typeof(CompatibleArrayPoolListWriteBuffer) && readBufferType == typeof(CompatibleReadOnlySpanReadBuffer))
            {
                return Generated.GeneratedMessagePackFormatterFactory.Instance.CreateFormatter<CompatibleArrayPoolListWriteBuffer, CompatibleReadOnlySpanReadBuffer>(valueType);
            }
            return null;
        }
    }
#pragma warning restore MsgPack102

    [Fact]
    public void ARegularObjectCannotBeUsedAsAUnion()
    {
        var error = Assert.Throws<MessagePackSerializationException>(() => V4.Serialize(default(OpenUnion<GenCircle>)));
        Assert.Contains("IMessagePackUnionFormatter", error.Message);
    }
}

// The old schema knows tag 0 only. GenShapeHolder's tag 1 was added later.
[MessagePackObject]
public class OldShapeHolder
{
    [Key(0)] public OpenUnion<IOldShape> Shape { get; set; }
    [Key(1)] public string? Label { get; set; }
    public MessagePackUnknownMembers? Unknown { get; set; }
}

[MessagePackObject]
[UnionTag<OldCircle>(0)]
public interface IOldShape { }

[MessagePackObject]
public class OldCircle : IOldShape
{
    [Key(0)] public double Radius { get; set; }
}
