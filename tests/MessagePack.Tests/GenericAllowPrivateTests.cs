using MessagePack.SourceGenerator.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MessagePack.Tests;

// [MessagePackObject(AllowPrivate = true)] on a generic type. The formatter of an AllowPrivate type is a class nested
// in the (partial) type, which is what reaches its private members; for a generic type that formatter is nested in
// Box<T>, generic over the buffers only, and closed through the type: Box<int>.GeneratedMessagePackFormatter<,>.
// The generator used to skip such a type (MsgPack005) and leave it to the reflection tier, which DefaultAot does not
// have. Issue 2182.
public class GenericAllowPrivateTests
{
    const string Header = """
        #nullable enable
        using System;
        using System.Collections.Generic;
        using MessagePack;

        public static class Chains
        {
            // no reflection tier in either: what answers here is a generated formatter
            public static readonly MessagePackSerializerOptions Generated = new(MessagePackFormatterFactory.Combine(
                SourceGeneratedFormatterFactory.Instance, BuiltInFormatterFactory.Instance, GenericFormatterFactory.Instance));

            public static readonly MessagePackSerializerOptions Aot = new(MessagePackFormatterFactory.DefaultAot);

            public static string Json<T>(T value, MessagePackSerializerOptions options) => MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(value, options));

            public static string Try(Func<string> run)
            {
                try
                {
                    return run();
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name;
                }
            }
        }

        """;

    [Fact]
    public void Issue2182_PrivateFieldOfAGenericClass()
    {
        const string Types = """
            [MessagePackObject]
            public partial class ClassA
            {
                [Key(0)] public ClassB<float>? value;
            }

            [MessagePackObject(AllowPrivate = true)]
            public partial class ClassB<T>
            {
                [Key(0)] private int value;

                public void Set(int v) => value = v;

                public int Get() => value;
            }

            public static class Probe
            {
                public static string Run()
                {
                    var b = new ClassB<float>();
                    b.Set(42);
                    var a = new ClassA { value = b };
                    var back = MessagePackSerializer.Deserialize<ClassA>(MessagePackSerializer.Serialize(a, Chains.Aot), Chains.Aot);
                    return Chains.Json(a, Chains.Generated) + "\n" + Chains.Json(a, Chains.Aot) + "\n" + back.value!.Get();
                }
            }
            """;

        var result = RunGenerator(Header + Types);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(["[[42]]", "[[42]]", "42"], Run(Types));
    }

    [Fact]
    public void ShapesOfGenericTypes()
    {
        var lines = Run("""
            [MessagePackObject(AllowPrivate = true)]
            public partial class Box<TItem>
            {
                [Key(0)] TItem? item;
                [Key(1)] string? name;

                public Box() { }
                public Box(TItem item, string name) { this.item = item; this.name = name; }
                public string Describe() => item + "/" + name;
            }

            [MessagePackObject(true, AllowPrivate = true)]
            public partial class Pair<TKey, TValue>
                where TKey : notnull
                where TValue : struct
            {
                TKey? key;
                TValue value;
                readonly List<TValue> history = new List<TValue>();

                public Pair() { }
                public Pair(TKey key, TValue value) { this.key = key; this.value = value; history.Add(value); }
                public string Describe() => key + "=" + value + " (" + history.Count + ")";
            }

            [MessagePackObject(AllowPrivate = true)]
            public partial struct Cell<T>
            {
                [Key(0)] T? content;

                public Cell(T content) { this.content = content; }
                public string Describe() => "" + content;
            }

            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Box<int>? Ints { get; set; }
                [Key(1)] public Box<string>? Strings { get; set; }
                [Key(2)] public Pair<string, int>? Pair { get; set; }
                [Key(3)] public Cell<Box<int>> Nested { get; set; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var holder = new Holder
                    {
                        Ints = new Box<int>(1, "a"),
                        Strings = new Box<string>("s", "b"),
                        Pair = new Pair<string, int>("k", 2),
                        Nested = new Cell<Box<int>>(new Box<int>(3, "c")),
                    };
                    var bytes = MessagePackSerializer.Serialize(holder, Chains.Aot);
                    var back = MessagePackSerializer.Deserialize<Holder>(bytes, Chains.Aot);
                    return MessagePackSerializer.ConvertToJson(bytes) + "\n"
                        + back.Ints!.Describe() + " " + back.Strings!.Describe() + " " + back.Pair!.Describe();
                }
            }
            """);
        Assert.Equal(
            [
                """[[1,"a"],["s","b"],{"key":"k","value":2,"history":[2]},[[3,"c"]]]""",
                "1/a s/b k=2 (1)",
            ],
            lines);
    }

    [Fact]
    public void InstantiationTheGeneratorDidNotSee()
    {
        // Box<Guid> appears in no serialized member: the chains that may create generic types at run time close the
        // open formatter (its type arguments are the value type's, then the buffers: it is nested in Box<T>), and
        // DefaultAot needs the instantiation declared, which is what its exception says
        var lines = Run("""
            [MessagePackObject(AllowPrivate = true)]
            public partial class Box<TItem>
            {
                [Key(0)] TItem? item;

                public Box() { }
                public Box(TItem item) { this.item = item; }
                public string Describe() => "" + item;
            }

            [MessagePackSerializable(typeof(Box<long>))]
            public partial class Declared : MessagePackFormatterFactory
            {
            }

            public static class Probe
            {
                public static string Run()
                {
                    var declared = new MessagePackSerializerOptions(MessagePackFormatterFactory.Combine(Declared.Instance, MessagePackFormatterFactory.DefaultAot));
                    return string.Join("\n",
                        Chains.Json(new Box<byte>(7), Chains.Generated),
                        MessagePackSerializer.Deserialize<Box<byte>>(new byte[] { 0x91, 0x07 }, Chains.Generated).Describe(),
                        Chains.Try(() => Chains.Json(new Box<byte>(7), Chains.Aot)),
                        Chains.Json(new Box<long>(8), declared),
                        MessagePackSerializer.Deserialize<Box<long>>(new byte[] { 0x91, 0x08 }, declared).Describe());
                }
            }
            """);
        Assert.Equal(["[7]", "7", "InvalidOperationException", "[8]", "8"], lines); // the resolver's formatter-not-found
    }

    static string[] Run(string types)
    {
        var assembly = AnalyzerTestHost.CompileAndLoad(Header + types, withGenerator: true);
        return ((string)assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null)!).Split('\n');
    }

    static GeneratorDriverRunResult RunGenerator(string source)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(source, "GenericPrivateProbe");
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees[0].Options;
        var driver = CSharpGeneratorDriver.Create([new MessagePackGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        return driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _, CancellationToken.None).GetRunResult();
    }
}
