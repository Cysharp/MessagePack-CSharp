using MessagePack.SourceGenerator.Analyzers;
using Microsoft.CodeAnalysis;

namespace MessagePack.Tests;

// A property override and the declarations it overrides can each carry [Key] or [IgnoreMember]. The nearest
// declaration that carries one of them decides whether the member is serialized: an override can take a member out
// that its base declared ([IgnoreMember] over [Key]) and, issues 2125 and 2157, put one in that its base left out
// ([Key] over [IgnoreMember]). The second direction used to be dropped without a diagnostic: an [IgnoreMember]
// anywhere in the chain won, in the generated formatter and in the reflection tier alike (v2 serialized the member).
// Every shape runs in both tiers and must give the same answer.
public class OverrideAttributePrecedenceTests
{
    // K = [Key], I = [IgnoreMember], D = [IgnoreDataMember]; Base is abstract and not annotated, Mid (when there is one)
    // overrides it abstractly, T is the [MessagePackObject] leaf. Other is a second member so that an int-keyed
    // payload shows the slot of a dropped member (nil) and a string-keyed one its absence.
    static string Types(string onBase, string? onMid, string onLeaf, bool stringKeys)
    {
        string Attributes(string code) => string.Concat(code.Select(c => c switch
        {
            'K' => stringKeys ? "[Key(\"v\")] " : "[Key(0)] ",
            'I' => "[IgnoreMember] ",
            'D' => "[System.Runtime.Serialization.IgnoreDataMember] ",
            _ => throw new ArgumentException(code),
        }));
        var otherKey = stringKeys ? "[Key(\"o\")]" : "[Key(1)]";
        var mid = onMid is null ? "" : $$"""
            public abstract class Mid : Base
            {
                {{Attributes(onMid)}}public abstract override int Value { get; set; }
            }

            """;
        return $$"""
            using MessagePack;

            public abstract class Base
            {
                {{Attributes(onBase)}}public abstract int Value { get; set; }
            }

            {{mid}}[MessagePackObject]
            public class T : {{(onMid is null ? "Base" : "Mid")}}
            {
                {{Attributes(onLeaf)}}public override int Value { get; set; }
                {{otherKey}} public int Other { get; set; }
            }

            // what a writer that serializes both members sends
            [MessagePackObject]
            public class Full
            {
                {{Attributes("K")}}public int Value { get; set; }
                {{otherKey}} public int Other { get; set; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var written = MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(new T { Value = 7, Other = 9 }));
                    var read = MessagePackSerializer.Deserialize<T>(MessagePackSerializer.Serialize(new Full { Value = 7, Other = 9 }));
                    return written + " -> " + read.Value + "," + read.Other;
                }
            }
            """;
    }

    public static IEnumerable<object?[]> Placements() =>
    [
        // base, mid, leaf, serialized
        ["I", null, "K", true], // issue 2125: the override puts the member in
        ["D", null, "K", true], // [IgnoreDataMember] is the same opt-out
        ["K", null, "I", false], // the override takes the member out
        ["K", null, "", true], // the override says nothing: the base declaration's key
        ["", null, "K", true],
        ["I", null, "", false], // the override says nothing: the base declaration's opt-out
        ["K", null, "K", true],
        ["", null, "KI", false], // both on one declaration: ignored, the key is dead (MsgPack110 says so)
        ["I", null, "KI", false],
        // three levels: the nearest declaration that says anything
        ["K", "I", "K", true],
        ["K", "I", "", false],
        ["I", "K", "", true],
        ["I", "", "K", true],
        ["K", "", "I", false],
    ];

