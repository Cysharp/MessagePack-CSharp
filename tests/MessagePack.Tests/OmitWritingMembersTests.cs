using MessagePack.SourceGenerator.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MessagePack.Tests;

// [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]: a string-keyed type leaves members out
// of the map it writes, the null ones or the ones holding their type's default value. Issue 678. Only the write side
// changes: a reader already keeps a member as the type constructs it when its key is absent. The option is the
// generated formatter's; the reflection tier refuses a type that sets it.
public class OmitWritingMembersTests
{
    const string Header = """
        #nullable enable
        using System;
        using System.Collections.Generic;
        using MessagePack;

        public static class Json
        {
            public static string Of<T>(T value) => MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(value));
            public static string Of<T>(T value, MessagePackSerializerOptions options) => MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(value, options));
        }

        """;

    [Fact]
    public void Null_LeavesNullMembersOut_AndNothingElse()
    {
        var lines = Run("""
            public enum Mode { Zero, One }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public class T
            {
                public int Id { get; set; }
                public string? Name { get; set; }
                public int? Count { get; set; }
                public List<int>? Items { get; set; }
                public Mode? Mode { get; set; }
                public bool Flag { get; set; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var empty = new T();
                    var full = new T { Id = 7, Name = "n", Count = 0, Items = new List<int>(), Mode = Mode.Zero, Flag = true };
                    var back = MessagePackSerializer.Deserialize<T>(MessagePackSerializer.Serialize(empty));
                    return Json.Of(empty) + "\n" + Json.Of(full) + "\n"
                        + (back.Name is null && back.Count is null && back.Items is null && back.Mode is null ? "nulls read back as null" : "changed");
                }
            }
            """);
        Assert.Equal(
            [
                // a zero and a false are values: only null is left out
                """{"Id":0,"Flag":false}""",
                """{"Id":7,"Name":"n","Count":0,"Items":[],"Mode":0,"Flag":true}""",
                "nulls read back as null",
            ],
            lines);
    }

    [Fact]
    public void DefaultValue_LeavesDefaultsOut()
    {
        var lines = Run("""
            public enum Mode { Zero, One }

            public struct Point
            {
                public int X;
                public int Y;
            }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.DefaultValue)]
            public class T
            {
                public int Id { get; set; }
                public long Big { get; set; }
                public bool Flag { get; set; }
                public double Ratio { get; set; }
                public char Letter { get; set; }
                public Mode Mode { get; set; }
                public string? Name { get; set; }
                public int? Count { get; set; }
                public Guid Guid { get; set; }
                public DateTime When { get; set; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var set = new T { Id = 7, Big = 8, Flag = true, Ratio = 0.5, Letter = 'a', Mode = Mode.One, Name = "", Count = 0 };
                    var back = MessagePackSerializer.Deserialize<T>(MessagePackSerializer.Serialize(new T()));
                    return Json.Of(new T()) + "\n" + Json.Of(set) + "\n" + back.Id + "," + back.Flag + "," + (back.Name ?? "null");
                }
            }
            """);
        Assert.Equal(
            [
                "{}",
                // an empty string and a Nullable holding 0 are not the default of their type
                """{"Id":7,"Big":8,"Flag":true,"Ratio":0.5,"Letter":97,"Mode":1,"Name":"","Count":0}""",
                "0,False,null",
            ],
            lines);
    }

    [Fact]
    public void Never_IsTheDefault_AndWritesEveryMember()
    {
        var lines = Run("""
            [MessagePackObject(true)]
            public class Plain
            {
                public int Id { get; set; }
                public string? Name { get; set; }
            }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Never)]
            public class Explicit
            {
                public int Id { get; set; }
                public string? Name { get; set; }
            }

            public static class Probe
            {
                public static string Run() => Json.Of(new Plain()) + "\n" + Json.Of(new Explicit());
            }
            """);
        Assert.Equal(["""{"Id":0,"Name":null}""", """{"Id":0,"Name":null}"""], lines);
    }

