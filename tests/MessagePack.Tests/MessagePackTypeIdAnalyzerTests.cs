using MessagePack.SourceGenerator.Analyzers;
using Microsoft.CodeAnalysis;

namespace MessagePack.Tests;

public class MessagePackTypeIdAnalyzerTests
{
    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\" \\t \"")]
    public async Task BlankId_ReportsOnAttribute(string argument)
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new MessagePackTypeIdAnalyzer(), $$"""
            using MessagePack;
            [MessagePackTypeId({{argument}})] public class Payload { }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(MessagePackTypeIdAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("whitespace", diagnostic.GetMessage());
        Assert.Equal($"MessagePackTypeId({argument})", diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan));
    }

    [Fact]
    public async Task GenericTypeAndNestedType_Report()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new MessagePackTypeIdAnalyzer(), """
            using MessagePack;
            [MessagePackTypeId("box")]
            public class Box<T>
            {
                [MessagePackTypeId("item")] public struct Item { }
            }
            """);
        Assert.Equal(2, diagnostics.Length);
        Assert.All(diagnostics, d => Assert.Contains("generic type", d.GetMessage()));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'Box<T>'"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'Box<T>.Item'"));
    }

    [Fact]
    public async Task DuplicateId_ReportsEveryTypeOnce()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new MessagePackTypeIdAnalyzer(), """
            using MessagePack;
            public partial class A { public const string Id = "shared"; }
            [MessagePackTypeId(A.Id)] public partial class A { }
            [MessagePackTypeId("shared")] public interface B { }
            namespace Other
            {
                [MessagePackTypeId("shared")] public enum C { One }
            }
            """);
        Assert.Equal(3, diagnostics.Length);
        Assert.All(diagnostics, d =>
        {
            Assert.Equal(MessagePackTypeIdAnalyzer.DiagnosticId, d.Id);
            Assert.Contains("'shared'", d.GetMessage());
        });
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'A'"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'B'"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'Other.C'"));
    }

    [Fact]
    public async Task OrdinallyDistinctIdsWithoutMessagePackObject_Silent()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new MessagePackTypeIdAnalyzer(), """
            using MessagePack;
            [MessagePackTypeId("event")] public interface IEvent { }
            [MessagePackTypeId("Event")] public class Event : IEvent { }
            [MessagePackTypeId("event ")] public struct Data { }
            [MessagePackTypeId("kind")] public enum Kind { One }
            """);
        Assert.Empty(diagnostics);
    }
}
