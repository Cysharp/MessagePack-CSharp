using MessagePack;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests.NativeAot;

// AllowPrivate on a generic type (issue 2182): the formatter is nested in the generic type and closed through it,
// AotPrivateBox<int>.GeneratedMessagePackFormatter<,>. The generated factory constructs the instantiations it saw as
// member types by name, with no MakeGenericType, which is the only way they exist in a Native AOT executable.
[MessagePackObject(AllowPrivate = true)]
public partial class AotPrivateBox<TItem>
{
    [Key(0)] TItem? item;
    [Key(1)] string? label;

    public AotPrivateBox()
    {
    }

    public AotPrivateBox(TItem item, string label)
    {
        this.item = item;
        this.label = label;
    }

    public TItem? GetItem() => item;

    public string? GetLabel() => label;
}

[MessagePackObject]
public class AotPrivateBoxHolder
{
    [Key(0)] public AotPrivateBox<int>? Ints { get; set; }
    [Key(1)] public AotPrivateBox<string>? Strings { get; set; }
}

public class AotGenericAllowPrivateTests
{
    static readonly MessagePackSerializerOptions Options = new(new MessagePackFormatterResolver(
    [
        MessagePack.Generated.GeneratedMessagePackFormatterFactory.Instance,
        BuiltInFormatterFactory.Instance,
    ]));

    [Fact]
    public void PrivateMembersOfAGenericType_Roundtrip()
    {
        var holder = new AotPrivateBoxHolder
        {
            Ints = new AotPrivateBox<int>(7, "a"),
            Strings = new AotPrivateBox<string>("s", "b"),
        };
        var bytes = V4.Serialize(holder, Options);
        Assert.Equal(new byte[] { 0x92, 0x92, 0x07, 0xa1, 0x61, 0x92, 0xa1, 0x73, 0xa1, 0x62 }, bytes);

        var back = V4.Deserialize<AotPrivateBoxHolder>(bytes, Options);
        Assert.Equal(7, back.Ints!.GetItem());
        Assert.Equal("a", back.Ints.GetLabel());
        Assert.Equal("s", back.Strings!.GetItem());
        Assert.Equal("b", back.Strings.GetLabel());

        // the instantiation itself, as a root
        Assert.Equal(new byte[] { 0x92, 0x07, 0xa1, 0x61 }, V4.Serialize(new AotPrivateBox<int>(7, "a"), Options));
    }
}
