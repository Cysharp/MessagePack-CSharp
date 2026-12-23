using MessagePack.SourceGenerator.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MessagePack.Tests;

public class ReservationTests
{
    static void AssertReuse(string source, string key)
    {
        var compilation = AnalyzerTestHost.CreateCompilation("using MessagePack;\n" + source);
        Assert.Empty(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees[0].Options;
        var driver = CSharpGeneratorDriver.Create([new MessagePackGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        var result = driver.RunGenerators(compilation).GetRunResult();
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("MsgPack033", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(key, diagnostic.GetMessage());
        Assert.DoesNotContain(result.GeneratedTrees, static t => t.FilePath.Contains("ReusedFormatter"));
    }

    [Fact]
    public void ReservedIndex_OnStruct()
    {
        AssertReuse("""
            [MessagePackObject, ReservedKey(1), ReservedKey(2)]
            public struct Reused { [Key(2)] public int NewCounter; }
            """, "2");
    }

    [Fact]
    public void ReservedIndex_InheritedByDerivedType()
    {
        AssertReuse("""
            [MessagePackObject, ReservedKey(1)]
            public class Base { [Key(0)] public int Id { get; set; } }
            [MessagePackObject]
            public class Reused : Base { [Key(1)] public int NewCounter { get; set; } }
            """, "1");
    }

    [Fact]
    public void SuppressingGenerationStillChecksTheDeclaration()
    {
        AssertReuse("""
            [MessagePackObject(SuppressSourceGeneration = true), ReservedKey("retired")]
            public class Reused { [Key("retired")] public int NewCounter { get; set; } }
            """, "retired");
    }

    [Theory]
    [InlineData("MessagePackObject", "[Key(\"oldName\")] public int NewName;")]
    [InlineData("MessagePackObject(true)", "public int oldName { get; set; }")]
    [InlineData("MessagePackObject(KeyNamingPolicy.CamelCase)", "public int OldName { get; set; }")]
    public void ReservedMapKey_UsesTheSerializedName(string options, string member)
    {
        AssertReuse($$"""
            [{{options}}, ReservedKey("oldName")]
            public class Reused { {{member}} }
            """, "oldName");
    }

    [Theory]
    [InlineData("UnionTag<Case>(7)")]
    [InlineData("UnionTag(typeof(Case), 7)")]
    public void ReservedTag_RejectsBothAttributeForms(string tag)
    {
        AssertReuse($$"""
            [MessagePackObject, {{tag}}, ReservedUnionTag(7)]
            public interface Reused { }
            [MessagePackObject] public class Case : Reused { }
            """, "7");
    }

    [Fact]
    public void IgnoredMembersAndOverriddenNamesDoNotConflict()
    {
        var bytes = MessagePackSerializer.Serialize(new ReservedMap { OldName = 5 }, MessagePackSerializerOptions.DefaultAot);
        Assert.Equal("""{"current":5}""", MessagePackSerializer.ConvertToJson(bytes));
    }

    [Fact]
    public void MemberKeysAndUnionTagsAreIndependent()
    {
        // Tag 1 is valid although member 1 was retired, as is member 0 despite tag 0 being retired.
        // Unused index 1 is padded with nil. Reserving index 100 does not extend the array.
        var bytes = MessagePackSerializer.Serialize<ReservedRoot>(new ReservedLeaf { Id = 7, Count = 3 }, MessagePackSerializerOptions.DefaultAot);
        Assert.Equal(new byte[] { 0x92, 1, 0x93, 7, 0xc0, 3 }, bytes);

        byte[] old = [0x92, 0, 0x91, 7]; // [0, [7]] uses the retired tag
        Assert.Null(MessagePackSerializer.Deserialize<ReservedRoot>(old, MessagePackSerializerOptions.DefaultAot));
    }

    [Fact]
    public void ReservedIndex_PreservesUnknownMemberFromOldPayload()
    {
        byte[] old = [0x93, 7, 5, 3];
        var value = MessagePackSerializer.Deserialize<ReservedLeaf>(old, MessagePackSerializerOptions.DefaultAot)!;
        Assert.Equal(1, value.Extra!.Count);
        Assert.Equal(old, MessagePackSerializer.Serialize(value, MessagePackSerializerOptions.DefaultAot));
    }

    [ReservedEnumValue(1), ReservedEnumValue("Cancelled")]
    public enum Status { None = 0, Shipped = 2 }

    [Fact]
    public void ReservedEnumNumber_StillRoundTripsAsAnUndefinedValue()
    {
        byte[] old = [1];
        var status = MessagePackSerializer.Deserialize<Status>(old);
        Assert.Equal((Status)1, status);
        Assert.Equal(old, MessagePackSerializer.Serialize(status));
    }
}

[MessagePackObject(KeyNamingPolicy.CamelCase)]
[ReservedKey("oldName"), ReservedKey("retired"), ReservedKey("Current")]
public class ReservedMap
{
    [Key("current")] public int OldName { get; set; }
    [IgnoreMember] public int Retired { get; set; }
}

[MessagePackObject, UnionTag<ReservedLeaf>(1)]
[ReservedKey(1), ReservedUnionTag(0)]
public abstract class ReservedRoot
{
    [Key(0)] public int Id { get; set; }
}

[MessagePackObject, ReservedKey(100)]
public class ReservedLeaf : ReservedRoot
{
    [Key(2)] public int Count { get; set; }
    public MessagePackUnknownMembers? Extra { get; set; }
}
