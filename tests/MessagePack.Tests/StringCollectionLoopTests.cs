using SerializerFoundation;

namespace MessagePack.Tests;

// string[], List<string> and Dictionary<string, V> (V: string, int, long, double, bool) run loops of their own when
// their element formatters are the built-in ones (Formatters/StringCollectionLoops.cs). The bytes and the values are those of the
// loops that call the formatter for every element, a formatter put in place of a built-in one is still the one called,
// and what the read loops promise besides (the reused instance, the comparer, the errors of the data) holds.
public class StringCollectionLoopTests
{
    // a string formatter of the user's: "!" in front of every string on the wire
    static MessagePackSerializerOptions MarkedStrings() => new(new MessagePackFormatterResolver(
        [new LoopTestStringFormatterFactory(), MessagePackFormatterFactory.Default]));

    // an int formatter of the user's: the int negated on the wire
    static MessagePackSerializerOptions NegatedInts() => new(new MessagePackFormatterResolver(
        [new LoopTestInt32FormatterFactory(), MessagePackFormatterFactory.Default]));

    static readonly string?[] Strings = ["", "a", null, "hello", "こんにちは", new string('x', 40), new string('あ', 300), "😀"];

    // what the per-element loop writes: the header, then each element as a value of its own
    static byte[] Expected<T>(int headerCount, bool map, IEnumerable<T> parts)
    {
        var bytes = new List<byte>();
        if (headerCount <= 15)
        {
            bytes.Add((byte)((map ? 0x80 : 0x90) | headerCount));
        }
        else
        {
            bytes.AddRange([(byte)(map ? 0xde : 0xdc), (byte)(headerCount >> 8), (byte)headerCount]);
        }
        foreach (var part in parts)
        {
            bytes.AddRange(part switch
            {
                string s => MessagePackSerializer.Serialize<string?>(s),
                null => MessagePackSerializer.Serialize<string?>(null),
                int i => MessagePackSerializer.Serialize(i),
                long l => MessagePackSerializer.Serialize(l),
                double d => MessagePackSerializer.Serialize(d),
                bool b => MessagePackSerializer.Serialize(b),
                _ => throw new InvalidOperationException(),
            });
        }
        return bytes.ToArray();
    }

    [Fact]
    public void StringArray_AndList_BytesAndValues()
    {
        foreach (var count in new[] { 0, 1, 8, 16, 17, 100 })
        {
            var array = Enumerable.Range(0, count).Select(static i => Strings[i % Strings.Length]).ToArray();
            var expected = Expected(count, map: false, array.Cast<object?>());

            var written = MessagePackSerializer.Serialize(array);
            Assert.Equal(expected, written);
            Assert.Equal(array, MessagePackSerializer.Deserialize<string?[]>(written));

            var list = array.ToList();
            Assert.Equal(expected, MessagePackSerializer.Serialize(list));
            Assert.Equal(list, MessagePackSerializer.Deserialize<List<string?>>(written));
        }
        Assert.Equal([0xc0], MessagePackSerializer.Serialize<string[]?>(null));
        Assert.Null(MessagePackSerializer.Deserialize<string[]?>([0xc0]));
        Assert.Null(MessagePackSerializer.Deserialize<List<string>?>([0xc0]));
    }

    [Fact]
    public void StringKeyedDictionaries_BytesAndValues()
    {
        foreach (var count in new[] { 0, 1, 15, 16, 200 })
        {
            Check(count, static i => i % 5 == 4 ? null : "v" + i);
            Check(count, static i => i * 1_000_003 - 7);
            Check(count, static i => (long)i << 40);
            Check(count, static i => i / 3.0);
            Check(count, static i => i % 3 == 0);
        }

        static void Check<TValue>(int count, Func<int, TValue> valueAt)
        {
            var map = new Dictionary<string, TValue>();
            for (int i = 0; i < count; i++) map["key" + i + (i % 7 == 0 ? "あ" : "")] = valueAt(i);
            var expected = Expected(count, map: true, map.SelectMany(static kv => new object?[] { kv.Key, kv.Value }));

            var written = MessagePackSerializer.Serialize(map);
            Assert.Equal(expected, written);
            var read = MessagePackSerializer.Deserialize<Dictionary<string, TValue>>(written)!;
            Assert.Equal(map.Count, read.Count);
            foreach (var (key, value) in map) Assert.Equal(value, read[key]);
        }
    }

