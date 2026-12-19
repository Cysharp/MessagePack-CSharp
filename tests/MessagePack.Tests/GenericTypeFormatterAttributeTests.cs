using MessagePack;
using MessagePack.SourceGenerator.Analyzers;
using MessagePack.SourceGenerator.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

// A type-level [MessagePackFormatter] on a generic type. v3 closed the named formatter over the type's arguments at
// run time (AttributeFormatterResolver); 4.1.1 reported MsgPack014 and served nothing. The registration is by the
// definition: a factory is asked for every instantiation, and a formatter generic over the buffer pair and the type's
// own parameters is closed like a generated generic formatter, statically for the instantiations the harvest finds
// (the Native AOT route) and by the registry for the rest.
public class GenericTypeFormatterAttributeTests
{
    static readonly MessagePackSerializerOptions Aot = MessagePackSerializerOptions.DefaultAot;

    // ---- the formatter form ----

    [Fact]
    public void Formatter_ServesAnInstantiationTheGeneratorDidNotSee()
    {
        // GenericAttributeBox<Guid> is in no member graph: SourceGeneratedFormatterFactory.Instance closes the formatter
        var id = Guid.NewGuid();
        var bytes = V4.Serialize(new GenericAttributeBox<Guid> { Value = id });
        Assert.Equal(0x92, bytes[0]);
        Assert.Equal(GenericAttributeBoxFormatterMarker, Convert.ToInt32(V4.Deserialize<object[]>(bytes)![0]));
        Assert.Equal(id, V4.Deserialize<GenericAttributeBox<Guid>>(bytes)!.Value);
        Assert.Null(V4.Deserialize<GenericAttributeBox<Guid>>(V4.Serialize<GenericAttributeBox<Guid>?>(null)));
    }

    [Fact]
    public void Formatter_HarvestedInstantiations_AreServedByTheAotChain()
    {
        var holder = new GenericAttributeHolder
        {
            Number = new GenericAttributeBox<int> { Value = 5 },
            Text = new GenericAttributeBox<string> { Value = "t" },
            Pair = new GenericAttributePair<int, string> { Left = 1, Right = "r" },
            Cell = new GenericAttributeCell<int> { Value = 9 },
        };
        var bytes = V4.Serialize(holder, Aot);
        Assert.Equal(V4.Serialize(holder), bytes);
        Assert.Equal($"[[{GenericAttributeBoxFormatterMarker},5],[{GenericAttributeBoxFormatterMarker},\"t\"],[1,\"r\"],[9],null,null]", V4.ConvertToJson(bytes));

        var back = V4.Deserialize<GenericAttributeHolder>(bytes, Aot)!;
        Assert.Equal(5, back.Number!.Value);
        Assert.Equal("t", back.Text!.Value);
        Assert.Equal((1, "r"), (back.Pair!.Left, back.Pair.Right));
        Assert.Equal(9, back.Cell.Value);

        // and each of them as a root
        Assert.Equal(5, V4.Deserialize<GenericAttributeBox<int>>(V4.Serialize(holder.Number, Aot), Aot)!.Value);
    }

    [Fact]
    public void Formatter_AnInstantiationTheGeneratorDidNotSee_IsNotServedByTheAotChain()
    {
        // what a Native AOT build does, said on the JIT too: the instantiation has to be declared
        Assert.Throws<InvalidOperationException>(() => V4.Serialize(new GenericAttributeBox<DateTimeOffset>(), Aot));
    }

    [Fact]
    public void Formatter_DeclaredRoot_IsServedByTheAotChain()
    {
        // [MessagePackSerializable(typeof(GenericAttributeBox<long>))] on GenericAttributeRoots
        var bytes = V4.Serialize(new GenericAttributeBox<long> { Value = 3 }, Aot);
        Assert.Equal($"[{GenericAttributeBoxFormatterMarker},3]", V4.ConvertToJson(bytes));
        Assert.Equal(3, V4.Deserialize<GenericAttributeBox<long>>(bytes, Aot)!.Value);
    }

