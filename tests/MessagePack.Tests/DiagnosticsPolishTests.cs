using System.Collections.Immutable;
using MessagePack.SourceGenerator.Analyzers;
using MessagePack.SourceGenerator.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace MessagePack.Tests;

// Four places where a diagnostic was missing, had no location, or said the wrong thing. None of them changes what is
// serialized.
public class DiagnosticsPolishTests
{
    static ImmutableArray<Diagnostic> RunGenerator(CSharpCompilation compilation)
    {
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees[0].Options;
        var driver = CSharpGeneratorDriver.Create([new MessagePackGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        return driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _, CancellationToken.None).GetRunResult().Diagnostics;
    }

    // ---- MsgPack001 for a member inherited from a referenced assembly ------------------------------------------------

    [Fact]
    public void MemberWithoutKey_InheritedFromAReferencedAssembly_IsReportedAtTheInheritingType()
    {
        // the member is declared in a DLL: it has no source location, and the error used to arrive without a file or a
        // line. It is put on the type that inherits it; the message names the member.
        var library = AnalyzerTestHost.CreateCompilation(
            """
            public class NativeBase
            {
                public int NativeInstance { get; set; }
            }
            """,
            "PolishLibrary");
        using var image = new MemoryStream();
        Assert.True(library.Emit(image).Success);

        var compilation = AnalyzerTestHost.CreateCompilation(
            """
            using MessagePack;

            [MessagePackObject]
            public class Message : NativeBase
            {
                [Key(0)] public int Id { get; set; }
            }
            """,
            "PolishApp").AddReferences(MetadataReference.CreateFromImage(image.ToArray()));
        Assert.Empty(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));

        var error = Assert.Single(RunGenerator(compilation), static d => d.Id == "MsgPack001");
        Assert.Contains("'Message.NativeInstance'", error.GetMessage());
        // (a generator diagnostic carries its location as a file and a span, not as a tree of this compilation)
        Assert.NotEqual(LocationKind.None, error.Location.Kind);
        Assert.Equal("Message", compilation.SyntaxTrees[0].GetText().ToString(error.Location.SourceSpan));
    }

    // ---- [MessagePackFormatter] naming an open generic factory -----------------------------------------------------

    const string OpenFactory = """
        using System;
        using MessagePack;
        using SerializerFoundation;

        public sealed partial class BoxFactory<T> : MessagePackFormatterFactory
        {
            public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type) => null;
        }

        public class Box<T>
        {
        }

        [MessagePackObject]
        public class Holder
        {
            [Key(0)]
            [MessagePackFormatter(typeof(BoxFactory<>))]
            public Box<int>? Value { get; set; }
        }
        """;

    [Fact]
    public void OpenGenericFactory_IsToldToCloseItsTypeArguments_ByTheGenerator()
    {
        // it was told it "is neither a MessagePackFormatterFactory nor an IMessagePackFormatter implementation": an
        // unbound generic type has no base type, so the factory was not recognized as one
        var error = Assert.Single(RunGenerator(AnalyzerTestHost.CreateCompilation(OpenFactory)), static d => d.Id == "MsgPack012");
        var message = error.GetMessage();
        Assert.Contains("fully constructed MessagePackFormatterFactory", message);
        Assert.DoesNotContain("is neither", message);
    }

    [Fact]
    public async Task OpenGenericFactory_IsToldToCloseItsTypeArguments_ByTheAnalyzer()
    {
        var diagnostics = await AnalyzerTestHost.CreateCompilation(OpenFactory)
            .WithAnalyzers([new FormatterAttributeTypeAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(CancellationToken.None);
        var message = Assert.Single(diagnostics).GetMessage();
        Assert.Contains("close every type argument of the factory", message);
    }

    // ---- an abstract case type of an inheritance union -------------------------------------------------------------

    [Fact]
    public async Task AbstractCaseOfAnInheritanceUnion_IsReported()
    {
        // an inheritance union writes a value under the tag of its exact runtime type, and no value's runtime type is
        // abstract: such a case is never written. The nesting below looks like "Leaf is reached through Mid", but a
        // Leaf serialized as Root is not a case of Root: the generated formatter throws, the reflection tier writes nil.
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;

            [MessagePackObject]
            [UnionTag(typeof(Mid), 0)]
            [UnionTag(typeof(IMarker), 1)]
            [UnionTag(typeof(Other), 2)]
            public abstract class Root
            {
            }

            [MessagePackObject]
            [UnionTag(typeof(Leaf), 0)]
            public abstract class Mid : Root
            {
            }

            public interface IMarker
            {
            }

            [MessagePackObject]
            public class Leaf : Mid
            {
            }

            [MessagePackObject]
            public class Other : Root
            {
            }
            """);

        Assert.Equal(2, diagnostics.Length);
        Assert.All(diagnostics, static d => Assert.Equal(IneffectiveAnnotationAnalyzer.DiagnosticId, d.Id));
        var messages = diagnostics.Select(static d => d.GetMessage()).OrderBy(static m => m, StringComparer.Ordinal).ToArray();
        Assert.Contains("'IMarker' is an interface", messages[0]);
        Assert.Contains("'Mid' is abstract", messages[1]);
        Assert.Contains("never written", messages[1]);
        // on the attribute that names the case
        Assert.Contains(diagnostics, static d => d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan).Contains("typeof(Mid)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConcreteCases_AreNotReported()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;

            [MessagePackObject]
            [UnionTag(typeof(A), 0)]
            [UnionTag(typeof(B), 1)]
            public interface IRoot
            {
            }

            [MessagePackObject]
            public class A : IRoot
            {
            }

            [MessagePackObject]
            public sealed class B : IRoot
            {
            }
            """);
        Assert.Empty(diagnostics);
    }

    // ---- MsgPack101 and the type arguments of a generic [MessagePackObject] -----------------------------------------

    const string GenericArguments = """
        using MessagePack;

        public class Plain
        {
        }

        [MessagePackObject]
        public class Box<T>
        {
            [Key(0)] public T? Item { get; set; }
        }

        // T is not the type of any serialized member
        [MessagePackObject]
        public class Phantom<T>
        {
            [Key(0)] public int Id { get; set; }
        }

        [MessagePackObject]
        public class Holder
        {
            [Key(0)] public Box<Plain>? Boxed { get; set; }
            [Key(1)] public Phantom<Plain>? Unused { get; set; }
            [Key(2)] public Box<int>? Fine { get; set; }
            [Key(3)] public Box<Box<Plain>>? Nested { get; set; }
        }

        public static class Caller
        {
            public static byte[] Run() => MessagePackSerializer.Serialize(new Box<Plain>());
        }
        """;

    [Fact]
    public async Task TypeArgumentAGenericObjectSerializes_IsChecked()
    {
        // Box<Plain> passed because Box<T> is annotated, and failed at run time with "Plain is not found": the type
        // argument is serialized wherever a member is typed by it
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new SerializableMemberTypeAnalyzer(), GenericArguments);
        var reported = diagnostics
            .Select(static d => d.Id + " " + d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan))
            .OrderBy(static t => t, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            [
                "MsgPack101 Boxed",
                "MsgPack101 Nested",
                "MsgPack108 MessagePackSerializer.Serialize(new Box<Plain>())",
            ],
            reported);
        // each names the type that has no formatter, not the annotated Box around it
        Assert.All(diagnostics, static d => Assert.StartsWith("'Plain?' (", d.GetMessage()));
    }
}
