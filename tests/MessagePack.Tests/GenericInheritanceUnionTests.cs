using MessagePack.SourceGenerator.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MessagePack.Tests;

// [UnionTag] on a generic interface or abstract class, and generic case types. The reflection tier has always served
// these declarations: the cases are the closed types the attributes name, a value is written under the tag of its
// exact runtime type, and a tag whose case is not assignable to the closed root being read is a data error. The
// generator refused them (MsgPack011), so they did not exist under DefaultAot. Issues 2130, 1753 and 2193.
// Every shape runs on a chain without a reflection tier, on DefaultAot, and without the generator (the reflection
// tier), and the three must agree.
public class GenericInheritanceUnionTests
{
    const string Header = """
        #nullable enable
        using System;
        using MessagePack;

        public static class Chains
        {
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
                catch (MessagePackSerializationException ex)
                {
                    return "MessagePackSerializationException: " + (ex.Message.Contains("but is not assignable to it") ? "not assignable to the root" : ex.Message);
                }
            }
        }

        """;

    const string GenericInterfaceRoot = """
        [MessagePackObject]
        [UnionTag(typeof(Foo<int>), 0)]
        [UnionTag(typeof(Foo<string>), 1)]
        public partial interface IFoo<T>
        {
            bool Contains(T item);
        }

        [MessagePackObject]
        public sealed partial class Foo<T> : IFoo<T>
        {
            [Key(0)] public T? Item { get; set; }

            public bool Contains(T item) => true;
        }

        [MessagePackObject]
        public class Holder
        {
            [Key(0)] public IFoo<int>? Ints { get; set; }
            [Key(1)] public IFoo<string>? Strings { get; set; }
        }

        public static class Probe
        {
            public static string Run(MessagePackSerializerOptions options)
            {
                var holder = new Holder { Ints = new Foo<int> { Item = 5 }, Strings = new Foo<string> { Item = "s" } };
                var bytes = MessagePackSerializer.Serialize(holder, options);
                var back = MessagePackSerializer.Deserialize<Holder>(bytes, options);
                // tag 1 is Foo<string>, read as IFoo<int>
                var wrongCase = MessagePackSerializer.Serialize<IFoo<string>>(new Foo<string> { Item = "s" }, options);
                return string.Join("\n",
                    MessagePackSerializer.ConvertToJson(bytes),
                    back.Ints!.GetType().Name + "<" + back.Ints.GetType().GetGenericArguments()[0].Name + "> " + ((Foo<int>)back.Ints).Item,
                    back.Strings!.GetType().GetGenericArguments()[0].Name + " " + ((Foo<string>)back.Strings).Item,
                    Chains.Json<IFoo<int>>(new Foo<int> { Item = 5 }, options),
                    Chains.Try(() => "" + MessagePackSerializer.Deserialize<IFoo<int>>(wrongCase, options)));
            }

            public static string Generated() => Run(Chains.Generated);
            public static string Aot() => Run(Chains.Aot);
            public static string Default() => Run(MessagePackSerializerOptions.Default);
        }
        """;

    static readonly string[] GenericInterfaceRootExpected =
    [
        """[[0,[5]],[1,["s"]]]""",
        "Foo`1<Int32> 5",
        "String s",
        "[0,[5]]",
        "MessagePackSerializationException: not assignable to the root",
    ];

    [Fact]
    public void Issue2130_UnionOnAGenericInterface()
    {
        Assert.Empty(RunGenerator(Header + GenericInterfaceRoot).Diagnostics);

        var generated = AnalyzerTestHost.CompileAndLoad(Header + GenericInterfaceRoot, withGenerator: true);
        Assert.Equal(GenericInterfaceRootExpected, Call(generated, "Generated"));
        Assert.Equal(GenericInterfaceRootExpected, Call(generated, "Aot"));

        // the reflection tier, which served this declaration before: the same bytes, the same refusal
        var reflected = AnalyzerTestHost.CompileAndLoad(Header + GenericInterfaceRoot, withGenerator: false);
        Assert.Equal(GenericInterfaceRootExpected, Call(reflected, "Default"));
    }

    const string GenericClassRoot = """
        [MessagePackObject]
        [UnionTag(typeof(Dog), 0)]
        [UnionTag(typeof(Cat), 1)]
        public abstract class Animal<T>
        {
            [Key(0)] public T? Weight { get; set; }
        }

        [MessagePackObject]
        public class Dog : Animal<double>
        {
            [Key(1)] public int Legs { get; set; }
        }

        [MessagePackObject]
        public class Cat : Animal<int>
        {
            [Key(1)] public string? Name { get; set; }
        }

        [MessagePackObject]
        public class Zoo
        {
            [Key(0)] public Animal<double>? Heavy { get; set; }
            [Key(1)] public Animal<int>? Light { get; set; }
        }

        public static class Probe
        {
            public static string Run(MessagePackSerializerOptions options)
            {
                var zoo = new Zoo { Heavy = new Dog { Weight = 1.5, Legs = 4 }, Light = new Cat { Weight = 3, Name = "c" } };
                var bytes = MessagePackSerializer.Serialize(zoo, options);
                var back = MessagePackSerializer.Deserialize<Zoo>(bytes, options);
                // an existing instance of the case is read into
                Animal<double>? existing = new Dog { Legs = 1 };
                var same = existing;
                MessagePackSerializer.Deserialize(MessagePackSerializer.Serialize<Animal<double>>(new Dog { Weight = 2, Legs = 3 }, options), ref existing, options);
                return string.Join("\n",
                    MessagePackSerializer.ConvertToJson(bytes),
                    back.Heavy!.GetType().Name + " " + ((Dog)back.Heavy).Legs + " " + back.Light!.GetType().Name + " " + ((Cat)back.Light).Name,
                    (ReferenceEquals(existing, same) ? "populated " : "replaced ") + ((Dog)existing!).Legs,
                    Chains.Json<Animal<double>?>(null, options));
            }

            public static string Generated() => Run(Chains.Generated);
            public static string Aot() => Run(Chains.Aot);
            public static string Default() => Run(MessagePackSerializerOptions.Default);
        }
        """;