    [Fact]
    public void MembersTheReaderNeeds_AreAlwaysWritten()
    {
        var lines = Run("""
            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.DefaultValue)]
            public class T
            {
                public T(int fromConstructor, int withDefault = 5)
                {
                    FromConstructor = fromConstructor;
                    WithDefault = withDefault;
                }

                // a missing key would be a missing required member, or a missing constructor argument
                public required int Required { get; set; }
                public required string? RequiredNullable { get; set; }
                public int FromConstructor { get; }

                // the parameter has a default, which is what a reader passes for a missing key
                public int WithDefault { get; }

                // declared non-nullable: a null here is refused when it is written, as without the option
                public string Label { get; set; } = "";

                public int Plain { get; set; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var value = new T(0, 0) { Required = 0, RequiredNullable = null };
                    var json = Json.Of(value);
                    var back = MessagePackSerializer.Deserialize<T>(MessagePackSerializer.Serialize(value));
                    string refused;
                    try
                    {
                        value.Label = null!;
                        refused = Json.Of(value);
                    }
                    catch (MessagePackSerializationException)
                    {
                        refused = "a null in a non-nullable member is still refused";
                    }
                    return json + "\n" + back.WithDefault + "\n" + refused;
                }
            }
            """);
        Assert.Equal(
            [
                """{"Required":0,"RequiredNullable":null,"FromConstructor":0,"Label":""}""",
                "5", // WithDefault was 0 and was left out: the reader passed the parameter's default, which is the documented cost
                "a null in a non-nullable member is still refused",
            ],
            lines);
    }

    [Fact]
    public void WorksWithTheOtherTypeOptions()
    {
        var lines = Run("""
            [MessagePackObject(KeyNamingPolicy.CamelCase, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public class Camel
            {
                public int UserId { get; set; }
                public string? DisplayName { get; set; }
            }

            [MessagePackObject(OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public class Keyed
            {
                [Key("id")] public int Id { get; set; }
                [Key("name")] public string? Name { get; set; }
            }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null, AllowCircularReferences = true)]
            public class Node
            {
                public string? Name { get; set; }
                public Node? Next { get; set; }
            }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public class Tolerant
            {
                public string? Name { get; set; }
                public MessagePackUnknownMembers? Unknown { get; set; }
            }

            [MessagePackObject(true)]
            public class Wider
            {
                public string? Name { get; set; }
                public int Extra { get; set; }
            }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public class Box<TItem>
            {
                public TItem? Item { get; set; }
                public int Count { get; set; }
            }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.DefaultValue)]
            public class DefaultBox<TItem>
            {
                public TItem? Item { get; set; }
            }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null, AllowPrivate = true)]
            public partial class Private
            {
                string? secret;
                int count;
                public void Set(string? s, int c) { secret = s; count = c; }
            }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public struct Value
            {
                public string? Name { get; set; }
                public int Id { get; set; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var node = new Node { Name = "a" };
                    node.Next = node;
                    var loop = MessagePackSerializer.Deserialize<Node>(MessagePackSerializer.Serialize(node));

                    // a wider writer's member survives a round trip through the narrower type, next to an omitted one
                    var tolerant = MessagePackSerializer.Deserialize<Tolerant>(MessagePackSerializer.Serialize(new Wider { Name = null, Extra = 3 }));

                    var set = new Private();
                    set.Set("s", 1);
                    var aot = new MessagePackSerializerOptions(MessagePackFormatterFactory.DefaultAot);
                    return string.Join("\n",
                        Json.Of(new Camel { UserId = 1 }),
                        Json.Of(new Keyed { Id = 1 }),
                        Json.Of(new Keyed { Id = 1, Name = "n" }),
                        ReferenceEquals(loop, loop.Next) ? "the cycle survives" : "the cycle is lost",
                        Json.Of(tolerant),
                        Json.Of(new Box<string> { Count = 1 }),
                        Json.Of(new Box<string> { Item = "x", Count = 1 }),
                        Json.Of(new Box<int> { Count = 1 }),
                        Json.Of(new DefaultBox<int>()),
                        Json.Of(new DefaultBox<int> { Item = 2 }),
                        Json.Of(new Private()),
                        Json.Of(set),
                        Json.Of(new Value { Id = 2 }),
                        Json.Of(new Camel { UserId = 1 }, aot));
                }
            }
            """);
        Assert.Equal(
            [
                """{"userId":1}""",
                """{"id":1}""",
                """{"id":1,"name":"n"}""",
                "the cycle survives",
                """{"Extra":3}""",
                """{"Count":1}""",
                """{"Item":"x","Count":1}""",
                """{"Item":0,"Count":1}""", // an int is never null
                "{}",
                """{"Item":2}""",
                """{"count":0}""",
                """{"secret":"s","count":1}""",
                """{"Id":2}""",
                """{"userId":1}""",
            ],
            lines);
    }

    [Fact]
    public void ManyMembers_TheHeaderCountsWhatIsWritten()
    {
        // more than 15 entries is another header token, and here the count is only known at run time
        var members = string.Join("\n", Enumerable.Range(0, 20).Select(static i => $"    public string? M{i} {{ get; set; }}"));
        var lines = Run($$"""
            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public class T
            {
            {{members}}
            }

            public static class Probe
            {
                public static string Run()
                {
                    var few = new T { M3 = "a", M19 = "b" };
                    var all = new T();
                    foreach (var property in typeof(T).GetProperties())
                    {
                        property.SetValue(all, "v");
                    }
                    var bytes = MessagePackSerializer.Serialize(all);
                    var back = MessagePackSerializer.Deserialize<T>(bytes);
                    return Json.Of(few) + "\n" + bytes[0].ToString("x2") + " " + (back.M0 == "v" && back.M19 == "v" ? "all 20 read back" : "lost");
                }
            }
            """);
        Assert.Equal(["""{"M3":"a","M19":"b"}""", "de all 20 read back"], lines);
    }

