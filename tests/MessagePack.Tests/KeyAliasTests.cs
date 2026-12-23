using MessagePack.SourceGenerator.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace MessagePack.Tests;

public class KeyAliasTests
{
    static readonly MessagePackSerializerOptions Reflection = new(new MessagePackFormatterResolver(
        [BuiltInFormatterFactory.Instance, new ReflectionFormatterFactory(annotatedOnly: true)]));

    static readonly MessagePackSerializerOptions[] Tiers = [MessagePackSerializerOptions.DefaultAot, Reflection];

    [MessagePackObject]
    public sealed record Profile([property: Key("displayName"), KeyAlias("name"), KeyAlias("名前")] string DisplayName);

    [Theory]
    [InlineData("displayName")]
    [InlineData("name")]
    [InlineData("名前")]
    public void EachNameSatisfiesTheRequiredConstructorParameterAndWritesOnlyTheCanonicalKey(string key)
    {
        var payload = MessagePackSerializer.Serialize(new Dictionary<string, string> { [key] = "Ada" });
        var canonical = MessagePackSerializer.Serialize(new Dictionary<string, string> { ["displayName"] = "Ada" });
        foreach (var options in Tiers)
        {
            var profile = MessagePackSerializer.Deserialize<Profile>(payload, options)!;
            Assert.Equal("Ada", profile.DisplayName);
            Assert.Equal(canonical, MessagePackSerializer.Serialize(profile, options));
        }
    }

    [Theory]
    [InlineData("displayName", "name")]
    [InlineData("name", "displayName")]
    [InlineData("name", "名前")]
    public void TwoNamesForOneMemberAreDuplicateInput(string first, string second)
    {
        var payload = MessagePackSerializer.Serialize(new Dictionary<string, string> { [first] = "Ada", [second] = "Grace" });
        foreach (var options in Tiers)
        {
            var error = Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<Profile>(payload, options));
            Assert.Contains("same key more than once", error.Message);
        }
    }

    [MessagePackObject(KeyNamingPolicy.CamelCase)]
    public class Inventory
    {
        // This property is filtered out after constructor selection, changing the field's slot index.
        public int Computed => throw new InvalidOperationException();

        [KeyAlias("StockCount")]
        public int ItemCount;
    }

    [Fact]
    public void NamingPolicyAppliesToTheMemberNameOnly()
    {
        var payload = MessagePackSerializer.Serialize(new Dictionary<string, int> { ["stockCount"] = 1, ["StockCount"] = 2 });
        var canonical = MessagePackSerializer.Serialize(new Dictionary<string, int> { ["itemCount"] = 2 });
        foreach (var options in Tiers)
        {
            var inventory = MessagePackSerializer.Deserialize<Inventory>(payload, options)!;
            Assert.Equal(2, inventory.ItemCount);
            Assert.Equal(canonical, MessagePackSerializer.Serialize(inventory, options));
        }
    }

    [MessagePackObject(true)]
    public class WithPacket
    {
        [KeyAlias("old")]
        public required int Value { get; set; }
        public MessagePackUnknownMembers? Extra { get; set; }
    }

    [Fact]
    public void AliasesAreKnownKeysForCaptureAndReplay()
    {
        var payload = MessagePackSerializer.Serialize(new Dictionary<string, int> { ["old"] = 7 });
        var value = MessagePackSerializer.Deserialize<WithPacket>(payload)!;
        Assert.Equal(7, value.Value);
        Assert.Null(value.Extra);

        value.Extra = MessagePackSerializer.Deserialize<UnkPacketOnly>(payload)!.Extra;
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Serialize(value));
    }

    [Theory]
    [InlineData("[Key(0), KeyAlias(\"old\")] public int A;", "MsgPack008", "requires a string key")]
    [InlineData("[Key(\"a\"), KeyAlias(\"a\")] public int A;", "MsgPack003", "\"a\" more than once")]
    [InlineData("[Key(\"a\"), KeyAlias(\"old\"), KeyAlias(\"old\")] public int A;", "MsgPack003", "\"old\" more than once")]
    [InlineData("[Key(\"a\"), KeyAlias(\"b\")] public int A; [Key(\"b\")] public int B;", "MsgPack003", "\"b\" more than once")]
    [InlineData("[Key(\"b\")] public int B; [Key(\"a\"), KeyAlias(\"b\")] public int A;", "MsgPack003", "\"b\" more than once")]
    [InlineData("[Key(\"a\"), KeyAlias(\"old\")] public int A; [Key(\"b\"), KeyAlias(\"old\")] public int B;", "MsgPack003", "\"old\" more than once")]
    public void InvalidAliasesAreRejectedInBothTiers(string members, string diagnosticId, string message)
    {
        AssertInvalid($"using MessagePack; [MessagePackObject] public class Invalid {{ {members} }}", diagnosticId, message);
    }

    [Fact]
    public void AliasCannotReuseAPolicyDerivedKeyEvenWhenGenerationIsSuppressed()
    {
        AssertInvalid("""
            using MessagePack;
            [MessagePackObject(KeyNamingPolicy.CamelCase, SuppressSourceGeneration = true)]
            public class Invalid
            {
                [KeyAlias("itemCount")] public int Total;
                public int ItemCount;
            }
            """, "MsgPack003", "\"itemCount\" more than once");
    }

    [Fact]
    public void AliasCannotClaimTheLegacyKeyOfAShadowedMember()
    {
        var legacyKey = $"Middle`1[[{typeof(int).AssemblyQualifiedName}]].X";
        AssertInvalid($$"""
            using MessagePack;
            public class Base { public int X; }
            public class Middle<T> : Base { public new int X; }
            [MessagePackObject(true)]
            public class Invalid : Middle<int> { [KeyAlias("{{legacyKey}}")] public int Y; }
            """, "MsgPack003", legacyKey);
    }

    static void AssertInvalid(string source, string diagnosticId, string message)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(source);
        var driver = CSharpGeneratorDriver.Create([new MessagePackGenerator().AsSourceGenerator()], parseOptions: (CSharpParseOptions)compilation.SyntaxTrees[0].Options);
        var result = driver.RunGenerators(compilation).GetRunResult();
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(diagnosticId, diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage());
        Assert.DoesNotContain(result.GeneratedTrees, t => t.FilePath.Contains("InvalidFormatter", StringComparison.Ordinal));

        var type = AnalyzerTestHost.CompileAndLoad(source, withGenerator: false).GetType("Invalid")!;
        var error = Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Serialize(type, Activator.CreateInstance(type), Reflection));
        Assert.Contains(message, error.Message);
    }
}
