using MessagePack;
using Xunit;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

// A public collection closed over a non-public type (Dictionary<string, InternalEnum>, List<InternalDto>) is not
// visible, and it lives in the core library like a LINQ iterator does. 4.1.0 took it for one on the runtime-type paths
// (an object slot, Serialize(value.GetType(), ...) and Deserialize(type, ...), which is how the SignalR hub protocol
// writes and binds an argument, and Typeless): the dictionary went out as an array of pairs instead of a map, 4.0.0's
// map could not be read back by type, and Deserialize(typeof(List<InternalDto>), ...) returned an array. The bytes
// below are what 4.0.0 writes.
public class NonPublicTypeArgumentRuntimeTypeTests
{
    internal enum Rating
    {
        None = 0,
        Five = 5,
    }

    [MessagePackObject]
    internal sealed class Entry
    {
        [Key(0)] public int X { get; set; }
    }

    [MessagePackObject]
    public class Slot
    {
        [Key(0)] public object? Value { get; set; }
    }

    static readonly byte[] ScoreMap = Convert.FromHexString("81A573636F726505"); // {"score":5}
    static readonly byte[] ScorePairs = Convert.FromHexString("9192A573636F726505"); // [["score",5]], what 4.1.0 wrote

    static Dictionary<string, Rating> Scores() => new() { ["score"] = (Rating)5 };

    [Fact]
    public void ADictionaryOverAnInternalType_IsAMap_ThroughEveryWriteEntry()
    {
        var value = Scores();
        Assert.False(value.GetType().IsVisible);

        Assert.Equal(ScoreMap, V4.Serialize(value));
        Assert.Equal(ScoreMap, V4.Serialize<object>(value));
        Assert.Equal(ScoreMap, V4.Serialize(value.GetType(), value));
        Assert.Equal(V4.Serialize(new Slot { Value = new Dictionary<string, int> { ["score"] = 5 } }), V4.Serialize(new Slot { Value = value }));
    }

    [Fact]
    public void TheMap400Wrote_ReadsBackByType_AsTheDictionary()
    {
        var back = Assert.IsType<Dictionary<string, Rating>>(V4.Deserialize(typeof(Dictionary<string, Rating>), ScoreMap));
        Assert.Equal((Rating)5, back["score"]);
        Assert.Equal(ScoreMap, V4.Serialize(back.GetType(), back));
    }

    [Fact]
    public void ThePairs410Wrote_AreAnArrayOfPairs_ToWhoeverReadsThemAsOne()
    {
        // the first byte tells the two apart: an array header here, a map header in what every other version writes
        Assert.ThrowsAny<MessagePackSerializationException>(() => V4.Deserialize<Dictionary<string, Rating>>(ScorePairs));
        var pairs = V4.Deserialize<KeyValuePair<string, Rating>[]>(ScorePairs)!;
        Assert.Equal((Rating)5, new Dictionary<string, Rating>(pairs)["score"]);
    }

    public static IEnumerable<object[]> Collections()
    {
        yield return ["List", new List<Rating> { (Rating)5 }, "9105"];
        yield return ["HashSet", new HashSet<Rating> { (Rating)5 }, "9105"];
        yield return ["Queue", new Queue<Rating>([(Rating)5]), "9105"];
        yield return ["List of an internal object", new List<Entry> { new() { X = 2 } }, "919102"];
        yield return ["Dictionary to an internal object", new Dictionary<int, Entry> { [1] = new() { X = 2 } }, "81019102"];
        yield return ["Dictionary keyed by an internal enum", new Dictionary<Rating, string> { [(Rating)5] = "a" }, "8105A161"];
    }

    [Theory]
    [MemberData(nameof(Collections))]
    public void ACollectionOverAnInternalType_KeepsItsFormAndItsType(string shape, object value, string hex400)
    {
        var type = value.GetType();
        Assert.False(type.IsVisible, shape);
        var expected = Convert.FromHexString(hex400);

        Assert.True(expected.AsSpan().SequenceEqual(V4.Serialize<object>(value)), $"{shape}: Serialize<object>");
        Assert.True(expected.AsSpan().SequenceEqual(V4.Serialize(type, value)), $"{shape}: Serialize(Type)");

        // asked back by its type, it is that type (4.1.0 returned an array)
        var back = V4.Deserialize(type, expected);
        Assert.True(back?.GetType() == type, $"{shape}: Deserialize(Type) returned {back?.GetType()}");
        Assert.True(expected.AsSpan().SequenceEqual(V4.Serialize(type, back)), $"{shape}: written again");
    }

    [Fact]
    public void Typeless_NamesTheCollection_AndReturnsIt()
    {
        var typeless = new MessagePackSerializerOptions(new MessagePackFormatterResolver(
            MessagePackFormatterFactory.Default.WithTypeless(TypelessTypeLoader.AllowedTypes(typeof(Dictionary<string, Rating>), typeof(List<Rating>)))));

        var dictionary = Assert.IsType<Dictionary<string, Rating>>(V4.Deserialize<object>(V4.Serialize<object>(Scores(), typeless), typeless));
        Assert.Equal((Rating)5, dictionary["score"]);
        Assert.Equal([(Rating)5], Assert.IsType<List<Rating>>(V4.Deserialize<object>(V4.Serialize<object>(new List<Rating> { (Rating)5 }, typeless), typeless)));
    }

    [Fact]
    public void ALazySequenceOverAnInternalType_IsStillItsElements()
    {
        // what 4.1.0 set out to do stays: an iterator is nobody's declaration whatever its element type is
        var source = new List<Rating> { Rating.None, (Rating)5 };
        IEnumerable<Rating> lazy = source.Where(static x => x != Rating.None);
        Assert.False(lazy.GetType().IsVisible);
        Assert.Equal(Convert.FromHexString("9105"), V4.Serialize<object>(lazy));
        Assert.Equal(Convert.FromHexString("9105"), V4.Serialize(lazy.GetType(), lazy));

        IReadOnlyList<Rating> expression = [(Rating)5];
        Assert.Equal(Convert.FromHexString("9105"), V4.Serialize<object>(expression));
    }
}