    // a formatter of the user's for the element type is the one called, by the collection formatters too
    [Fact]
    public void AFormatterOfTheUsers_IsStillCalled()
    {
        var marked = MarkedStrings();
        string[] array = ["a", "bc"];
        byte[] markedArray = [0x92, 0xa2, (byte)'!', (byte)'a', 0xa3, (byte)'!', (byte)'b', (byte)'c'];
        Assert.Equal(markedArray, MessagePackSerializer.Serialize(array, marked));
        Assert.Equal(markedArray, MessagePackSerializer.Serialize(array.ToList(), marked));
        Assert.Equal(array, MessagePackSerializer.Deserialize<string[]>(markedArray, marked));
        Assert.Equal(array, MessagePackSerializer.Deserialize<List<string>>(markedArray, marked));
        var reused = new string[2];
        var into = reused;
        MessagePackSerializer.Deserialize(markedArray, ref into, marked);
        Assert.Same(reused, into);
        Assert.Equal(array, into);

        // keys and values, in a map
        byte[] markedMap = [0x81, 0xa2, (byte)'!', (byte)'k', 0xa2, (byte)'!', (byte)'v'];
        Assert.Equal(markedMap, MessagePackSerializer.Serialize(new Dictionary<string, string> { ["k"] = "v" }, marked));
        Assert.Equal("v", MessagePackSerializer.Deserialize<Dictionary<string, string>>(markedMap, marked)!["k"]);
        byte[] markedIntMap = [0x81, 0xa2, (byte)'!', (byte)'k', 0x05];
        Assert.Equal(markedIntMap, MessagePackSerializer.Serialize(new Dictionary<string, int> { ["k"] = 5 }, marked));
        Assert.Equal(5, MessagePackSerializer.Deserialize<Dictionary<string, int>>(markedIntMap, marked)!["k"]);

        // the built-in key formatter with a value formatter of the user's
        var negated = NegatedInts();
        byte[] negatedMap = [0x81, 0xa1, (byte)'k', 0xfb];
        Assert.Equal(negatedMap, MessagePackSerializer.Serialize(new Dictionary<string, int> { ["k"] = 5 }, negated));
        Assert.Equal(5, MessagePackSerializer.Deserialize<Dictionary<string, int>>(negatedMap, negated)!["k"]);
    }

