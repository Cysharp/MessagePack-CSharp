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

// A private enum of a generic AllowPrivate type, alone and inside Nullable and List: only the type itself can name
// them, and a generic type cannot hold the module initializer that registers their formatters. The nested formatter
// registers them from its static constructor, once per closed type (4.1.0 registered nothing, and the first Serialize
// threw NotSupportedException in a Native AOT executable).
[MessagePackObject(AllowPrivate = true)]
public partial class AotPrivateSettings<T>
{
    private enum Mode
    {
        Off,
        On,
    }

    [Key(0)] private Mode mode = Mode.On;
    [Key(1)] private Mode? previous;
    [Key(2)] private List<Mode> history = new();
    [Key(3)] public T? Value { get; set; }

    public void Switch()
    {
        history.Add(mode);
        previous = mode;
        mode = Mode.Off;
    }

    public string Describe() => (int)mode + "/" + (previous is { } p ? ((int)p).ToString() : "-") + "/" + history.Count;
}

[MessagePackObject]
public class AotPrivateSettingsHolder
{
    [Key(0)] public AotPrivateSettings<int>? Ints { get; set; }
    [Key(1)] public AotPrivateSettings<string>? Strings { get; set; }
}

public class AotGenericAllowPrivateTests
{
    [Fact]
    public void PrivateEnumOfAGenericType_Roundtrip()
    {
        var aot = new MessagePackSerializerOptions(MessagePackFormatterFactory.DefaultAot);
        var ints = new AotPrivateSettings<int> { Value = 4 };
        ints.Switch();
        var bytes = V4.Serialize(new AotPrivateSettingsHolder { Ints = ints, Strings = new AotPrivateSettings<string> { Value = "s" } }, aot);
        Assert.Equal(new byte[] { 0x92, 0x94, 0x00, 0x01, 0x91, 0x01, 0x04, 0x94, 0x01, 0xc0, 0x90, 0xa1, 0x73 }, bytes);

        var back = V4.Deserialize<AotPrivateSettingsHolder>(bytes, aot);
        Assert.Equal("0/1/1", back.Ints!.Describe());
        Assert.Equal(4, back.Ints.Value);
        Assert.Equal("1/-/0", back.Strings!.Describe());
        Assert.Equal("s", back.Strings.Value);
    }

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
