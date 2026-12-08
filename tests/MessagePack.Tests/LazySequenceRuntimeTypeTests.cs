using System.Collections;
using MessagePack;
using Xunit;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

// A lazy sequence (a LINQ result, a yield iterator) is an instance of a type nobody names: an iterator class of
// System.Linq, or a state machine the compiler synthesizes. On the runtime-type paths (an object slot,
// Serialize(value.GetType(), ...), which is how the SignalR hub protocol writes an argument, and Typeless) the Default
// chain threw "not found" for it, and a chain with the contractless tier took it for an object without members and
// wrote an empty map: the elements were gone without a word. Such a value is serialized as the IEnumerable<T> it is.
public class LazySequenceRuntimeTypeTests
{
    static readonly MessagePackSerializerOptions Contractless = new(MessagePackFormatterFactory.Default.WithContractless());

    static readonly MessagePackSerializerOptions Typeless = new(new MessagePackFormatterResolver(
        MessagePackFormatterFactory.Default.WithContractless().WithTypeless(TypelessTypeLoader.AllowedTypes(typeof(IEnumerable<int>), typeof(IReadOnlyList<int>)))));

    [MessagePackObject]
    public class Slot
    {
        [Key(0)] public object? Value { get; set; }
    }

    static IEnumerable<int> Yielded()
    {
        yield return 1;
        yield return 2;
        yield return 3;
    }

    public static IEnumerable<object[]> Sequences()
    {
        int[] array = [3, 1, 2];
        var list = new List<int> { 3, 1, 2 };
        var dictionary = new Dictionary<int, string> { [1] = "a", [2] = "b" };
        yield return ["Where over an array", array.Where(static x => x > 1)];
        yield return ["Where over a list", list.Where(static x => x > 1)];
        yield return ["Select over an array", array.Select(static x => x * 2)];
        yield return ["Select over a list", list.Select(static x => x * 2)];
        yield return ["Where then Select", array.Where(static x => x > 1).Select(static x => x * 2)];
        yield return ["Range", Enumerable.Range(1, 3)];
        yield return ["Repeat", Enumerable.Repeat(7, 2)];
        yield return ["OrderBy", array.OrderBy(static x => x)];
        yield return ["Take", array.Take(2)];
        yield return ["Skip", list.Skip(1)];
        yield return ["Distinct", array.Distinct()];
        yield return ["Concat", array.Concat(list)];
        yield return ["Reverse", array.AsEnumerable().Reverse()];
        yield return ["Append", array.Append(4)];
        yield return ["Cast", new ArrayList { 1, 2 }.Cast<int>()];
        yield return ["OfType", new object[] { 1, "x", 2 }.OfType<int>()];
        yield return ["dictionary keys filtered", dictionary.Keys.Where(static x => x > 1)];
        yield return ["a yield iterator", Yielded()];
    }

    [Theory]
    [MemberData(nameof(Sequences))]
    public void SerializesAsItsElements_FromRuntimeTypePaths(string shape, IEnumerable<int> value)
    {
        if (value.GetType().IsVisible)
        {
            return; // this runtime returns a public type for the operator (an array, a List): nothing to view
        }
        var elements = value.ToArray();

        foreach (var options in new[] { MessagePackSerializerOptions.Default, Contractless })
        {
            var expected = V4.Serialize(elements, options);

            Assert.True(expected.AsSpan().SequenceEqual(V4.Serialize<object>(value, options)), $"{shape}: Serialize<object> ({value.GetType().Name})");
            Assert.True(expected.AsSpan().SequenceEqual(V4.Serialize(value.GetType(), value, options)), $"{shape}: Serialize(Type) ({value.GetType().Name})");

            var slot = V4.Serialize(new Slot { Value = value }, options);
            Assert.True(V4.Serialize(new Slot { Value = elements }, options).AsSpan().SequenceEqual(slot), $"{shape}: object member ({value.GetType().Name})");
        }
    }

    [Fact]
    public void ElementsGoThroughTheirOwnFormatters()
    {
        IEnumerable<string?> strings = new[] { "a", null, "c" }.Where(static x => x != "b");
        Assert.Equal(V4.Serialize(new[] { "a", null, "c" }), V4.Serialize<object>(strings));

        IEnumerable<int[]> chunks = new[] { 1, 2, 3 }.Chunk(2);
        Assert.Equal("[[1,2],[3]]", V4.ConvertToJson(V4.Serialize<object>(chunks)));
    }

    [Fact]
    public void Typeless_NamesTheSequenceInterface_NotTheIterator()
    {
        IEnumerable<int> value = new[] { 3, 1, 2 }.Where(static x => x > 1);
        var bytes = V4.Serialize<object>(value, Typeless);
        Assert.DoesNotContain("Iterator", System.Text.Encoding.UTF8.GetString(bytes));
        var back = Assert.IsAssignableFrom<IEnumerable<int>>(V4.Deserialize<object>(bytes, Typeless));
        Assert.Equal([3, 2], back);
    }

    // a sequence type of the application that is not visible is the application's own declaration: it is served, or
    // refused, as before, and its members under the contractless tier are still its members
    internal sealed class Page : IEnumerable<int>
    {
        public int Total { get; set; }

        public IEnumerator<int> GetEnumerator() => Enumerable.Range(1, Total).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void ANonVisibleSequenceOfTheUsersOwn_IsNotTouched()
    {
        Assert.Equal("""{"Total":3}""", V4.ConvertToJson(V4.Serialize<object>(new Page { Total = 3 }, Contractless)));
        Assert.ThrowsAny<Exception>(() => V4.Serialize<object>(new Page { Total = 3 }));
    }

    [Fact]
    public void AGrouping_IsNotFlattenedIntoItsElements()
    {
        // a grouping is a key and its elements: writing the elements alone would drop the key, which is the kind of
        // silent loss this view exists to end. It is left as it was.
        object grouping = new[] { 1, 2, 3 }.GroupBy(static x => x % 2).First();
        Assert.False(grouping.GetType().IsVisible);
        var written = Record.Exception(() => V4.Serialize(grouping));
        if (written is null)
        {
            Assert.NotEqual(V4.Serialize(new[] { 1, 3 }), V4.Serialize(grouping));
        }
    }
}
