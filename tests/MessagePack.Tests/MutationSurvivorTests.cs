using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Numerics;

namespace MessagePack.Tests;

// Contracts a plain roundtrip cannot see, found by running mutation testing (mutato 0.9.9) over 4.1.2: each of these
// could be deleted from the formatters without a test failing. The values still came back right; what was lost was the
// depth accounting, the reader's position after the value, or the comparer a collection is built on.
public class MutationSurvivorTests
{
    static readonly string[] Leaf = ["a"]; // string[] itself is one level (see DepthLimitTest)

    static MessagePackSerializerOptions Depth(int d) => MessagePackSerializerOptions.Default with { MaxDepth = d };

    // value must be a container directly around one Leaf, so it is exactly two levels deep
    static void Case<T>(List<string> bad, string name, T value)
    {
        byte[] bytes;
        try
        {
            bytes = MessagePackSerializer.Serialize(value, Depth(2));
            MessagePackSerializer.Deserialize<T>(bytes, Depth(2));
        }
        catch (Exception e) { bad.Add($"{name}: depth 2 rejected ({e.GetType().Name}: {e.Message})"); return; }

        // Enter: container + string[] is two levels
        try { MessagePackSerializer.Serialize(value, Depth(1)); bad.Add($"{name}: Serialize does not count"); } catch (MessagePackSerializationException) { }
        try { MessagePackSerializer.Deserialize<T>(bytes, Depth(1)); bad.Add($"{name}: Deserialize does not count"); } catch (MessagePackSerializationException) { }

        // Exit: siblings must not add up (a level that is not given back makes a wide graph look like a deep one)
        var siblings = new T[] { value, value, value, value, value };
        byte[]? many = null;
        try { many = MessagePackSerializer.Serialize(siblings, Depth(3)); } catch (MessagePackSerializationException) { bad.Add($"{name}: Serialize leaks depth"); }
        many ??= MessagePackSerializer.Serialize(siblings, Depth(0));
        try { MessagePackSerializer.Deserialize<T[]>(many, Depth(3)); } catch (MessagePackSerializationException) { bad.Add($"{name}: Deserialize leaks depth"); }
    }

