using MessagePack.SourceGenerator.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MessagePack.Tests;

// Round trips also pass if the fast path is accidentally disabled. Check which members actually
// share an Advance in the generated reader, including a run beyond key 16.
public class FixedWidthGenerationTests
{
    [Fact]
    public void BatchesFollowWireOrderAndStopAtUserCode()
    {
        const string source = """
            using MessagePack;

            [MessagePackObject]
            public class Row
            {
                [Key(0)] public int Id { get; set; }
                [Key(2)] public bool Enabled { get; set; }
                [Key(1)] public float X;
                [Key(3)] public bool Custom { get => false; set { } }
                [Key(4)] public bool Last { get; set; }
                [Key(5)] public virtual bool Virtual { get; set; }
                [Key(6)] public bool? Maybe { get; set; }
                [Key(17)] public double Y { get; set; }
                [Key(18)] public bool Z { get; set; }
            }

            [MessagePackObject]
            public record Item([property: Key(0)] int Id, [property: Key(1)] bool A, [property: Key(2)] bool B);

            [MessagePackObject]
            public record struct Value([property: Key(0)] int Id, [property: Key(1)] bool A, [property: Key(2)] bool B);
            """;
        var compilation = AnalyzerTestHost.CreateCompilation(source);
        var options = (CSharpParseOptions)compilation.SyntaxTrees.Single().Options;
        var driver = CSharpGeneratorDriver.Create([new MessagePackGenerator().AsSourceGenerator()], parseOptions: options);
        var result = driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out _).GetRunResult();
        Assert.Empty(updated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        string Formatter(string name) => result.GeneratedTrees.Single(t => t.FilePath.EndsWith(name + "Formatter.g.cs", StringComparison.Ordinal)).ToString();

        var row = Formatter("Row");
        Assert.Contains("buffer.Advance(6);", row);
        Assert.Contains("buffer.Advance(10);", row);
        Assert.DoesNotContain("buffer.Advance(2);", row);
        Assert.Contains("buffer.Advance(2);", Formatter("Item"));
        Assert.Contains("buffer.Advance(2);", Formatter("Value"));
    }
}
