using MessagePack;
using Xunit;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

// A collection expression assigned to IReadOnlyList<T>, IReadOnlyCollection<T> or IEnumerable<T> is an instance of a type
// the compiler synthesizes into the user's assembly (<>z__ReadOnlyArray<T>, <>z__ReadOnlySingleElementList<T>,
// <>z__ReadOnlyList<T>): not visible, no usable constructor, no members. The runtime-type paths (an object slot,
// Serialize(value.GetType(), ...), which is how the SignalR hub protocol writes an argument, and Typeless) serialize
// such a value as the IReadOnlyList<T> it implements. Issue 2216: the Default chain threw "not found", and a chain with
// the contractless tier wrote an empty map.
public class CollectionExpressionRuntimeTypeTests
{
    static readonly MessagePackSerializerOptions Contractless = new(MessagePackFormatterFactory.Default.WithContractless());

    static readonly MessagePackSerializerOptions Typeless = new(new MessagePackFormatterResolver(
        MessagePackFormatterFactory.Default.WithContractless().WithTypeless(TypelessTypeLoader.AllowedTypes(typeof(IReadOnlyList<int>), typeof(InternalList)))));

    [MessagePackObject]
    public class Slot
    {
        [Key(0)] public object? Value { get; set; }
    }

    [MessagePackObject]
    public class Item
    {
        [Key(0)] public int Id { get; set; }
    }

    // a list type of the user's own that is not visible either: it has a constructor, the chain serves it as itself,
    // and the rule for compiler-synthesized lists must leave it alone
    internal sealed class InternalList : List<int>
    {
    }

    public static IEnumerable<object[]> Lists()
    {
        IReadOnlyList<int> single = [7];
        IReadOnlyList<int> several = [1, 2, 3];
        int[] source = [4, 5];
        IReadOnlyList<int> spread = [.. source, 6];
        IReadOnlyCollection<int> collection = [1, 2, 3];
        IEnumerable<int> enumerable = [1, 2, 3];
        yield return ["single element", single, new[] { 7 }];
        yield return ["several elements", several, new[] { 1, 2, 3 }];
        yield return ["spread", spread, new[] { 4, 5, 6 }];
        yield return ["IReadOnlyCollection target", collection, new[] { 1, 2, 3 }];
        yield return ["IEnumerable target", enumerable, new[] { 1, 2, 3 }];
    }

    [Theory]
    [MemberData(nameof(Lists))]
    public void SerializesAsItsList_FromRuntimeTypePaths(string shape, object value, int[] elements)
    {
        _ = shape;
        Assert.False(value.GetType().IsVisible); // the premise: a type the compiler synthesized

        foreach (var options in new[] { MessagePackSerializerOptions.Default, Contractless })
        {
            var expected = V4.Serialize(elements, options);

            // the value itself, by its runtime type
            Assert.Equal(expected, V4.Serialize<object>(value, options));
            Assert.Equal(expected, V4.Serialize(value.GetType(), value, options));

            // in an object-typed member
            var slot = V4.Serialize(new Slot { Value = value }, options);
            Assert.Equal(V4.Serialize(new Slot { Value = elements }, options), slot);
            Assert.Equal(elements, V4.Deserialize<int[][]>(slot, options)![0]);
        }
    }

    [Fact]
    public void ElementsGoThroughTheirOwnFormatters()
    {
        IReadOnlyList<string?> strings = ["a", null, "c"];
        Assert.Equal(V4.Serialize(new[] { "a", null, "c" }), V4.Serialize(strings.GetType(), strings));

        IReadOnlyList<Item> items = [new Item { Id = 1 }, new Item { Id = 2 }];
        var bytes = V4.Serialize<object>(items);
        Assert.Equal("[[1],[2]]", V4.ConvertToJson(bytes));
        Assert.Equal([1, 2], V4.Deserialize<Item[]>(bytes)!.Select(static x => x.Id));
    }

    [Fact]
    public void Typeless_NamesTheListInterface_NotTheSynthesizedType()
    {
        IReadOnlyList<int> value = [1, 2, 3];
        var bytes = V4.Serialize<object>(value, Typeless);
        Assert.DoesNotContain("z__", System.Text.Encoding.UTF8.GetString(bytes));
        var back = Assert.IsAssignableFrom<IReadOnlyList<int>>(V4.Deserialize<object>(bytes, Typeless));
        Assert.Equal([1, 2, 3], back);
    }

    [Fact]
    public void ANonVisibleListOfTheUsersOwn_IsStillServedAsItself()
    {
        var list = new InternalList { 1, 2, 3 };
        Assert.False(list.GetType().IsVisible);
        Assert.Equal(V4.Serialize(new[] { 1, 2, 3 }), V4.Serialize<object>(list));
        Assert.IsType<InternalList>(V4.Deserialize<object>(V4.Serialize<object>(list, Typeless), Typeless));
    }
}
