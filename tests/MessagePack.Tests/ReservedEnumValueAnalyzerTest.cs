using MessagePack.SourceGenerator.Analyzers;
using Microsoft.CodeAnalysis;

namespace MessagePack.Tests;

public class ReservedEnumValueAnalyzerTest
{
    [Fact]
    public async Task ImplicitNumber_ReusedOnStandaloneEnum_ReportsAtMember()
    {
        const string source = """
            using MessagePack;
            [ReservedEnumValue(1)]
            public enum Status { None, Shipped }
            """;
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new ReservedEnumValueAnalyzer(), source);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(ReservedEnumValueAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Status.Shipped", diagnostic.GetMessage());
        Assert.Contains("reserved enum value 1", diagnostic.GetMessage());
        var span = diagnostic.Location.SourceSpan;
        Assert.Equal("Shipped", source.Substring(span.Start, span.Length));
    }

    [Theory]
    [InlineData("sbyte", "-1")]
    [InlineData("byte", "255")]
    [InlineData("uint", "uint.MaxValue")]
    [InlineData("long", "long.MinValue")]
    [InlineData("ulong", "ulong.MaxValue")]
    public async Task NumericEquality_ReportsEveryAlias(string underlying, string value)
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new ReservedEnumValueAnalyzer(), $$"""
            using MessagePack;
            [ReservedEnumValue({{value}})]
            public enum Status : {{underlying}} { First = {{value}}, Alias = First }
            """);
        Assert.Equal(2, diagnostics.Length);
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("Status.First"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("Status.Alias"));
    }

    [Fact]
    public async Task ReservedNames_MatchClrAndEnumMemberNamesExactly()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new ReservedEnumValueAnalyzer(), """
            using MessagePack;
            using System.Runtime.Serialization;
            [ReservedEnumValue("Cancelled")]
            [ReservedEnumValue("old-name")]
            public enum Status
            {
                [EnumMember(Value = "new-name")] Cancelled,
                [EnumMember(Value = "old-name")] Refunded,
                [EnumMember(Value = "OLD-NAME")] Other,
                CANCELLED,
            }
            """);
        Assert.Equal(2, diagnostics.Length);
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'Status.Cancelled' reuses reserved enum name 'Cancelled'"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'Status.Refunded' reuses reserved enum name 'old-name'"));
    }

    [Fact]
    public async Task ReservedNames_IncludeEveryReadAlias()
    {
        var declaration = typeof(MessagePackObjectAttribute).Assembly.GetType("MessagePack.EnumAliasAttribute") is not null ? "" : """
            namespace MessagePack
            {
                [System.AttributeUsage(System.AttributeTargets.Field, AllowMultiple = true)]
                public sealed class EnumAliasAttribute : System.Attribute { public EnumAliasAttribute(string name) { } }
            }
            """;
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new ReservedEnumValueAnalyzer(), $$"""
            using MessagePack;
            {{declaration}}
            [ReservedEnumValue("Retired")]
            public enum Status
            {
                [EnumAlias("Other"), EnumAlias("Retired")] Current,
                [EnumAlias("RETIRED")] Another,
            }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("MsgPack116", diagnostic.Id);
        Assert.Contains("'Status.Current' reuses reserved enum name 'Retired'", diagnostic.GetMessage());
    }

    [Fact]
    public async Task NonConflictingReservations_DoNotMatchBitPatternsOrOtherEnums()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new ReservedEnumValueAnalyzer(), """
            using MessagePack;
            [System.Flags]
            [ReservedEnumValue(0)]
            [ReservedEnumValue(1)]
            [ReservedEnumValue(-1)]
            [ReservedEnumValue("Old")]
            public enum Access : ulong { Write = 2, Both = 3, All = ulong.MaxValue }
            public enum Other { Old = 1 }
            """);
        Assert.Empty(diagnostics);
    }
}