    [Theory]
    [InlineData("an int-keyed type", """
        [MessagePackObject(OmitWritingMembers = OmitWritingMembersPolicy.Null)]
        public class T
        {
            [Key(0)] public string? Name { get; set; }
        }
        """, "array")]
    [InlineData("a type left to the reflection tier on request", """
        [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null, SuppressSourceGeneration = true)]
        public class T
        {
            public string? Name { get; set; }
        }
        """, "SuppressSourceGeneration")]
    [InlineData("a type the generator skips", """
        public class Outer<TItem>
        {
            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public class T
            {
                public string? Name { get; set; }
            }
        }
        """, "source-generated formatter")]
    public void WhereTheOptionCannotApply_ItIsAnError(string where, string types, string says)
    {
        _ = where;
        var diagnostics = RunGenerator(Header + types).Diagnostics;
        var error = Assert.Single(diagnostics, static d => d.Id == "MsgPack025");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        var message = error.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("OmitWritingMembers", message);
        Assert.Contains(says, message);
    }

    [Fact]
    public void MembersTypedByATypeParameter_FollowItsConstraint()
    {
        // 4.1.0 emitted a null test for every member typed by a type parameter, which does not compile when the
        // parameter is constrained to struct (CS0037): the consumer's build failed in generated code. Such a member
        // is never null and is always written; T? of it is Nullable<T> and is left out when null.
        var lines = Run("""
            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public class Box<T> where T : struct
            {
                public T Value { get; set; }
                public T? Maybe { get; set; }
            }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public class Unmanaged<T> where T : unmanaged
            {
                public T Value { get; set; }
            }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public class Open<T>
            {
                public T? Value { get; set; }
            }

            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.DefaultValue)]
            public class Defaults<T> where T : struct
            {
                public T Value { get; set; }
                public T? Maybe { get; set; }
            }

            public static class Probe
            {
                public static string Run() => string.Join("\n",
                    Json.Of(new Box<int> { Value = 0, Maybe = null }),
                    Json.Of(new Box<int> { Value = 0, Maybe = 0 }),
                    Json.Of(MessagePackSerializer.Deserialize<Box<int>>(MessagePackSerializer.Serialize(new Box<int> { Value = 7, Maybe = null }))),
                    Json.Of(new Unmanaged<long>()),
                    Json.Of(new Open<string>()),
                    Json.Of(new Open<string> { Value = "a" }),
                    Json.Of(new Open<int>()),
                    Json.Of(new Defaults<int> { Value = 0, Maybe = 0 }),
                    Json.Of(new Defaults<int> { Value = 1, Maybe = null }));
            }
            """);
        Assert.Equal(
            [
                """{"Value":0}""",
                """{"Value":0,"Maybe":0}""",
                """{"Value":7}""",
                """{"Value":0}""",
                "{}",
                """{"Value":"a"}""",
                """{"Value":0}""",
                """{"Maybe":0}""",
                """{"Value":1}""",
            ],
            lines);
    }

    [Fact]
    public void TheReflectionTier_RefusesTheType()
    {
        // without the generator the type reaches ReflectionObjectFormatter, which writes every member: serving it
        // would produce another wire form for the same declaration
        var assembly = AnalyzerTestHost.CompileAndLoad(
            Header + """
            [MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
            public class T
            {
                public string? Name { get; set; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    try
                    {
                        return Json.Of(new T());
                    }
                    catch (MessagePackSerializationException ex)
                    {
                        return "throws: " + ex.Message;
                    }
                }
            }
            """,
            withGenerator: false);
        var outcome = (string)assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null)!;
        Assert.StartsWith("throws: ", outcome);
        Assert.Contains("OmitWritingMembers", outcome);
        Assert.Contains("source-generated formatter", outcome);
    }

    static string[] Run(string types)
    {
        var assembly = AnalyzerTestHost.CompileAndLoad(Header + types, withGenerator: true);
        return ((string)assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null)!).Split('\n');
    }

    static GeneratorDriverRunResult RunGenerator(string source)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(source, "OmitProbe");
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees[0].Options;
        var driver = CSharpGeneratorDriver.Create([new MessagePackGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        return driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _, CancellationToken.None).GetRunResult();
    }
}