    [Fact]
    public void EveryContainer_CountsOneLevel_AndGivesItBack()
    {
        var bad = new List<string>();
        var list = new List<string[]> { Leaf };
        var map = new Dictionary<int, string[]> { [1] = Leaf };
        Case(bad, "List", list);
        Case<IList<string[]>>(bad, "IList", list);
        Case<ICollection<string[]>>(bad, "ICollection", list);
        Case<IEnumerable<string[]>>(bad, "IEnumerable", list);
        Case<IReadOnlyList<string[]>>(bad, "IReadOnlyList", list);
        Case<IReadOnlyCollection<string[]>>(bad, "IReadOnlyCollection", list);
        Case(bad, "LinkedList", new LinkedList<string[]>(list));
        Case(bad, "Queue", new Queue<string[]>(list));
        Case(bad, "Stack", new Stack<string[]>(list));
        Case(bad, "HashSet", new HashSet<string[]>(list));
        Case<ISet<string[]>>(bad, "ISet", new HashSet<string[]>(list));
        Case<IReadOnlySet<string[]>>(bad, "IReadOnlySet", new HashSet<string[]>(list));
        Case(bad, "Collection", new Collection<string[]>(list));
        Case(bad, "ObservableCollection", new ObservableCollection<string[]>(list));
        Case(bad, "ReadOnlyCollection", new ReadOnlyCollection<string[]>(list));
        Case(bad, "ReadOnlyObservableCollection", new ReadOnlyObservableCollection<string[]>(new(list)));
        Case(bad, "ConcurrentBag", new ConcurrentBag<string[]>(list));
        Case(bad, "ConcurrentQueue", new ConcurrentQueue<string[]>(list));
        Case(bad, "ConcurrentStack", new ConcurrentStack<string[]>(list));
        Case(bad, "Memory", new Memory<string[]>([Leaf]));
        Case(bad, "ReadOnlyMemory", new ReadOnlyMemory<string[]>([Leaf]));
        Case(bad, "ArraySegment", new ArraySegment<string[]>([Leaf]));
        Case(bad, "ReadOnlySequence", new ReadOnlySequence<string[]>([Leaf]));
        Case(bad, "Dictionary", map);
        Case<IDictionary<int, string[]>>(bad, "IDictionary", map);
        Case<IReadOnlyDictionary<int, string[]>>(bad, "IReadOnlyDictionary", map);
        Case(bad, "SortedDictionary", new SortedDictionary<int, string[]>(map));
        Case(bad, "SortedList", new SortedList<int, string[]>(map));
        Case(bad, "ConcurrentDictionary", new ConcurrentDictionary<int, string[]>(map));
        Case(bad, "ReadOnlyDictionary", new ReadOnlyDictionary<int, string[]>(map));
        Case(bad, "ImmutableArray", ImmutableArray.Create(Leaf, Leaf));
        Case(bad, "ImmutableList", list.ToImmutableList());
        Case(bad, "ImmutableHashSet", list.ToImmutableHashSet());
        Case(bad, "ImmutableQueue", ImmutableQueue.CreateRange(list));
        Case(bad, "ImmutableStack", ImmutableStack.CreateRange(list));
        Case(bad, "ImmutableDictionary", map.ToImmutableDictionary());
        Case(bad, "ImmutableSortedDictionary", map.ToImmutableSortedDictionary());
        Case<IImmutableList<string[]>>(bad, "IImmutableList", list.ToImmutableList());
        Case<IImmutableDictionary<int, string[]>>(bad, "IImmutableDictionary", map.ToImmutableDictionary());
        Case(bad, "FrozenDictionary", map.ToFrozenDictionary());
        Case(bad, "FrozenSet", list.ToFrozenSet());
        Case(bad, "array2", new string[1, 1][] { { Leaf } });
        Case(bad, "array3", new string[1, 1, 1][] { { { Leaf } } });
        Case(bad, "array4", new string[1, 1, 1, 1][] { { { { Leaf } } } });
        Case(bad, "KeyValuePair", KeyValuePair.Create(1, Leaf));
        Case(bad, "ValueTuple2", (1, Leaf));
        Case(bad, "ValueTuple3", (1, 2, Leaf));
        Case(bad, "ValueTuple4", (1, 2, 3, Leaf));
        Case(bad, "ValueTuple5", (1, 2, 3, 4, Leaf));
        Case(bad, "ValueTuple6", (1, 2, 3, 4, 5, Leaf));
        Case(bad, "ValueTuple7", (1, 2, 3, 4, 5, 6, Leaf));
        Case(bad, "Tuple2", Tuple.Create(1, Leaf));
        Case(bad, "Tuple3", Tuple.Create(1, 2, Leaf));
        Assert.True(bad.Count == 0, $"{bad.Count} problems\n" + string.Join("\n", bad));
    }

    // a formatter that decodes from the unread span and forgets to advance still returns the right value, so the
    // value is followed by another one, which is what would be misread
    static void Followed<T>(List<string> bad, string name, T value, MessagePackSerializerOptions? options = null, T existing = default!)
    {
        options ??= MessagePackSerializerOptions.Default;
        try
        {
            var bytes = MessagePackSerializer.Serialize((value, 42), options);
            (T, int) back = (existing, 0);
            MessagePackSerializer.Deserialize(bytes, ref back, options);
            if (back.Item2 != 42) bad.Add($"{name}: next value read as {back.Item2}");
        }
        catch (Exception e) { bad.Add($"{name}: {e.GetType().Name}: {e.Message}"); }
    }