    [Fact]
    public void Formatter_WinsOverTheGeneratedObjectFormatter_OfTheSameGenericType()
    {
        // [MessagePackObject] and the attribute on one type: the attribute decides, as on a closed type, for a harvested
        // instantiation (int, a member of the holder) and for one closed at run time (byte)
        var harvested = V4.Serialize(new GenericAttributeKeyed<int> { Value = 1 });
        Assert.Equal(new byte[] { 0xCD, 0x03, 0xE9 }, harvested); // 1 + 1000, not [1]
        Assert.Equal(harvested, V4.Serialize(new GenericAttributeKeyed<int> { Value = 1 }, Aot));
        Assert.Equal(1, V4.Deserialize<GenericAttributeKeyed<int>>(harvested, Aot)!.Value);

        var closedAtRunTime = V4.Serialize(new GenericAttributeKeyed<byte> { Value = 2 });
        Assert.Equal(new byte[] { 0xCD, 0x03, 0xEA }, closedAtRunTime);
        Assert.Equal(2, V4.Deserialize<GenericAttributeKeyed<byte>>(closedAtRunTime)!.Value);
    }

    // ---- the factory form ----

    [Fact]
    public void Factory_IsAskedForEveryInstantiation()
    {
        // GenericAttributeTagged<int> is a member of the holder (harvested), <string> is not
        foreach (var options in new[] { MessagePackSerializerOptions.Default, Aot })
        {
            var number = V4.Serialize(new GenericAttributeTagged<int> { Value = 4 }, options);
            Assert.Equal("[\"Int32\",4]", V4.ConvertToJson(number));
            Assert.Equal(4, V4.Deserialize<GenericAttributeTagged<int>>(number, options)!.Value);

            var text = V4.Serialize(new GenericAttributeTagged<string> { Value = "x" }, options);
            Assert.Equal("[\"String\",\"x\"]", V4.ConvertToJson(text));
            Assert.Equal("x", V4.Deserialize<GenericAttributeTagged<string>>(text, options)!.Value);
        }

        // the factory serves no other instantiation, and nothing else takes the type in its place
        var declined = Assert.Throws<MessagePackSerializationException>(() => V4.Serialize(new GenericAttributeTagged<double>()));
        Assert.Contains("does not serve this instantiation", declined.Message);
        Assert.Throws<InvalidOperationException>(() => V4.Serialize(new GenericAttributeTagged<double>(), Aot));
    }

    [Fact]
    public void Factory_ServesTheTypeAsAMember()
    {
        var holder = new GenericAttributeHolder { Tagged = new GenericAttributeTagged<int> { Value = 6 }, Keyed = new GenericAttributeKeyed<int> { Value = 1 } };
        foreach (var options in new[] { MessagePackSerializerOptions.Default, Aot })
        {
            var bytes = V4.Serialize(holder, options);
            Assert.Equal("[null,null,null,[0],[\"Int32\",6],1001]", V4.ConvertToJson(bytes));
            var back = V4.Deserialize<GenericAttributeHolder>(bytes, options)!;
            Assert.Equal(6, back.Tagged!.Value);
            Assert.Equal(1, back.Keyed!.Value);
        }
    }

    // ---- what the generator emits and reports (driver-hosted, real MessagePack references) ----

    static (GeneratorDriverRunResult Result, Compilation Updated) RunGenerator(string source)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(source, "GenericAttributeProbe");
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees[0].Options;
        var driver = CSharpGeneratorDriver.Create([new MessagePackGenerator().AsSourceGenerator(), new BufferConstraintsGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        var updatedDriver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out _, CancellationToken.None);
        return (updatedDriver.GetRunResult(), updated);
    }

