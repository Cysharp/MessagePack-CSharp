using System.Collections.Immutable;
using MessagePack.SourceGenerator.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace MessagePack.Tests;

// MsgPack101 walks the base types of a [MessagePackObject] type, so the member it reports can be declared in another
// project. Roslyn refuses a diagnostic whose location is in a syntax tree the analyzed compilation does not contain:
// the analyzer faults (AD0001) and the warning is lost. That is the IDE's situation, where a project reference is a
// reference to the other project's compilation; a command-line build references the other project's DLL, where the
// member has no source location at all and the warning arrived without a file or line. Issue 2200.
public class AnalyzerCrossProjectLocationTests
{
    const string Lib = """
        using MessagePack;

        namespace Lib
        {
            // no [MessagePackObject], no formatter: the offender
            public class Plain { public int X { get; set; } }

            [MessagePackObject]
            public class Base
            {
                [Key(0)] public Plain? BaseMember { get; set; }
            }

            [MessagePackObject]
            public class GenericBase<T>
            {
                [Key(0)] public T? Value { get; set; }
                [Key(1)] public Plain? GenericBaseMember { get; set; }
            }

            // keyed members on a type that is not annotated itself: a derived [MessagePackObject] type honors them
            public class UnannotatedBase
            {
                [Key(0)] public Plain? Property { get; set; }
                [Key(1)] public Plain? Field;
            }
        }
        """;

    public enum ReferenceKind
    {
        Project, // the other project's compilation, what the IDE gives a project reference
        Dll, // the other project's built assembly, what a command-line build gives it
    }

    public static IEnumerable<object[]> InheritedMembers()
    {
        foreach (var kind in new[] { ReferenceKind.Project, ReferenceKind.Dll })
        {
            yield return [kind, "[MessagePackObject] public class Derived : Lib.Base { [Key(1)] public int Own { get; set; } }", new[] { "Derived.BaseMember@Derived" }];
            yield return [kind, "[MessagePackObject] public class Derived : Lib.GenericBase<int> { }", new[] { "Derived.GenericBaseMember@Derived" }];
            yield return [kind, "[MessagePackObject] public class Derived : Lib.UnannotatedBase { }", new[] { "Derived.Field@Derived", "Derived.Property@Derived" }];
            // two levels, the middle one in this project: each type is reported where it is declared
            yield return [kind, "[MessagePackObject] public class Middle : Lib.Base { } [MessagePackObject] public class Leaf : Middle { }", new[] { "Leaf.BaseMember@Leaf", "Middle.BaseMember@Middle" }];
        }
    }

    [Theory]
    [MemberData(nameof(InheritedMembers))]
    public async Task MemberDeclaredInAnotherProject_IsReportedAtTheTypeThatInheritsIt(ReferenceKind kind, string app, string[] expected)
    {
        var (compilation, diagnostics) = await AnalyzeAsync(kind, app);

        Assert.DoesNotContain(diagnostics, static d => d.Id == "AD0001");
        Assert.Equal(expected, Describe(compilation, diagnostics));
    }

    [Theory]
    [InlineData(ReferenceKind.Project)]
    [InlineData(ReferenceKind.Dll)]
    public async Task MemberDeclaredInThisProject_IsStillReportedAtTheMember(ReferenceKind kind)
    {
        // the member itself is here (the shape of the report in issue 2200); and a member inherited from a base type
        // of this project has a location in this compilation too, so it stays where it was
        var (compilation, diagnostics) = await AnalyzeAsync(kind, """
            [MessagePackObject] public class Holder { [Key(0)] public Lib.Plain? Member { get; set; } }
            [MessagePackObject] public class LocalBase { [Key(0)] public Lib.Plain? LocalMember { get; set; } }
            [MessagePackObject] public class LocalDerived : LocalBase { }
            """);

        Assert.DoesNotContain(diagnostics, static d => d.Id == "AD0001");
        Assert.Equal(
            ["Holder.Member@Member", "LocalBase.LocalMember@LocalMember", "LocalDerived.LocalMember@LocalMember"],
            Describe(compilation, diagnostics));
    }

    // "<type>.<member the message names>@<the source text the diagnostic sits on>", sorted
    static string[] Describe(Compilation compilation, ImmutableArray<Diagnostic> diagnostics)
    {
        var lines = new List<string>();
        foreach (var diagnostic in diagnostics)
        {
            Assert.Equal(SerializableMemberTypeAnalyzer.DiagnosticId, diagnostic.Id);
            Assert.True(diagnostic.Location.IsInSource, $"no source location: {diagnostic}");
            Assert.True(compilation.ContainsSyntaxTree(diagnostic.Location.SourceTree!), $"located outside the compilation: {diagnostic}");

            var message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            var from = message.IndexOf("reached from '", StringComparison.Ordinal) + "reached from '".Length;
            var member = message[from..message.IndexOf('\'', from)];
            var text = diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan);
            lines.Add($"{member}@{text}");
        }
        lines.Sort(StringComparer.Ordinal);
        return [.. lines];
    }

    static async Task<(Compilation Compilation, ImmutableArray<Diagnostic> Diagnostics)> AnalyzeAsync(ReferenceKind kind, string app)
    {
        var lib = Create("Lib", @"C:\proj\Lib\Lib.cs", Lib);
        Assert.Empty(lib.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));

        MetadataReference reference;
        if (kind == ReferenceKind.Project)
        {
            reference = lib.ToMetadataReference();
        }
        else
        {
            using var stream = new MemoryStream();
            Assert.True(lib.Emit(stream).Success);
            reference = MetadataReference.CreateFromImage(stream.ToArray());
        }

        var compilation = Create("App", @"C:\proj\App\App.cs", "using MessagePack;\n" + app, reference);
        Assert.Empty(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));

        var diagnostics = await compilation.WithAnalyzers([new SerializableMemberTypeAnalyzer()]).GetAnalyzerDiagnosticsAsync(CancellationToken.None);
        return (compilation, diagnostics);
    }

    static CSharpCompilation Create(string assemblyName, string path, string source, params MetadataReference[] additionalReferences)
    {
        var parseOptions = CSharpParseOptions.Default
            .WithLanguageVersion(LanguageVersion.Latest)
            .WithPreprocessorSymbols("NET9_0_OR_GREATER");
        return CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, parseOptions, path)],
            [.. AnalyzerTestHost.References, .. additionalReferences],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }
}
