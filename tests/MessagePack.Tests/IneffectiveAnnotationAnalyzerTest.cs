using MessagePack.SourceGenerator.Analyzers;

namespace MessagePack.Tests;

// MsgPack110: annotations the serializer silently ignores — [Key]+[IgnoreMember] on one
// member, [Key]/[IgnoreMember] on statics, and [Key] on a struct/sealed class that
// carries no type annotation (nothing can inherit it into an annotated hierarchy, and
// contractless never reads [Key]), and [Key] on a non-public member without AllowPrivate = true.
public class IneffectiveAnnotationAnalyzerTest
{
    [Fact]
    public async Task KeyAndIgnoreTogether_Reports()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)]
                [IgnoreMember]
                public int X { get; set; }
            }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(IneffectiveAnnotationAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Contains("both", diagnostic.GetMessage());
    }

    [Fact]
    public async Task KeyOnStaticMember_Reports()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public int X { get; set; }
                [Key(1)] public static int Counter { get; set; }
            }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("static", diagnostic.GetMessage());
    }

    [Fact]
    public async Task KeyOnSealedUnannotatedType_Reports()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;
            public sealed class Plain
            {
                [Key(0)] public int X { get; set; }
            }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("cannot serve as a base type", diagnostic.GetMessage());
    }

    [Fact]
    public async Task IgnoreMemberOnSealedUnannotatedType_Silent()
    {
        // the contractless tier honors [IgnoreMember], so it is NOT a dead annotation
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;
            public sealed class Plain
            {
                public int X { get; set; }
                [IgnoreMember] public string? Skip { get; set; }
            }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task KeyOnUnsealedUnannotatedBase_Silent()
    {
        // a derived [MessagePackObject] type honors a base member's [Key]
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;
            public class PlainBase
            {
                [Key(0)] public int X { get; set; }
            }
            [MessagePackObject]
            public class Derived : PlainBase
            {
                [Key(1)] public int Y { get; set; }
            }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task AnnotatedTypes_Silent()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;
            using System.Runtime.Serialization;
            [MessagePackObject]
            public sealed class Holder
            {
                [Key(0)] public int X { get; set; }
                [IgnoreMember] public string? Skip { get; set; }
            }
            [DataContract]
            public sealed class Contracted
            {
                [DataMember(Order = 0)] public int X { get; set; }
                [IgnoreDataMember] public string? Skip { get; set; }
            }
            """);
        Assert.Empty(diagnostics);
    }

    // [Key] on a member discovery never sees without AllowPrivate: non-public members, and public
    // properties whose getter is non-public. A public property with a private setter is discovered
    // (the getter is public), so it stays silent.
    [Fact]
    public async Task KeyOnNonPublicMember_WithoutAllowPrivate_Reports()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public int X { get; set; }
                [Key(1)] public int Half { get; private set; }
                [Key(2)] private int secret;
                [Key(3)] internal int Score { get; set; }
                [Key(4)] public int Hidden { private get; set; }
                [Key(5)] protected int Inherited;
            }
            """);
        Assert.Equal(4, diagnostics.Length);
        Assert.All(diagnostics, d => Assert.Equal(IneffectiveAnnotationAnalyzer.DiagnosticId, d.Id));
        Assert.All(diagnostics, d => Assert.Contains("AllowPrivate = true", d.GetMessage()));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("Holder.secret") && d.GetMessage().Contains("it is not public"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("Holder.Score"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("Holder.Hidden") && d.GetMessage().Contains("its getter is not public"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("Holder.Inherited"));
    }

    [Fact]
    public async Task KeyOnNonPublicMember_WithAllowPrivate_Silent()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;
            [MessagePackObject(AllowPrivate = true)]
            public partial class Holder
            {
                [Key(0)] public int X { get; set; }
                [Key(1)] private int secret;
                [Key(2)] public int Hidden { private get; set; }
            }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task NonPublicMember_WithoutKey_Silent()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public int X { get; set; }
                private int cache;
                [IgnoreMember] private int ignored;
            }
            """);
        Assert.Empty(diagnostics);
    }

    // [NonSerialized] takes a field out in every mode, with a [Key] too (v3 did the same): the key was dead without a
    // word. Issue 2214, where the attribute is kept for another serializer and the field is meant to be written.
    [Fact]
    public async Task KeyOnNonSerializedField_Reports()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using System;
            using MessagePack;
            [MessagePackObject]
            [Serializable]
            public class SomeClass
            {
                [Key(1)] [NonSerialized] public string SomeField;
            }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(IneffectiveAnnotationAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Equal("SomeField", diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan));
        var message = diagnostic.GetMessage();
        Assert.Contains("'SomeClass.SomeField' carries [Key] and [NonSerialized]", message);
        Assert.Contains("move the [Key] to a property", message);
    }

    [Theory]
    [InlineData("[MessagePackObject]")]
    [InlineData("[MessagePackObject(AllowPrivate = true)]")]
    public async Task KeyOnNonPublicNonSerializedField_ReportsNonSerialized(string objectAttribute)
    {
        // AllowPrivate would not bring the field back, so that is not the advice to give
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), $$"""
            using System;
            using MessagePack;
            {{objectAttribute}}
            public partial class Holder
            {
                [Key(0)] public int X { get; set; }
                [Key(1)] [NonSerialized] private int cache;
                public int Read() => cache;
            }
            """);
        Assert.Contains("[NonSerialized]", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task NonSerializedField_WithoutKey_Silent()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using System;
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public int X { get; set; }
                [NonSerialized] public int Cache;
            }
            """);
        Assert.Empty(diagnostics);
    }

    // A type written as a map keys its members by name, and an int [Key] on one of them is not used (v3's rule, kept in
    // both tiers): the key was dead without a word. A string [Key] is the member's key there, and says nothing.
    [Theory]
    [InlineData("[MessagePackObject(true)]")]
    [InlineData("[MessagePackObject(keyAsPropertyName: true)]")]
    [InlineData("[MessagePackObject(KeyNamingPolicy.CamelCase)]")]
    public async Task IntKeyOnATypeWrittenAsAMap_Reports(string objectAttribute)
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), $$"""
            using MessagePack;
            {{objectAttribute}}
            public class Holder
            {
                [Key(0)] public int Id { get; set; }
                [Key("n")] public string Name { get; set; }
                public int Plain { get; set; }
                [Key(1)] public int Field;
            }
            """);
        Assert.Equal(2, diagnostics.Length);
        Assert.All(diagnostics, static d => Assert.Equal(IneffectiveAnnotationAnalyzer.DiagnosticId, d.Id));
        var texts = diagnostics.Select(static d => d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan)).OrderBy(static t => t, StringComparer.Ordinal).ToArray();
        Assert.Equal(["Field", "Id"], texts);
        var message = diagnostics.First(static d => d.GetMessage().Contains("'Holder.Id'")).GetMessage();
        Assert.Contains("[Key(0)]", message);
        Assert.Contains("written as a map", message);
    }

    [Fact]
    public async Task IntKeyOnATypeWrittenAsAnArray_Silent()
    {
        var diagnostics = await AnalyzerTestHost.RunAnalyzerAsync(new IneffectiveAnnotationAnalyzer(), """
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public int Id { get; set; }
            }

            [MessagePackObject(false)]
            public class Explicit
            {
                [Key(0)] public int Id { get; set; }
            }

            [MessagePackObject]
            public class StringKeyed
            {
                [Key("id")] public int Id { get; set; }
            }
            """);
        Assert.Empty(diagnostics);
    }

    // what the warning says, run in both tiers: the int key is not used, the member is keyed by its name
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IntKeyOnATypeWrittenAsAMap_IsNotUsed(bool withGenerator)
    {
        var assembly = AnalyzerTestHost.CompileAndLoad(
            """
            using MessagePack;

            [MessagePackObject(true)]
            public class Holder
            {
                [Key(5)] public int Id { get; set; }
                [Key("n")] public string Name { get; set; }
            }

            public static class Probe
            {
                public static string Run() => MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(new Holder { Id = 1, Name = "x" }));
            }
            """,
            withGenerator);
        Assert.Equal("""{"Id":1,"n":"x"}""", (string)assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null)!);
    }

    // what the warning says, run: the field is written by neither tier, and the key on a property that forwards to the
    // field is
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KeyOnNonSerializedField_IsNotWritten_AndTheForwardingPropertyIs(bool withGenerator)
    {
        var assembly = AnalyzerTestHost.CompileAndLoad(
            """
            using System;
            using MessagePack;

            [MessagePackObject]
            public class Keyed
            {
                [Key(0)] public int Other;
                [Key(1)] [NonSerialized] public string SomeField;
            }

            [MessagePackObject]
            public class Forwarded
            {
                [Key(0)] public int Other;
                [NonSerialized] public string SomeField;
                [Key(1)] public string SomeFieldValue { get => SomeField; set => SomeField = value; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var keyed = MessagePackSerializer.Serialize(new Keyed { Other = 7, SomeField = "x" });
                    var forwarded = MessagePackSerializer.Serialize(new Forwarded { Other = 7, SomeField = "x" });
                    return MessagePackSerializer.ConvertToJson(keyed) + " " + MessagePackSerializer.ConvertToJson(forwarded)
                        + " " + MessagePackSerializer.Deserialize<Forwarded>(forwarded).SomeField
                        + " " + (MessagePackSerializer.Deserialize<Keyed>(forwarded).SomeField ?? "null");
                }
            }
            """,
            withGenerator);
        Assert.Equal("""[7] [7,"x"] x null""", (string)assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null)!);
    }
}
