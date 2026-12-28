using SerializerFoundation;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

public class OpenUnionTests
{
    [Fact]
    public void UnknownCase_LeavesTrackedSiblingsAndTheirBackReferencesIntact()
    {
        var first = new CircularNode { Value = 3 };
        var last = new CircularNode { Value = 36 };
        var source = new NewTrackedEnvelope
        {
            Before = first,
            Item = new TrackedShape { Child = new CircularMapNode { Name = "nested" } },
            After = last,
            Again = last,
        };
        var original = V4.Serialize(source);
        var relay = V4.Deserialize<OldTrackedEnvelope>(original);
        Assert.True(relay.Item.IsUnknown);
        Assert.Same(relay.After, relay.Again);
        relay.After!.Value++;

        var bytes = V4.Serialize(relay);
        var secondRelay = V4.Deserialize<OldTrackedEnvelope>(bytes);
        Assert.Equal(relay.Item.RawValue.ToArray(), secondRelay.Item.RawValue.ToArray());
        Assert.Equal(bytes, V4.Serialize(secondRelay));
        var back = V4.Deserialize<NewTrackedEnvelope>(bytes);
        Assert.Equal(3, back.Before!.Value);
        Assert.Equal("nested", Assert.IsType<TrackedShape>(back.Item).Child!.Name);
        Assert.Equal(37, back.After!.Value);
        Assert.Same(back.After, back.Again);
    }

    [Fact]
    public void UnknownCase_CannotClaimTheIdOfTheFollowingDefinition()
    {
        var source = new NewTrackedEnvelope { Item = new TrackedShape(), After = new CircularNode { Value = 36 } };
        var relay = V4.Deserialize<OldTrackedEnvelope>(V4.Serialize(source));
        Assert.True(relay.Item.IsUnknown);
        var back = V4.Deserialize<NewTrackedEnvelope>(V4.Serialize(relay));
        Assert.IsType<TrackedShape>(back.Item);
        Assert.Equal(36, back.After!.Value);
    }

    [Theory]
    [InlineData(0x7f)]
    [InlineData(0xff)]
    public void UnknownCase_ReservesNestedIdsFromAnEarlierRelay(byte high)
    {
        // An earlier relay used the upper half of the id space. The outer definition uses
        // array16 and the nested map definition uses a different, sparse id.
        byte[] payload = [
            0xdc, 0, 2, 0xce, high, 0xff, 0xff, 0xff,
            0x91, 0x92, 0xce, 0x80, 0, 0, 0, 0x80,
        ];
        byte[] bytes = [0x92, 1, .. payload];
        var item = V4.Deserialize<OpenUnion<IOldShape>>(bytes);
        var sibling = new CircularNode { Value = 9 };
        var forwarded = V4.Serialize(new OldTrackedEnvelope { Item = item, After = sibling, Again = sibling });
        var back = V4.Deserialize<NewTrackedEnvelope>(forwarded);
        Assert.NotNull(Assert.IsType<TrackedShape>(back.Item).Child);
        Assert.Equal(9, back.After!.Value);
        Assert.Same(back.After, back.Again);
        Assert.Equal(payload, V4.Deserialize<OldTrackedEnvelope>(forwarded).Item.RawValue.ToArray());
    }

    [Fact]
    public void UnknownCase_ReservesIdsAcrossLaterCasesInTheSameMessage()
    {
        // Two cases unknown at this relay, with an ordinary tracked sibling between them.
        // A previous hop used nonconsecutive ids. Reserving only the first case would give
        // its sibling the id already carried by the second case.
        byte[] bytes = [
            0x92,
            0x94, 0xc0, 0x92, 1, 0x92, 0, 0x91, 0xc0, 0x92, 2, 0x92, 36, 0xc0, 0xc0,
            0x94, 0xc0, 0x92, 1, 0x92, 1, 0x91, 0xc0, 0xc0, 0xc0,
        ];
        Assert.Equal(36, V4.Deserialize<NewTrackedEnvelope[]>(bytes)[0].After!.Value);
        var relay = V4.Deserialize<OldTrackedEnvelope[]>(bytes);
        var back = V4.Deserialize<NewTrackedEnvelope[]>(V4.Serialize(relay));
        Assert.IsType<TrackedShape>(back[0].Item);
        Assert.Equal(36, back[0].After!.Value);
        Assert.IsType<TrackedShape>(back[1].Item);
    }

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

[MessagePackObject, UnionTag<TrackedShape>(1)]
public interface ITrackedShape { }

[MessagePackObject(AllowCircularReferences = true)]
public class TrackedShape : ITrackedShape
{
    [Key(0)] public CircularMapNode? Child { get; set; }
}

[MessagePackObject]
public class NewTrackedEnvelope
{
    [Key(0)] public CircularNode? Before { get; set; }
    [Key(1)] public ITrackedShape? Item { get; set; }
    [Key(2)] public CircularNode? After { get; set; }
    [Key(3)] public CircularNode? Again { get; set; }
}

[MessagePackObject]
public class OldTrackedEnvelope
{
    [Key(0)] public CircularNode? Before { get; set; }
    [Key(1)] public OpenUnion<IOldShape> Item { get; set; }
    [Key(2)] public CircularNode? After { get; set; }
    [Key(3)] public CircularNode? Again { get; set; }
}