    [Fact]
    public void FixedSizeValues_LeaveTheReaderOnTheNextValue()
    {
        var bad = new List<string>();
        var net = MessagePackSerializerOptions.DotNetOptimized;
        byte[] five = [1, 2, 3, 4, 5];
        Followed(bad, "byte[]", five);
        Followed(bad, "byte[] populate", five, existing: new byte[5]);
        Followed(bad, "ArraySegment", new ArraySegment<byte>(five));
        Followed(bad, "ArraySegment populate", new ArraySegment<byte>(five), existing: new ArraySegment<byte>(new byte[5]));
        Followed(bad, "Memory", new Memory<byte>(five));
        Followed(bad, "Memory populate", new Memory<byte>(five), existing: new byte[5]);
        Followed(bad, "BigInteger", BigInteger.Pow(7, 90));
        Followed(bad, "Complex", new Complex(1, 2));
        Followed(bad, "Vector2", new Vector2(1, 2));
        Followed(bad, "Vector3", new Vector3(1, 2, 3));
        Followed(bad, "Vector4", new Vector4(1, 2, 3, 4));
        Followed(bad, "Quaternion", new Quaternion(1, 2, 3, 4));
        Followed(bad, "Plane", new Plane(1, 2, 3, 4));
        Followed(bad, "Matrix3x2", Matrix3x2.Identity);
        Followed(bad, "Matrix4x4", Matrix4x4.Identity);
        Followed(bad, "Guid/net", Guid.NewGuid(), net);
        Followed(bad, "decimal/net", 1.5m, net);
        Followed(bad, "DateTime/net", new DateTime(2026, 1, 1), net);
        Followed(bad, "DateTimeOffset/net", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(9)), net);
        Followed(bad, "BitArray/net", new BitArray(new[] { true, false, true }), net);
        Assert.True(bad.Count == 0, $"{bad.Count} problems\n" + string.Join("\n", bad));
    }

    // object keys (Typeless) and frozen string keys hash through StringHashComparer on every target
    [Fact]
    public void ObjectKeyedStrings_SpreadTheirHashes()
    {
        var comparer = HashFloodingResistantEqualityComparer.Get<object>()!;
        var hashes = Enumerable.Range(0, 1000).Select(i => comparer.GetHashCode("key" + i)).ToHashSet();
        Assert.True(hashes.Count > 900, $"{hashes.Count} distinct hashes for 1000 strings");
    }

    // DictionaryFormatter and HashSetFormatter are covered by HashFloodingResistantChainTests; these are the other shapes
    [Fact]
    public void EveryHashCollection_GetsTheResistantComparer()
    {
        var bad = new List<string>();
        var expected = HashFloodingResistantEqualityComparer.Get<long>();
        var map = MessagePackSerializer.Serialize(new Dictionary<long, int> { [1] = 1, [2] = 2 });
        var set = MessagePackSerializer.Serialize(new long[] { 1, 2 });
        void Check(string name, object? comparer) { if (!ReferenceEquals(expected, comparer)) bad.Add($"{name}: {comparer}"); }
        Check("ConcurrentDictionary", MessagePackSerializer.Deserialize<ConcurrentDictionary<long, int>>(map)!.Comparer);
        Check("ImmutableDictionary", MessagePackSerializer.Deserialize<ImmutableDictionary<long, int>>(map)!.KeyComparer);
        Check("IImmutableDictionary", ((ImmutableDictionary<long, int>)MessagePackSerializer.Deserialize<IImmutableDictionary<long, int>>(map)!).KeyComparer);
        Check("FrozenDictionary", MessagePackSerializer.Deserialize<FrozenDictionary<long, int>>(map)!.Comparer);
        Check("IReadOnlySet", ((HashSet<long>)MessagePackSerializer.Deserialize<IReadOnlySet<long>>(set)!).Comparer);
        Check("IImmutableSet", ((ImmutableHashSet<long>)MessagePackSerializer.Deserialize<IImmutableSet<long>>(set)!).KeyComparer);
        var inner = typeof(ReadOnlyDictionary<long, int>).GetField("m_dictionary", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(MessagePackSerializer.Deserialize<ReadOnlyDictionary<long, int>>(map));
        Check("ReadOnlyDictionary", ((Dictionary<long, int>)inner!).Comparer);
        Assert.True(bad.Count == 0, $"{bad.Count} problems\n" + string.Join("\n", bad));
    }

    // the formatter reports it itself: not an ArgumentNullException out of the collection, wrapped or not
    [Fact]
    public void NilMapKey_IsADataError()
    {
        var bad = new List<string>();
        byte[] nilKey = [0x81, 0xC0, 0x01];
        void Check<T>(string name)
        {
            try { MessagePackSerializer.Deserialize<T>(nilKey); bad.Add($"{name}: accepted"); }
            catch (MessagePackSerializationException e) when (e.InnerException is null) { }
            catch (Exception e) { bad.Add($"{name}: {e.GetType().Name} <- {e.InnerException?.GetType().Name}"); }
        }
        Check<Dictionary<Uri, int>>("Dictionary");
        Check<IDictionary<Uri, int>>("IDictionary");
        Check<SortedList<string, int>>("SortedList");
        Check<SortedDictionary<string, int>>("SortedDictionary");
        Check<OrderedDictionary<string, int>>("OrderedDictionary");
        Check<ImmutableSortedDictionary<string, int>>("ImmutableSortedDictionary");
        Assert.True(bad.Count == 0, $"{bad.Count} problems\n" + string.Join("\n", bad));
    }

    [Fact]
    public void Json_Float32AndStr8()
    {
        Assert.Equal("1.5", MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(1.5f)));
        var s = new string('a', 100);
        Assert.Equal($"\"{s}\"", MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(s)));
    }
}
