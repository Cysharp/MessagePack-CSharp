using MessagePack;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests.NativeAot;

// [UnionTag] on a generic root and generic case types (issues 2130, 1753, 2193): the union formatter of each
// construction a member names, and the formatters of its closed generic cases, are constructed by the generated
// factory by name, which is the only way they exist in a Native AOT executable.
[MessagePackObject]
[UnionTag(typeof(AotShapeBox<int>), 0)]
[UnionTag(typeof(AotShapeBox<string>), 1)]
public interface IAotShape<T>
{
}

[MessagePackObject]
public sealed class AotShapeBox<T> : IAotShape<T>
{
    [Key(0)] public T? Item { get; set; }
}

[MessagePackObject]
[UnionTag(typeof(AotColumn<int>), 0)]
[UnionTag(typeof(AotColumn<double>), 1)]
public abstract class AotColumnBase
{
}

[MessagePackObject]
public sealed class AotColumn<T> : AotColumnBase
{
    [Key(0)] public T[]? Values { get; set; }
}

[MessagePackObject]
public class AotGenericUnionHolder
{
    [Key(0)] public IAotShape<int>? Ints { get; set; }
    [Key(1)] public IAotShape<string>? Strings { get; set; }
    [Key(2)] public AotColumnBase? Column { get; set; }
}

public class AotGenericUnionTests
{
    static readonly MessagePackSerializerOptions Options = new(new MessagePackFormatterResolver(
    [
        MessagePack.Generated.GeneratedMessagePackFormatterFactory.Instance,
        BuiltInFormatterFactory.Instance,
    ]));

    [Fact]
    public void GenericRootAndGenericCases_Roundtrip()
    {
        var holder = new AotGenericUnionHolder
        {
            Ints = new AotShapeBox<int> { Item = 5 },
            Strings = new AotShapeBox<string> { Item = "s" },
            Column = new AotColumn<double> { Values = [0.5] },
        };
        var bytes = V4.Serialize(holder, Options);
        Assert.Equal("""[[0,[5]],[1,["s"]],[1,[[0.5]]]]""", V4.ConvertToJson(bytes));

        var back = V4.Deserialize<AotGenericUnionHolder>(bytes, Options);
        Assert.Equal(5, Assert.IsType<AotShapeBox<int>>(back.Ints).Item);
        Assert.Equal("s", Assert.IsType<AotShapeBox<string>>(back.Strings).Item);
        Assert.Equal([0.5], Assert.IsType<AotColumn<double>>(back.Column).Values!);

        // a declared case that does not fit the construction being read is a data error
        var asStrings = V4.Serialize<IAotShape<string>>(new AotShapeBox<string> { Item = "s" }, Options);
        var exception = Assert.Throws<MessagePackSerializationException>(() => V4.Deserialize<IAotShape<int>>(asStrings, Options));
        Assert.Contains("is not assignable to it", exception.Message);
    }
}
