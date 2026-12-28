using MessagePack.SourceGenerator.Analyzers;
using Microsoft.CodeAnalysis;

namespace MessagePack.Tests;

// MsgPack118: a reservation that no check ever compares with anything
public class UncheckedReservationAnalyzerTest
{
    const string Usings = "using MessagePack;\n";

    [Theory]
    [InlineData("[ReservedKey(1)] public sealed class Plain { public int X { get; set; } }", "does not carry [MessagePackObject]")]
    [InlineData("[ReservedKey(\"x\")] public struct Plain { public int X { get; set; } }", "does not carry [MessagePackObject]")]
    [InlineData("[System.Runtime.Serialization.DataContract, ReservedKey(1)] public sealed class Plain { public int X { get; set; } }", "does not carry [MessagePackObject]")]
    [InlineData("[MessagePackObject(true), ReservedKey(1)] public class Map { public int X { get; set; } }", "[ReservedKey(1)] reserves nothing")]
    [InlineData("[MessagePackObject(KeyNamingPolicy.CamelCase), ReservedKey(1)] public class Map { public int X { get; set; } }", "[ReservedKey(1)] reserves nothing")]
    [InlineData("[MessagePackObject, ReservedKey(1)] public class Map { [Key(\"x\")] public int X { get; set; } }", "[ReservedKey(1)] reserves nothing")]
    [InlineData("[MessagePackObject, ReservedKey(\"x\")] public class Array { [Key(0)] public int X { get; set; } }", "[ReservedKey(\"x\")] reserves nothing")]
    [InlineData("[MessagePackObject] public class Base { [Key(0)] public int X { get; set; } } [MessagePackObject, ReservedKey(\"y\")] public class Array : Base { }", "[ReservedKey(\"y\")] reserves nothing")]
    [InlineData("[MessagePackObject, ReservedUnionTag(1)] public class NoUnion { [Key(0)] public int X { get; set; } }", "declares no [UnionTag]")]
    public async Task ReservationNothingChecks_IsAnError(string source, string expected)
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new UncheckedReservationAnalyzer(), Usings + source);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(UncheckedReservationAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(expected, diagnostic.GetMessage());
        // reported at the attribute, not at the type
        Assert.StartsWith("Reserved", (Usings + source).Substring(diagnostic.Location.SourceSpan.Start));
    }

    [Theory]
    // an unsealed class may be the base of an annotated type, which checks the reservations it inherits
    [InlineData("[ReservedKey(1)] public class Base { } [MessagePackObject] public class Derived : Base { [Key(0)] public int X { get; set; } }")]
    [InlineData("[ReservedKey(1)] public abstract class Base { }")]
    [InlineData("[MessagePackObject] public class Base { [Key(0)] public int Id; } [ReservedKey(1)] public sealed class Derived : Base { [Key(2)] public int Count; }")]
    // the kind the type's keys have
    [InlineData("[MessagePackObject, ReservedKey(1)] public class Array { [Key(0)] public int X { get; set; } }")]
    [InlineData("[MessagePackObject, ReservedKey(\"y\")] public class Map { [Key(\"x\")] public int X { get; set; } }")]
    [InlineData("[MessagePackObject(true), ReservedKey(\"y\")] public class Map { public int X { get; set; } }")]
    // no member says which kind, and the first one may come later
    [InlineData("[MessagePackObject, ReservedKey(1), ReservedKey(\"y\")] public class Empty { }")]
    // a derived key attribute may not pass its first argument on as the key
    [InlineData("public class NamedKeyAttribute : KeyAttribute { public NamedKeyAttribute(string label, int index) : base(index) { } } [MessagePackObject, ReservedKey(1)] public class Array { [NamedKey(\"x\", 0)] public int X { get; set; } }")]
    [InlineData("[MessagePackObject, UnionTag<Case>(0), ReservedUnionTag(1), ReservedKey(1)] public abstract class Root { [Key(0)] public int X { get; set; } } [MessagePackObject] public class Case : Root { }")]
    public async Task ReservationThatIsChecked_Silent(string source)
    {
        Assert.Empty(await AnalyzerTestHost.RunAnalyzerAsync(new UncheckedReservationAnalyzer(), Usings + source));
    }
}