    static string GeneratedFactory(GeneratorDriverRunResult result) =>
        result.Results.SelectMany(static r => r.GeneratedSources).Single(static s => s.HintName.Contains("GeneratedMessagePackFormatterFactory")).SourceText.ToString();

    static string Describe(IEnumerable<Diagnostic> diagnostics) => string.Join("\n", diagnostics.Select(static d => d.Id + ": " + d.GetMessage()));

    const string BoxAndFormatter = """
        using MessagePack;

        public sealed partial class BoxFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Box<T>?>
        {
            public void Initialize(MessagePackFormatterResolver resolver) { }
            public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Box<T>? value) => buffer.WriteNil();
            public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Box<T>? value) => buffer.Skip();
        }

        """;

    [Fact]
    public void Generator_Formatter_RegistersTheDefinition_AndClosesTheHarvestedInstantiations()
    {
        var (result, updated) = RunGenerator(BoxAndFormatter + """
            [MessagePackFormatter(typeof(BoxFormatter<,,>))]
            public class Box<T> { }

            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Box<int>? Number { get; set; }
            }

            [MessagePackSerializable(typeof(Box<long>))]
            public partial class Roots { }
            """);

        Assert.True(result.Diagnostics.IsEmpty, Describe(result.Diagnostics));
        var factory = GeneratedFactory(result);
        Assert.Contains("SourceGeneratedFormatterFactory.Instance.RegisterOpenGeneric(typeof(global::Box<>), typeof(global::BoxFormatter<,,>));", factory);
        Assert.Contains("if (type == typeof(global::Box<int>)) return new global::BoxFormatter<TWriteBuffer, TReadBuffer, int>();", factory);
        Assert.Contains("SourceGeneratedFormatterFactory.Instance.RegisterHarvested<global::Box<int>>(", factory);
        var roots = result.Results.SelectMany(static r => r.GeneratedSources).Single(static s => s.HintName.Contains("Roots")).SourceText.ToString();
        Assert.Contains("if (type == typeof(global::Box<long>)) return new global::BoxFormatter<TWriteBuffer, TReadBuffer, long>();", roots);
        Assert.Empty(updated.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void Generator_Factory_RegistersTheDefinition()
    {
        // 4.1.1: MsgPack014, "not generated for generic types"
        var (result, updated) = RunGenerator("""
            using MessagePack;
            using MessagePack.Formatters;

            [MessagePackFormatter(typeof(DotNetOptimizedFormatterFactory))]
            public class Probe<T>
            {
            }

            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Probe<int>? Number { get; set; }
            }
            """);

        Assert.True(result.Diagnostics.IsEmpty, Describe(result.Diagnostics));
        var factory = GeneratedFactory(result);
        Assert.Contains("SourceGeneratedFormatterFactory.Instance.Register(typeof(global::Probe<>), new global::MessagePack.DotNetOptimizedFormatterFactory());", factory);
        Assert.Contains("if (type == typeof(global::Probe<int>)) return ((global::MessagePack.MessagePackFormatterFactory)new global::MessagePack.DotNetOptimizedFormatterFactory()).CreateFormatter<TWriteBuffer, TReadBuffer>(type);", factory);
        Assert.Empty(updated.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void Generator_AttributeOnAMessagePackObject_LeavesTheGeneratedFormatterUnregistered()
    {
        var (result, updated) = RunGenerator(BoxAndFormatter + """
            [MessagePackObject]
            [MessagePackFormatter(typeof(BoxFormatter<,,>))]
            public class Box<T>
            {
                [Key(0)] public T? Value { get; set; }
            }

            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Box<int>? Number { get; set; }
            }
            """);

        Assert.True(result.Diagnostics.IsEmpty, Describe(result.Diagnostics));
        var factory = GeneratedFactory(result);
        Assert.Contains("RegisterOpenGeneric(typeof(global::Box<>), typeof(global::BoxFormatter<,,>));", factory);
        Assert.Equal(1, factory.Split("RegisterOpenGeneric(typeof(global::Box<>)").Length - 1);
        Assert.Contains("if (type == typeof(global::Box<int>)) return new global::BoxFormatter<TWriteBuffer, TReadBuffer, int>();", factory);
        Assert.Empty(updated.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));
    }

    [Theory]
    // the buffer pair alone: the type's own parameter is missing
    [InlineData("""
        public sealed partial class F<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Box<int>?>
        {
            public void Initialize(MessagePackFormatterResolver resolver) { }
            public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Box<int>? value) => buffer.WriteNil();
            public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Box<int>? value) => buffer.Skip();
        }
        [MessagePackFormatter(typeof(F<,>))] public class Box<T> { }
        """, "MsgPack012", "typeof(F<,,>)")]
    // a formatter of another type
    [InlineData("""
        public sealed partial class F<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, System.Collections.Generic.List<T>?>
        {
            public void Initialize(MessagePackFormatterResolver resolver) { }
            public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, System.Collections.Generic.List<T>? value) => buffer.WriteNil();
            public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref System.Collections.Generic.List<T>? value) => buffer.Skip();
        }
        [MessagePackFormatter(typeof(F<,,>))] public class Box<T> { }
        """, "MsgPack012", "in their order")]
    // the type's parameters in another order: the registry closes the formatter over them as the type declares them
    [InlineData("""
        public sealed partial class F<TWriteBuffer, TReadBuffer, TA, TB> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Pair<TB, TA>?>
        {
            public void Initialize(MessagePackFormatterResolver resolver) { }
            public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Pair<TB, TA>? value) => buffer.WriteNil();
            public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Pair<TB, TA>? value) => buffer.Skip();
        }
        [MessagePackFormatter(typeof(F<,,,>))] public class Pair<TLeft, TRight> { }
        """, "MsgPack012", "in their order")]
    // a constraint the type does not make
    [InlineData("""
        public sealed class F<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Box<T>?>
            where TWriteBuffer : struct, SerializerFoundation.IWriteBuffer, allows ref struct
            where TReadBuffer : struct, SerializerFoundation.IReadBuffer, allows ref struct
            where T : struct
        {
            public void Initialize(MessagePackFormatterResolver resolver) { }
            public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Box<T>? value) => buffer.WriteNil();
            public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Box<T>? value) => buffer.Skip();
        }
        [MessagePackFormatter(typeof(F<,,>))] public class Box<T> { }
        """, "MsgPack012", "constrains its type parameter 'T'")]
    // constructor arguments: the registry constructs without any
    [InlineData("""
        public sealed partial class F<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Box<T>?>
        {
            public F(int shift) { }
            public void Initialize(MessagePackFormatterResolver resolver) { }
            public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Box<T>? value) => buffer.WriteNil();
            public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Box<T>? value) => buffer.Skip();
        }
        [MessagePackFormatter(typeof(F<,,>), 1)] public class Box<T> { }
        """, "MsgPack013", "public parameterless constructor")]
    // generic through its container only: no definition of its own to register by
    [InlineData("""
        public class Outer<T>
        {
            [MessagePackFormatter(typeof(MessagePack.Formatters.DotNetOptimizedFormatterFactory))] public class Box { }
        }
        """, "MsgPack014", "nested in a generic type")]
    public void Generator_ReportsAShapeItCannotRegister(string source, string id, string message)
    {
        var (result, _) = RunGenerator("using MessagePack;\n" + source);
        var diagnostic = Assert.Single(result.Diagnostics.Where(d => d.Id == id));
        Assert.Contains(message, diagnostic.GetMessage());
    }

    [Fact]
    public void Generator_ConstraintsTheTypeMakesToo_AreAccepted()
    {
        // (the formatter cannot have fewer: it names the type over its own parameters)
        var (result, updated) = RunGenerator("""
            using System;
            using MessagePack;

            public sealed class F<TWriteBuffer, TReadBuffer, TKey, TValue> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Entry<TKey, TValue>>
                where TWriteBuffer : struct, SerializerFoundation.IWriteBuffer, allows ref struct
                where TReadBuffer : struct, SerializerFoundation.IReadBuffer, allows ref struct
                where TKey : struct, IComparable<TKey>
                where TValue : class, System.Collections.Generic.IEnumerable<TKey>, new()
            {
                public void Initialize(MessagePackFormatterResolver resolver) { }
                public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Entry<TKey, TValue> value) => buffer.WriteNil();
                public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Entry<TKey, TValue> value) => buffer.Skip();
            }

            [MessagePackFormatter(typeof(F<,,,>))]
            public struct Entry<TKey, TValue>
                where TKey : struct, IComparable<TKey>
                where TValue : class, System.Collections.Generic.IEnumerable<TKey>, new()
            {
            }

            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Entry<int, System.Collections.Generic.List<int>> Value { get; set; }
            }
            """);

        Assert.True(result.Diagnostics.IsEmpty, Describe(result.Diagnostics));
        Assert.Contains("return new global::F<TWriteBuffer, TReadBuffer, int, global::System.Collections.Generic.List<int>>();", GeneratedFactory(result));
        Assert.Empty(updated.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));
    }

    // MsgPack105 runs on every application of the attribute, the generator's checks only where it consumes one
    [Fact]
    public async Task Analyzer_AcceptsTheFormatterOfAGenericType_AndNamesItsShape()
    {
        const string formatter = """
            using MessagePack;

            public sealed class BoxFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Box<T>?>
                where TWriteBuffer : struct, SerializerFoundation.IWriteBuffer, allows ref struct
                where TReadBuffer : struct, SerializerFoundation.IReadBuffer, allows ref struct
            {
                public void Initialize(MessagePackFormatterResolver resolver) { }
                public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Box<T>? value) => buffer.WriteNil();
                public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Box<T>? value) => buffer.Skip();
            }

            """;
        var accepted = await AnalyzerTestHost.RunAnalyzerAsync(new FormatterAttributeTypeAnalyzer(), formatter + """
            [MessagePackFormatter(typeof(BoxFormatter<,,>))]
            public class Box<T> { }
            """);
        Assert.True(accepted.IsEmpty, Describe(accepted));

        var refused = await AnalyzerTestHost.RunAnalyzerAsync(new FormatterAttributeTypeAnalyzer(), formatter + """
            [MessagePackFormatter(typeof(BoxFormatter<,,>))]
            public class Box<T> { }

            [MessagePackFormatter(typeof(BoxFormatter<,,>))]
            public class Plain { }

            [MessagePackFormatter(typeof(BoxFormatter<,,>))]
            public class Two<TA, TB> { }
            """);
        Assert.Equal(2, refused.Length);
        Assert.Contains(refused, static d => d.GetMessage().Contains("typeof(MyFormatter<,>)"));
        Assert.Contains(refused, static d => d.GetMessage().Contains("typeof(MyFormatter<,,,>)"));
    }

    internal const int GenericAttributeBoxFormatterMarker = 7777;
}

// ---- fixtures: compiled through the real generator ----

[MessagePackFormatter(typeof(GenericAttributeBoxFormatter<,,>))]
public class GenericAttributeBox<T>
{
    public T? Value { get; set; }
}

// [marker, value]: the marker tells this formatter from anything the chain would have picked on its own
public sealed partial class GenericAttributeBoxFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, GenericAttributeBox<T>?>
{
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, T?> valueFormatter = null!;

    public void Initialize(MessagePackFormatterResolver resolver)
    {
        valueFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, T?>();
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, GenericAttributeBox<T>? value)
    {
        if (value is null)
        {
            buffer.WriteNil();
            return;
        }
        state.Enter();
        buffer.WriteArrayHeader(2);
        buffer.WriteInt32(GenericTypeFormatterAttributeTests.GenericAttributeBoxFormatterMarker);
        valueFormatter.Serialize(ref buffer, ref state, value.Value);
        state.Exit();
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref GenericAttributeBox<T>? value)
    {
        if (buffer.TryReadNil())
        {
            value = null;
            return;
        }
        state.Enter();
        var count = buffer.ReadArrayHeader(ref state);
        var result = new GenericAttributeBox<T>();
        for (int i = 0; i < count; i++)
        {
            if (i == 1)
            {
                T? item = default;
                valueFormatter.Deserialize(ref buffer, ref state, ref item);
                result.Value = item;
            }
            else
            {
                buffer.Skip();
            }
        }
        state.Exit();
        value = result;
    }
}

// two parameters, in the type's order
[MessagePackFormatter(typeof(GenericAttributePairFormatter<,,,>))]
public class GenericAttributePair<TLeft, TRight>
{
    public TLeft? Left { get; set; }

    public TRight? Right { get; set; }
}

public sealed partial class GenericAttributePairFormatter<TWriteBuffer, TReadBuffer, TLeft, TRight> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, GenericAttributePair<TLeft, TRight>?>
{
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, TLeft?> leftFormatter = null!;
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, TRight?> rightFormatter = null!;

    public void Initialize(MessagePackFormatterResolver resolver)
    {
        leftFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, TLeft?>();
        rightFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, TRight?>();
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, GenericAttributePair<TLeft, TRight>? value)
    {
        if (value is null)
        {
            buffer.WriteNil();
            return;
        }
        state.Enter();
        buffer.WriteArrayHeader(2);
        leftFormatter.Serialize(ref buffer, ref state, value.Left);
        rightFormatter.Serialize(ref buffer, ref state, value.Right);
        state.Exit();
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref GenericAttributePair<TLeft, TRight>? value)
    {
        if (buffer.TryReadNil())
        {
            value = null;
            return;
        }
        state.Enter();
        var count = buffer.ReadArrayHeader(ref state);
        var result = new GenericAttributePair<TLeft, TRight>();
        for (int i = 0; i < count; i++)
        {
            switch (i)
            {
                case 0:
                    TLeft? left = default;
                    leftFormatter.Deserialize(ref buffer, ref state, ref left);
                    result.Left = left;
                    break;
                case 1:
                    TRight? right = default;
                    rightFormatter.Deserialize(ref buffer, ref state, ref right);
                    result.Right = right;
                    break;
                default:
                    buffer.Skip();
                    break;
            }
        }
        state.Exit();
        value = result;
    }
}

// a struct, with a constraint the formatter repeats (so it writes its buffer constraints itself)
[MessagePackFormatter(typeof(GenericAttributeCellFormatter<,,>))]
public struct GenericAttributeCell<T>
    where T : struct
{
    public T Value { get; set; }
}

public sealed class GenericAttributeCellFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, GenericAttributeCell<T>>
    where TWriteBuffer : struct, SerializerFoundation.IWriteBuffer, allows ref struct
    where TReadBuffer : struct, SerializerFoundation.IReadBuffer, allows ref struct
    where T : struct
{
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, T> valueFormatter = null!;

    public void Initialize(MessagePackFormatterResolver resolver)
    {
        valueFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, T>();
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, GenericAttributeCell<T> value)
    {
        state.Enter();
        buffer.WriteArrayHeader(1);
        valueFormatter.Serialize(ref buffer, ref state, value.Value);
        state.Exit();
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref GenericAttributeCell<T> value)
    {
        state.Enter();
        var count = buffer.ReadArrayHeader(ref state);
        T item = default;
        for (int i = 0; i < count; i++)
        {
            if (i == 0)
            {
                valueFormatter.Deserialize(ref buffer, ref state, ref item);
            }
            else
            {
                buffer.Skip();
            }
        }
        state.Exit();
        value = new GenericAttributeCell<T> { Value = item };
    }
}

// [MessagePackObject] too: the attribute decides (value + 1000 instead of [value])
[MessagePackObject]
[MessagePackFormatter(typeof(GenericAttributeKeyedFormatter<,,>))]
public class GenericAttributeKeyed<T>
    where T : struct, IConvertible
{
    [Key(0)]
    public T Value { get; set; }
}

public sealed class GenericAttributeKeyedFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, GenericAttributeKeyed<T>?>
    where TWriteBuffer : struct, SerializerFoundation.IWriteBuffer, allows ref struct
    where TReadBuffer : struct, SerializerFoundation.IReadBuffer, allows ref struct
    where T : struct, IConvertible
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, GenericAttributeKeyed<T>? value)
    {
        if (value is null)
        {
            buffer.WriteNil();
            return;
        }
        buffer.WriteInt32(value.Value.ToInt32(null) + 1000);
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref GenericAttributeKeyed<T>? value)
    {
        value = buffer.TryReadNil() ? null : new GenericAttributeKeyed<T> { Value = (T)Convert.ChangeType(buffer.ReadInt32() - 1000, typeof(T)) };
    }
}