    [Fact]
    public void Populate_ReusesTheInstance()
    {
        var bytes = MessagePackSerializer.Serialize(new[] { "a", "b", "c" });

        var sameLength = new string?[] { "x", "y", "z" };
        var array = sameLength;
        MessagePackSerializer.Deserialize(bytes, ref array);
        Assert.Same(sameLength, array);
        Assert.Equal(["a", "b", "c"], array);

        var otherLength = new string?[] { "x" };
        array = otherLength;
        MessagePackSerializer.Deserialize(bytes, ref array);
        Assert.NotSame(otherLength, array);
        Assert.Equal(["a", "b", "c"], array);

        foreach (var before in new[] { 0, 2, 3, 5 })
        {
            var existing = Enumerable.Range(0, before).Select(static i => "old" + i).ToList();
            var list = existing;
            MessagePackSerializer.Deserialize(bytes, ref list);
            Assert.Same(existing, list);
            Assert.Equal(["a", "b", "c"], list);
        }

        var mapBytes = MessagePackSerializer.Serialize(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 });
        var existingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["stale"] = 9 };
        var map = existingMap;
        MessagePackSerializer.Deserialize(mapBytes, ref map);
        Assert.Same(existingMap, map);
        Assert.Equal(2, map!.Count);
        Assert.Equal(1, map["A"]); // the caller's comparer is kept
    }

    // the read loop builds the dictionary the per-element loop builds: the same comparer
    [Fact]
    public void Dictionary_ComparerIsThePerElementLoops()
    {
        var bytes = MessagePackSerializer.Serialize(new Dictionary<string, int> { ["a"] = 1 });
        foreach (var resistant in new[] { true, false })
        {
            var options = new MessagePackSerializerOptions(new MessagePackFormatterResolver([MessagePackFormatterFactory.Default]) { HashFloodingResistant = resistant });
            var byLoop = MessagePackSerializer.Deserialize<Dictionary<string, int>>(bytes, options)!;
            var perElement = MessagePackSerializer.Deserialize<Dictionary<string, short>>(bytes, options)!; // short is not a value the loops take
            Assert.Equal(perElement.Comparer.GetType(), byLoop.Comparer.GetType());
            var strings = MessagePackSerializer.Deserialize<Dictionary<string, string>>(MessagePackSerializer.Serialize(new Dictionary<string, string> { ["a"] = "b" }), options)!;
            Assert.Equal(perElement.Comparer.GetType(), strings.Comparer.GetType());
        }
    }

    [Fact]
    public void ErrorsOfTheData()
    {
        // a nil key, a key twice
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<Dictionary<string, int>>([0x81, 0xc0, 0x01]));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<Dictionary<string, string>>([0x81, 0xc0, 0xa1, (byte)'v']));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<Dictionary<string, int>>([0x82, 0xa1, (byte)'k', 0x01, 0xa1, (byte)'k', 0x02]));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<Dictionary<string, string>>([0x82, 0xa1, (byte)'k', 0xa1, (byte)'v', 0xa1, (byte)'k', 0xa1, (byte)'w']));

        // an element or a value of another type, and the data ending inside the collection
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<string[]>([0x92, 0xa1, (byte)'a', 0x01]));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<List<string>>([0x92, 0xa1, (byte)'a', 0x01]));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<Dictionary<string, int>>([0x81, 0xa1, (byte)'k', 0xa1, (byte)'v']));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<Dictionary<string, bool>>([0x81, 0xa1, (byte)'k', 0x01]));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<string[]>([0x93, 0xa1, (byte)'a']));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<Dictionary<string, long>>([0x82, 0xa1, (byte)'k', 0x01]));

        // a header that claims more elements than the message has bytes
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<string[]>([0xdd, 0x7f, 0xff, 0xff, 0xff, 0xa1, (byte)'a']));
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<List<string>>([0xdd, 0x7f, 0xff, 0xff, 0xff, 0xa1, (byte)'a']));
    }
}

public sealed class LoopTestStringFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, string?>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, string? value)
    {
        buffer.WriteString(value is null ? null : "!" + value);
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref string? value)
    {
        var read = buffer.ReadString();
        if (read is not null && !read.StartsWith('!'))
        {
            throw new MessagePackSerializationException("a string without the mark: the user's formatter did not write it");
        }
        value = read?.Substring(1);
    }
}

public sealed partial class LoopTestStringFormatterFactory : MessagePackFormatterFactory
{
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type) =>
        type == typeof(string) ? new LoopTestStringFormatter<TWriteBuffer, TReadBuffer>() : null;
}

public sealed class LoopTestInt32Formatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, int>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, int value)
    {
        buffer.WriteInt32(-value);
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref int value)
    {
        value = -buffer.ReadInt32();
    }
}

public sealed partial class LoopTestInt32FormatterFactory : MessagePackFormatterFactory
{
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type) =>
        type == typeof(int) ? new LoopTestInt32Formatter<TWriteBuffer, TReadBuffer>() : null;
}
