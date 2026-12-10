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
                List<TValue> history = new List<TValue>(); // (readonly: see AKeyedReadonlyFieldWithoutAConstructorParameter)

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

    [Fact]
    public void AKeyedReadonlyFieldWithoutAConstructorParameter_StaysWithTheReflectionTier()
    {
        // 4.0.0 left every generic AllowPrivate type to the reflection tier, which assigns a readonly field. 4.1.0
        // generated the formatter, which cannot: it read past the field (MsgPack007 said so, as a warning), the value
        // stayed at its initializer, and writing the object again stored the initializer. The input is fixed and
        // differs from the initializer on purpose: a round trip of what this side wrote would not notice.
        const string Types = """
            [MessagePackObject(AllowPrivate = true)]
            public partial class Holder<T>
            {
                [Key(0)] private readonly int value = 3;

                public int Get() => value;
            }

            // the same field bound to a constructor parameter is within what generated code does
            [MessagePackObject(AllowPrivate = true)]
            public partial class Bound<T>
            {
                [Key(0)] private readonly int value = 3;

                public Bound(int value) { this.value = value; }

                public int Get() => value;
            }

            [MessagePackObject]
            public class Outer
            {
                [Key(0)] public Holder<string>? Holder { get; set; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var input = new byte[] { 0x91, 0x2A };
                    var holder = MessagePackSerializer.Deserialize<Holder<string>>(input);
                    var outer = MessagePackSerializer.Deserialize<Outer>(new byte[] { 0x91, 0x91, 0x2A });
                    var bound = MessagePackSerializer.Deserialize<Bound<string>>(input, Chains.Generated);
                    return string.Join("\n",
                        holder.Get(),
                        Convert.ToHexString(MessagePackSerializer.Serialize(holder)),
                        outer.Holder!.Get(),
                        Convert.ToHexString(MessagePackSerializer.Serialize(outer)),
                        Chains.Try(() => Chains.Json(holder, Chains.Aot)),
                        bound.Get(),
                        Convert.ToHexString(MessagePackSerializer.Serialize(bound, Chains.Generated)));
                }
            }
            """;

        var skipped = Assert.Single(RunGenerator(Header + Types).Diagnostics);
        Assert.Equal("MsgPack005", skipped.Id);
        Assert.Equal(DiagnosticSeverity.Warning, skipped.Severity);
        Assert.Contains("'Holder<T>' is skipped: 'value' is a keyed readonly field", skipped.GetMessage());
        Assert.Equal(["42", "912A", "42", "91912A", "InvalidOperationException", "42", "912A"], Run(Types));
    }

    [Fact]
    public void PrivateNestedTypesOfAGenericType_AreServedWithoutARunTimeTier()
    {
        // a private enum of a generic AllowPrivate type, alone and inside Nullable, List and Dictionary: only the type
        // itself can name them, and for a generic type nothing registered their formatters. The chains with a run-time
        // tier closed them on demand; DefaultAot had nothing (Native AOT: NotSupportedException at the first Serialize).
        const string Types = """
            [MessagePackObject(AllowPrivate = true)]
            public partial class Settings<T>
            {
                private enum Mode { Off, On }

                [Key(0)] private Mode mode = Mode.On;
                [Key(1)] private Mode? previous;
                [Key(2)] private List<Mode> history = new List<Mode>();
                [Key(3)] private Dictionary<string, Mode>? named;
                [Key(4)] public T? Value { get; set; }
                [Key(5)] public List<T>? Values { get; set; }

                public void Switch()
                {
                    history.Add(mode);
                    previous = mode;
                    mode = Mode.Off;
                    named = new Dictionary<string, Mode> { ["was"] = Mode.On };
                }

                public string Describe() => mode + "/" + previous + "/" + history.Count + "/" + named?.Count;
            }

            [MessagePackObject]
            public class Outer
            {
                [Key(0)] public Settings<int>? Ints { get; set; }
                [Key(1)] public Settings<string>? Strings { get; set; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var ints = new Settings<int> { Value = 4, Values = new List<int> { 1 } };
                    ints.Switch();
                    var outer = new Outer { Ints = ints, Strings = new Settings<string> { Value = "s" } };
                    var bytes = MessagePackSerializer.Serialize(outer, Chains.Aot);
                    var back = MessagePackSerializer.Deserialize<Outer>(bytes, Chains.Aot);
                    return MessagePackSerializer.ConvertToJson(bytes) + "\n" + back.Ints!.Describe() + " " + back.Strings!.Describe();
                }
            }
            """;

        Assert.Empty(RunGenerator(Header + Types).Diagnostics);
        Assert.Equal(
            [
                """[[0,1,[1],{"was":1},4,[1]],[1,null,[],null,"s",null]]""",
                "Off/On/1/1 On//0/",
            ],
            Run(Types));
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