    [Theory]
    [MemberData(nameof(Placements))]
    public void NearestDeclarationDecides_InBothTiers(string onBase, string? onMid, string onLeaf, bool serialized)
    {
        foreach (var stringKeys in new[] { false, true })
        {
            var source = Types(onBase, onMid, onLeaf, stringKeys);
            var expected = (stringKeys, serialized) switch
            {
                (false, true) => "[7,9] -> 7,9",
                (false, false) => "[null,9] -> 0,9",
                (true, true) => """{"v":7,"o":9} -> 7,9""",
                (true, false) => """{"o":9} -> 0,9""",
            };
            Assert.Equal(expected, Run(source, withGenerator: true));
            Assert.Equal(expected, Run(source, withGenerator: false));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Issue2125_KeyOnAnOverrideOfAnIgnoredAbstractProperty(bool withGenerator)
    {
        // the report's types and its 13 bytes, written by a v2 application
        var outcome = Run(
            """
            using System;
            using MessagePack;

            [MessagePackObject]
            public class LimitData : BaseData
            {
                [Key(0)] public override uint Id { init; get; }

                [Key(1)] public uint Timestamp { init; get; }

                [Key(2)] public ushort Limit { init; get; }

                [Key(3)] public sbyte Type { init; get; }
            }

            public abstract class BaseData
            {
                [IgnoreMember] public abstract uint Id { init; get; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    byte[] buffer = [148, 206, 0, 19, 216, 156, 206, 6, 19, 95, 200, 2, 1];
                    var limit = MessagePackSerializer.Deserialize<LimitData>(buffer);
                    return limit.Id + "," + limit.Timestamp + "," + limit.Limit + "," + limit.Type + " " + BitConverter.ToString(MessagePackSerializer.Serialize(limit));
                }
            }
            """,
            withGenerator);
        Assert.Equal("1300636,101933000,2,1 94-CE-00-13-D8-9C-CE-06-13-5F-C8-02-01", outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Issue2157_OverrideBoundToAConstructorParameter(bool withGenerator)
    {
        // the member is what the constructor parameter binds: with the member dropped the type had no constructor the
        // formatter could use (MsgPack004 in the generator, "no usable constructor" in the reflection tier)
        var outcome = Run(
            """
            using MessagePack;

            [MessagePackObject]
            public class Message(int value) : MessageBase
            {
                [Key(0)]
                public override int Value { get; } = value;
            }

            public abstract class MessageBase
            {
                [IgnoreMember]
                public abstract int Value { get; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var bytes = MessagePackSerializer.Serialize(new Message(5));
                    return MessagePackSerializer.ConvertToJson(bytes) + " -> " + MessagePackSerializer.Deserialize<Message>(bytes).Value;
                }
            }
            """,
            withGenerator);
        Assert.Equal("[5] -> 5", outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PayloadWrittenWhileTheMemberWasDropped(bool withGenerator)
    {
        // 4.0.0 (and 3.1 and later) dropped such a member: an int-keyed type has nil in its slot, a string-keyed one has
        // no entry for it. Read back now, the entry that is absent leaves the member at its default; the nil is what
        // any nil is for a member of that type
        var intKeyed = Types("I", null, "K", stringKeys: false).Replace(
            "MessagePackSerializer.Deserialize<T>(MessagePackSerializer.Serialize(new Full { Value = 7, Other = 9 }))",
            "MessagePackSerializer.Deserialize<T>(new byte[] { 0x92, 0xc0, 0x09 })");
        var exception = Assert.Throws<System.Reflection.TargetInvocationException>(() => Run(intKeyed, withGenerator));
        Assert.IsType<MessagePackSerializationException>(exception.InnerException);

        var stringKeyed = Types("I", null, "K", stringKeys: true).Replace(
            "MessagePackSerializer.Deserialize<T>(MessagePackSerializer.Serialize(new Full { Value = 7, Other = 9 }))",
            "MessagePackSerializer.Deserialize<T>(new byte[] { 0x81, 0xa1, 0x6f, 0x09 })");
        Assert.Equal("""{"v":7,"o":9} -> 0,9""", Run(stringKeyed, withGenerator));
    }

    [Fact]
    public async Task MemberTypeCheck_FollowsTheSameRule()
    {
        // MsgPack101 looks at the members that are serialized: the type of a member the override puts in is checked,
        // the type of one it takes out is not
        const string Template = """
            using MessagePack;

            public class Plain { }

            public abstract class Base
            {
                BASE public abstract Plain Value { get; set; }
            }

            [MessagePackObject]
            public class T : Base
            {
                LEAF public override Plain Value { get; set; }
            }
            """;

        var putIn = await AnalyzerTestHost.RunAnalyzerAsync(new SerializableMemberTypeAnalyzer(), Template.Replace("BASE", "[IgnoreMember]").Replace("LEAF", "[Key(0)]"));
        Assert.Equal(SerializableMemberTypeAnalyzer.DiagnosticId, Assert.Single(putIn).Id);

        var takenOut = await AnalyzerTestHost.RunAnalyzerAsync(new SerializableMemberTypeAnalyzer(), Template.Replace("BASE", "[Key(0)]").Replace("LEAF", "[IgnoreMember]"));
        Assert.Empty(takenOut);
    }

    [Fact]
    public void ClosedGenericInstantiation_HarvestsTheMemberTheOverridePutsIn()
    {
        // DefaultAot has no run-time tier: Dictionary<string, int> is served only because the generator saw it as the
        // type of a serialized member of Gen<int>
        var outcome = Run(
            """
            using System.Collections.Generic;
            using MessagePack;

            public abstract class GenBase<TItem>
            {
                [IgnoreMember] public abstract Dictionary<string, TItem> Map { get; set; }
            }

            [MessagePackObject]
            public class Gen<TItem> : GenBase<TItem>
            {
                [Key(0)] public override Dictionary<string, TItem> Map { get; set; }
            }

            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Gen<int> Value { get; set; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var options = new MessagePackSerializerOptions(MessagePackFormatterFactory.DefaultAot);
                    var holder = new Holder { Value = new Gen<int> { Map = new Dictionary<string, int> { ["a"] = 1 } } };
                    return MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(holder, options));
                }
            }
            """,
            withGenerator: true);
        Assert.Equal("""[[{"a":1}]]""", outcome);
    }

    [Theory]
    // the member the parameter names is taken out by the override itself
    [InlineData("[Key(0)]", "[IgnoreMember]", "value", "The parameter 'value' names a member that is not serialized: 'Message.Value' is marked")]
    // or by the base declaration, which is not in view from the derived type
    [InlineData("[IgnoreMember]", "", "value", "The parameter 'value' names a member that is not serialized: 'MessageBase.Value' is marked")]
    // or there is no such member at all
    [InlineData("[Key(0)]", "", "unrelated", "The parameter 'unrelated' matches no serialized member.")]
    public void NoUsableConstructor_NamesTheParameterThatBindsNothing(string onBase, string onOverride, string parameter, string hint)
    {
        var compilation = AnalyzerTestHost.CreateCompilation($$"""
            using MessagePack;

            [MessagePackObject]
            public class Message : MessageBase
            {
                public Message(int {{parameter}}) { Value = {{parameter}}; }

                {{onOverride}}
                public override int Value { get; }
            }

            public abstract class MessageBase
            {
                {{onBase}}
                public abstract int Value { get; }
            }
            """);
        var parseOptions = (Microsoft.CodeAnalysis.CSharp.CSharpParseOptions)compilation.SyntaxTrees[0].Options;
        var driver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create([new MessagePack.SourceGenerator.Generators.MessagePackGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        var diagnostics = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _, CancellationToken.None).GetRunResult().Diagnostics;

        var message = Assert.Single(diagnostics, static d => d.Id == "MsgPack004").GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("needs an accessible parameterless constructor", message);
        Assert.Contains(hint, message);
    }

    static string Run(string source, bool withGenerator)
    {
        var assembly = AnalyzerTestHost.CompileAndLoad(source, withGenerator);
        return (string)assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null)!;
    }
}