// the factory form: asked for every instantiation, and it answers for the ones it knows
[MessagePackFormatter(typeof(GenericAttributeTaggedFactory))]
public class GenericAttributeTagged<T>
{
    public T? Value { get; set; }
}

public sealed partial class GenericAttributeTaggedFactory : MessagePackFormatterFactory
{
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
    {
        if (type == typeof(GenericAttributeTagged<int>))
        {
            return new GenericAttributeTaggedFormatter<TWriteBuffer, TReadBuffer, int>();
        }
        if (type == typeof(GenericAttributeTagged<string>))
        {
            return new GenericAttributeTaggedFormatter<TWriteBuffer, TReadBuffer, string>();
        }
        return null;
    }
}

// [name of T, value]
public sealed partial class GenericAttributeTaggedFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, GenericAttributeTagged<T>?>
{
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, string?> stringFormatter = null!;
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, T?> valueFormatter = null!;

    public void Initialize(MessagePackFormatterResolver resolver)
    {
        stringFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, string?>();
        valueFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, T?>();
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, GenericAttributeTagged<T>? value)
    {
        if (value is null)
        {
            buffer.WriteNil();
            return;
        }
        state.Enter();
        buffer.WriteArrayHeader(2);
        stringFormatter.Serialize(ref buffer, ref state, typeof(T).Name);
        valueFormatter.Serialize(ref buffer, ref state, value.Value);
        state.Exit();
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref GenericAttributeTagged<T>? value)
    {
        if (buffer.TryReadNil())
        {
            value = null;
            return;
        }
        state.Enter();
        var count = buffer.ReadArrayHeader(ref state);
        var result = new GenericAttributeTagged<T>();
        for (int i = 0; i < count; i++)
        {
            if (i == 1)
            {
                T? item = default;
                valueFormatter.Deserialize(ref buffer, ref state, ref item);
                result.Value = item;
            }
            else
            {
                buffer.Skip();
            }
        }
        state.Exit();
        value = result;
    }
}

[MessagePackObject]
public class GenericAttributeHolder
{
    [Key(0)]
    public GenericAttributeBox<int>? Number { get; set; }

    [Key(1)]
    public GenericAttributeBox<string>? Text { get; set; }

    [Key(2)]
    public GenericAttributePair<int, string>? Pair { get; set; }

    [Key(3)]
    public GenericAttributeCell<int> Cell { get; set; }

    [Key(4)]
    public GenericAttributeTagged<int>? Tagged { get; set; }

    [Key(5)]
    public GenericAttributeKeyed<int>? Keyed { get; set; }
}

// a root no member mentions, declared for the chains without a run-time tier
[MessagePackSerializable(typeof(GenericAttributeBox<long>))]
public partial class GenericAttributeRoots
{
}
