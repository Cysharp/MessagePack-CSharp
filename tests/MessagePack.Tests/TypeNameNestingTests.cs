#pragma warning disable CS0618 // TypeFormatterFactory and LoadAnyType are the opt-in, [Obsolete]-gated paths these tests are about

namespace MessagePack.Tests;

// The 1024-character cap on a payload-provided type name bounds how long Type.GetType parses, not what it builds:
// the runtime creates one type per array, pointer or by-ref modifier and never unloads it. 500 nested arrays fit in
// the cap, and that one name kept about 32 MB (.NET 9); 32 keep about 80 KB. TypeFormatter and LoadAnyType count the
// modifiers (up to 32) and the bracket depth (up to 64) before the name reaches the runtime.
public class TypeNameNestingTests
{
    static readonly MessagePackSerializerOptions TypeOptions = new(
        new MessagePackFormatterResolver([new TypeFormatterFactory(), MessagePackFormatterFactory.Default]));

    static readonly MessagePackSerializerOptions TypelessOptions = new(
        new MessagePackFormatterResolver([MessagePackFormatterFactory.Default.WithContractless().WithTypeless(TypelessTypeLoader.LoadAnyType())]));

    static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    // the name as the TypeFormatter's wire form: a plain str
    static Type? ReadType(string name)
        => MessagePackSerializer.Deserialize<Type>(MessagePackSerializer.Serialize(name), TypeOptions);

    // ext(100) { str8 typeName, nil }
    static byte[] TypelessPayload(string typeName)
    {
        var name = System.Text.Encoding.UTF8.GetBytes(typeName);
        return [0xc7, (byte)(name.Length + 3), 0x64, 0xd9, (byte)name.Length, .. name, 0xc0];
    }

    [Theory]
    [InlineData("[]", 33)]
    [InlineData("[,]", 33)]
    [InlineData("[*]", 17)] // counts as two modifiers
    [InlineData("[ ]", 33)]
    [InlineData("[\t]", 33)]
    [InlineData("*", 33)]
    [InlineData("&", 33)]
    [InlineData("[]", 500)] // 1,012 characters: inside the length cap
    public void DeeplyNestedModifiers_AreRefused(string modifier, int count)
    {
        var name = "System.Int32" + Repeat(modifier, count);
        Assert.True(name.Length <= 1024);

        var ex = Assert.Throws<MessagePackSerializationException>(() => ReadType(name));
        Assert.Contains("modifiers", ex.Message);
        ex = Assert.Throws<MessagePackSerializationException>(() => TypelessTypeLoader.LoadAnyType().LoadType(name));
        Assert.Contains("modifiers", ex.Message);
    }

    [Theory]
    [InlineData("System.Lazy`1[[", "]]", 33)] // the assembly-qualified spelling opens two brackets per level
    [InlineData("System.Lazy`1[", "]", 65)]
    public void DeeplyNestedGenericArguments_AreRefused(string open, string close, int levels)
    {
        var name = Repeat(open, levels) + "System.Int32" + Repeat(close, levels);
        Assert.True(name.Length <= 1024);

        var ex = Assert.Throws<MessagePackSerializationException>(() => ReadType(name));
        Assert.Contains("brackets", ex.Message);
        ex = Assert.Throws<MessagePackSerializationException>(() => TypelessTypeLoader.LoadAnyType().LoadType(name));
        Assert.Contains("brackets", ex.Message);
    }

    [Fact]
    public void ClosingBracketsFirst_DoNotBuyDepth()
    {
        // the count never goes below zero, so brackets closed before any was opened leave no room for more nesting
        var name = Repeat("]", 100) + Repeat("System.Lazy`1[[", 33) + "System.Int32" + Repeat("]]", 33);
        var ex = Assert.Throws<MessagePackSerializationException>(() => ReadType(name));
        Assert.Contains("brackets", ex.Message);
    }

    [Fact]
    public void Typeless_RefusesADeeplyNestedNameInAPayload()
    {
        var ex = Assert.Throws<MessagePackSerializationException>(
            () => MessagePackSerializer.Deserialize<object?>(TypelessPayload("System.Int32" + Repeat("[]", 33)), TypelessOptions));
        Assert.Contains("modifiers", ex.ToString());
    }

    [Fact]
    public void OrdinaryNestedTypes_AreRead()
    {
        var deepestArray = typeof(int);
        for (var i = 0; i < 32; i++)
        {
            deepestArray = deepestArray.MakeArrayType();
        }

        Type[] types =
        [
            typeof(int[][]),
            typeof(int[,,]),
            typeof(Dictionary<string, List<int[][]>>[]),
            typeof(int).MakePointerType().MakeArrayType(),
            typeof(int).MakeArrayType(1), // "System.Int32[*]"
            deepestArray,
        ];
        foreach (var type in types)
        {
            Assert.Same(type, MessagePackSerializer.Deserialize<Type>(MessagePackSerializer.Serialize(type, TypeOptions), TypeOptions));
        }

        // at the limits: 32 modifiers, 64 brackets
        Assert.Same(deepestArray, ReadType("System.Int32" + Repeat("[]", 32)));
        Assert.Same(deepestArray, TypelessTypeLoader.LoadAnyType().LoadType("System.Int32" + Repeat("[ ]", 32)));
        var lazy = typeof(int);
        for (var i = 0; i < 32; i++)
        {
            lazy = typeof(Lazy<>).MakeGenericType(lazy);
        }
        Assert.Same(lazy, ReadType(Repeat("System.Lazy`1[[", 32) + "System.Int32" + Repeat("]]", 32)));
        Assert.Same(lazy, TypelessTypeLoader.LoadAnyType().LoadType(Repeat("System.Lazy`1[[", 32) + "System.Int32" + Repeat("]]", 32)));

        // and through the typeless reader, where the named type is the type of a value
        var payload = MessagePackSerializer.Serialize<object?>(new int[][] { [1, 2], [3] }, TypelessOptions);
        var jagged = Assert.IsType<int[][]>(MessagePackSerializer.Deserialize<object?>(payload, TypelessOptions));
        Assert.Equal([3], jagged[1]);
    }
}