    static readonly string[] GenericClassRootExpected =
    [
        """[[0,[1.5,4]],[1,[3,"c"]]]""",
        "Dog 4 Cat c",
        "populated 3",
        "null",
    ];

    [Fact]
    public void Issue1753_UnionOnAGenericAbstractClass()
    {
        Assert.Empty(RunGenerator(Header + GenericClassRoot).Diagnostics);

        var generated = AnalyzerTestHost.CompileAndLoad(Header + GenericClassRoot, withGenerator: true);
        Assert.Equal(GenericClassRootExpected, Call(generated, "Generated"));
        Assert.Equal(GenericClassRootExpected, Call(generated, "Aot"));

        var reflected = AnalyzerTestHost.CompileAndLoad(Header + GenericClassRoot, withGenerator: false);
        Assert.Equal(GenericClassRootExpected, Call(reflected, "Default"));
    }

    const string GenericCases = """
        [MessagePackObject]
        [UnionTag(typeof(Column<int>), 0)]
        [UnionTag(typeof(Column<double>), 1)]
        [UnionTag(typeof(Marker), 2)]
        public abstract class ColumnBase
        {
        }

        [MessagePackObject]
        public class Column<T> : ColumnBase
        {
            [Key(0)] public T[]? Values { get; set; }
        }

        [MessagePackObject]
        public class Marker : ColumnBase
        {
        }

        public static class Probe
        {
            public static string Run(MessagePackSerializerOptions options)
            {
                var ints = MessagePackSerializer.Serialize<ColumnBase>(new Column<int> { Values = new[] { 1, 2 } }, options);
                var doubles = MessagePackSerializer.Serialize<ColumnBase>(new Column<double> { Values = new[] { 0.5 } }, options);
                return string.Join("\n",
                    MessagePackSerializer.ConvertToJson(ints),
                    MessagePackSerializer.ConvertToJson(doubles),
                    Chains.Json<ColumnBase>(new Marker(), options),
                    MessagePackSerializer.Deserialize<ColumnBase>(ints, options)!.GetType().GetGenericArguments()[0].Name,
                    MessagePackSerializer.Deserialize<ColumnBase>(doubles, options)!.GetType().GetGenericArguments()[0].Name);
            }

            public static string Generated() => Run(Chains.Generated);
            public static string Aot() => Run(Chains.Aot);
            public static string Default() => Run(MessagePackSerializerOptions.Default);
        }
        """;

    static readonly string[] GenericCasesExpected = ["[0,[[1,2]]]", "[1,[[0.5]]]", "[2,[]]", "Int32", "Double"];

    [Fact]
    public void Issue2193_GenericCaseTypesOfANonGenericRoot()
    {
        Assert.Empty(RunGenerator(Header + GenericCases).Diagnostics);

        var generated = AnalyzerTestHost.CompileAndLoad(Header + GenericCases, withGenerator: true);
        Assert.Equal(GenericCasesExpected, Call(generated, "Generated"));
        Assert.Equal(GenericCasesExpected, Call(generated, "Aot"));

        var reflected = AnalyzerTestHost.CompileAndLoad(Header + GenericCases, withGenerator: false);
        Assert.Equal(GenericCasesExpected, Call(reflected, "Default"));
    }

    [Theory]
    [InlineData("a case that is no construction of the root", """
        [MessagePackObject]
        [UnionTag(typeof(Other), 0)]
        public interface IFoo<T> { }

        [MessagePackObject]
        public class Other { }
        """, "does not derive from or implement")]
    [InlineData("an unbound case type", """
        [MessagePackObject]
        [UnionTag(typeof(Foo<>), 0)]
        public interface IFoo<T> { }

        [MessagePackObject]
        public class Foo<T> : IFoo<T> { }
        """, "IFoo<T>")]
    public void WhatAGenericRootCannotDeclare_IsStillAnError(string what, string types, string says)
    {
        _ = what;
        var diagnostics = RunGenerator(Header + types).Diagnostics;
        var error = Assert.Single(diagnostics, static d => d.Id == "MsgPack011");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains(says, error.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }

    static string[] Call(System.Reflection.Assembly assembly, string method) =>
        ((string)assembly.GetType("Probe")!.GetMethod(method)!.Invoke(null, null)!).Split('\n');

    static GeneratorDriverRunResult RunGenerator(string source)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(source, "GenericUnionProbe");
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees[0].Options;
        var driver = CSharpGeneratorDriver.Create([new MessagePackGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        return driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _, CancellationToken.None).GetRunResult();
    }
}
