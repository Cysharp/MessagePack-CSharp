using MessagePack.SourceGenerator.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MessagePack.Tests;

// [MessagePackObject(SuppressSourceGeneration = true)] leaves a type to the reflection tier. The generator used to
// return before looking at such a type, so its declaration mistakes (a member without a key, a duplicate key, ...)
// were reported nowhere and surfaced at first use, or never (a keyed member that is not read back). Issue 2234.
// The generator now validates the declaration without generating. Both halves are pinned against the reflection tier
// itself, by running it:
//   - every diagnostic reported for a suppressed type is a failure of that type in the reflection tier
//   - a shape the reflection tier serves, and generated code could not, gets no diagnostic (those shapes are what the
//     flag is for)
public class SuppressedTypeValidationTests
{
    const string Suppress = "SuppressSourceGeneration = true";

    const string Header = """
        using System;
        using MessagePack;

        """;

    // Probe.Run() does what an application would and says what happened
    const string RoundTrip = """
        public static class Probe
        {
            public static string Run()
            {
                try
                {
                    var back = MessagePackSerializer.Deserialize<T>(MessagePackSerializer.Serialize(T.Sample()));
                    return "round-trips: " + back.Describe();
                }
                catch (MessagePackSerializationException ex)
                {
                    return "throws: " + ex.Message;
                }
            }
        }
        """;

    public static IEnumerable<object[]> Mistakes() =>
    [
        [
            "a public member without a key", "MsgPack001", "needs [Key] or [IgnoreMember]",
            """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [Key(0)] public int A { get; set; }
                public int B { get; set; }
                public static T Sample() => new T { A = 1, B = 2 };
                public string Describe() => A + "," + B;
            }
            """,
        ],
        [
            "a key used twice", "MsgPack003", "declares key 0 more than once",
            """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [Key(0)] public int A { get; set; }
                [Key(0)] public int B { get; set; }
                public static T Sample() => new T { A = 1, B = 2 };
                public string Describe() => A + "," + B;
            }
            """,
        ],
        [
            "int and string keys together", "MsgPack002", "mixes int keys and string keys",
            """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [Key(0)] public int A { get; set; }
                [Key("b")] public int B { get; set; }
                public static T Sample() => new T { A = 1, B = 2 };
                public string Describe() => A + "," + B;
            }
            """,
        ],
        [
            "a negative key", "MsgPack008", "has a negative key",
            """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [Key(0)] public int A { get; set; }
                [Key(-1)] public int B { get; set; }
                public static T Sample() => new T { A = 1, B = 2 };
                public string Describe() => A + "," + B;
            }
            """,
        ],
        [
            "a [SerializationConstructor] whose parameter matches no member", "MsgPack009", "every [SerializationConstructor] parameter must match",
            """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [Key(0)] public int A { get; set; }
                [Key(1)] public int B { get; set; }
                [SerializationConstructor] public T(int a, int unrelated) { A = a; B = unrelated; }
                public static T Sample() => new T(1, 2);
                public string Describe() => A + "," + B;
            }
            """,
        ],
        [
            "[SerializationConstructor] on two constructors", "MsgPack009", "on more than one constructor",
            """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [Key(0)] public int A { get; set; }
                [Key(1)] public int B { get; set; }
                [SerializationConstructor] public T(int a) { A = a; }
                [SerializationConstructor] public T(int a, int b) { A = a; B = b; }
                public static T Sample() => new T(1, 2);
                public string Describe() => A + "," + B;
            }
            """,
        ],
        [
            "an override that changes the key", "MsgPack021", "different [Key]",
            """
            public class Base
            {
                [Key(0)] public virtual int A { get; set; }
            }

            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T : Base
            {
                [Key(1)] public override int A { get; set; }
                public static T Sample() => new T { A = 1 };
                public string Describe() => A.ToString();
            }
            """,
        ],
    ];

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void Mistake_IsReportedForASuppressedType_AndIsAFailureInTheReflectionTier(string mistake, string id, string failure, string types)
    {
        _ = mistake;
        var source = Header + types + RoundTrip;

        // the suppressed type gets the diagnostic the same declaration gets without the flag, and still no formatter
        var suppressed = RunGenerator(source);
        Assert.Contains(suppressed.Diagnostics, d => d.Id == id);
        Assert.Empty(suppressed.GeneratedTrees.Where(static t => t.FilePath.Contains("TFormatter", StringComparison.Ordinal)));
        Assert.Contains(RunGenerator(WithoutTheFlag(source)).Diagnostics, d => d.Id == id);

        // and it is a real failure where the type is served: the reflection tier refuses the same declaration
        var outcome = Run(source);
        Assert.StartsWith("throws: ", outcome);
        Assert.Contains(failure, outcome);
    }

    [Fact]
    public void KeyedMemberThatCannotBeWrittenBack_IsAWarningForASuppressedType()
    {
        // not an exception anywhere: the reflection tier serializes B and skips its payload when reading, which is
        // the case the generator's MsgPack007 warning exists for
        var source = Header + """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [Key(0)] public int A { get; set; }
                [Key(1)] public int B { get; } = 2;
                public static T Sample() => new T { A = 1 };
                public string Describe() => A + "," + B;
            }

            public static class Probe
            {
                public static string Run()
                {
                    // [7, 9]: A arrives, B does not
                    var back = MessagePackSerializer.Deserialize<T>(new byte[] { 0x92, 0x07, 0x09 });
                    return MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(T.Sample())) + " then " + back.Describe();
                }
            }
            """;

        var diagnostic = Assert.Single(RunGenerator(source).Diagnostics);
        Assert.Equal("MsgPack007", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("[1,2] then 7,2", Run(source));
    }

    // (what the same declaration gets without the flag, the declaration, what Describe() gives after a round trip)
    public static IEnumerable<object[]> ShapesTheReflectionTierServes() =>
    [
        [
            "control: a plain type", "",
            """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [Key(0)] public int A { get; set; }
                [Key(1)] public int B { get; set; }
                public static T Sample() => new T { A = 1, B = 2 };
                public string Describe() => A + "," + B;
            }
            """,
            "1,2",
        ],
        [
            "a private parameterless constructor", "MsgPack004",
            """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                T() { }
                [Key(0)] public int A { get; set; }
                public static T Sample() => new T { A = 1 };
                public string Describe() => A.ToString();
            }
            """,
            "1",
        ],
        [
            "a private [SerializationConstructor]", "MsgPack009",
            """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [SerializationConstructor] T(int a) { A = a; }
                [Key(0)] public int A { get; }
                public static T Sample() => new T(1);
                public string Describe() => A.ToString();
            }
            """,
            "1",
        ],
        [
            "AllowPrivate on a type that is not partial", "MsgPack010",
            """
            [MessagePackObject(AllowPrivate = true, SuppressSourceGeneration = true)]
            public class T
            {
                [Key(0)] int a;
                public static T Sample() => new T { a = 1 };
                public string Describe() => a.ToString();
            }
            """,
            "1",
        ],
        [
            "a readonly field under AllowPrivate", "MsgPack007",
            """
            [MessagePackObject(AllowPrivate = true, SuppressSourceGeneration = true)]
            public partial class T
            {
                [Key(0)] readonly int a;
                public T() { }
                T(int value) { a = value; } // the parameter names no member: not a constructor either tier binds
                public static T Sample() => new T(1);
                public string Describe() => a.ToString();
            }
            """,
            "1",
        ],
        [
            "a type nested in a generic type", "MsgPack005",
            """
            public class Outer<TItem>
            {
                [MessagePackObject(SuppressSourceGeneration = true)]
                public class Inner
                {
                    [Key(0)] public TItem A { get; set; }
                }
            }

            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [Key(0)] public Outer<int>.Inner Inner { get; set; }
                public static T Sample() => new T { Inner = new Outer<int>.Inner { A = 1 } };
                public string Describe() => Inner.A.ToString();
            }
            """,
            "1",
        ],
        [
            "a private nested type", "MsgPack006",
            """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [MessagePackObject(SuppressSourceGeneration = true)]
                class Hidden
                {
                    [Key(0)] public int A { get; set; }
                }

                [Key(0)] public object Slot { get; set; }
                public static T Sample() => new T { Slot = 1 };
                public string Describe() => MessagePackSerializer.Deserialize<Hidden>(MessagePackSerializer.Serialize(new Hidden { A = 1 })).A.ToString();
            }
            """,
            "1",
        ],
        [
            // 4.1.0 reported MsgPack009 here: the generator's rule (which generated types follow) does not bind a
            // member to a parameter of its type made nullable; Type.IsAssignableFrom, the reflection tier's, does
            "a constructor parameter that is the member's type made nullable", "MsgPack009",
            """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                [SerializationConstructor]
                public T(int? count) { Count = count ?? -1; }
                [Key(0)] public int Count { get; }
                public static T Sample() => new T(7);
                public string Describe() => Count.ToString();
            }
            """,
            "7",
        ],
        [
            // 4.1.0 reported MsgPack021 here: it compared the keys of the override chain before asking whether the
            // nearest declaration opts the member out, which is what the reflection tier asks first
            "an override the nearest declaration ignores, keyed differently farther up", "",
            IgnoredOverrideOfARekeyedChain,
            "0,7",
        ],
    ];

    const string IgnoredOverrideOfARekeyedChain = """
        public class Root
        {
            [Key(0)] public virtual int P { get; set; }
        }

        public class Middle : Root
        {
            [Key(1)] public override int P { get; set; }
        }

        [MessagePackObject(SuppressSourceGeneration = true)]
        public class T : Middle
        {
            [IgnoreMember] public override int P { get; set; }
            [Key(0)] public int Q { get; set; }
            public static T Sample() => new T { P = 1, Q = 7 };
            public string Describe() => P + "," + Q;
        }
        """;

    [Fact]
    public void AnIgnoredOverrideOfARekeyedChain_IsServedByGeneratedCodeToo()
    {
        // the member is out, so there is no key for the chain to disagree about: the same answer without the flag
        var source = WithoutTheFlag(Header + IgnoredOverrideOfARekeyedChain + RoundTrip);
        Assert.Empty(RunGenerator(source).Diagnostics);
        Assert.Equal("round-trips: 0,7", Run(source));
    }

    [Theory]
    [MemberData(nameof(ShapesTheReflectionTierServes))]
    public void ShapeTheReflectionTierServes_GetsNoDiagnostic(string shape, string idWithoutTheFlag, string types, string described)
    {
        _ = shape;
        var source = Header + types + RoundTrip;

        Assert.Empty(RunGenerator(source).Diagnostics);
        if (idWithoutTheFlag.Length > 0)
        {
            // why the flag is there: generated code cannot express the same declaration
            Assert.Contains(RunGenerator(WithoutTheFlag(source)).Diagnostics, d => d.Id == idWithoutTheFlag);
        }
        Assert.Equal("round-trips: " + described, Run(source));
    }

    [Fact]
    public void NoUsableConstructor_IsNotAnErrorForASuppressedType()
    {
        // MsgPack004 without the flag: a generated formatter must be able to construct. The reflection tier serializes
        // such a type and populates an existing instance, and only a Deserialize that has to create one throws
        var source = Header + """
            [MessagePackObject(SuppressSourceGeneration = true)]
            public class T
            {
                public T(int unrelated) { A = unrelated; }
                [Key(0)] public int A { get; set; }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var existing = new T(0);
                    MessagePackSerializer.Deserialize(MessagePackSerializer.Serialize(new T(1)), ref existing);
                    try
                    {
                        MessagePackSerializer.Deserialize<T>(new byte[] { 0x91, 0x01 });
                        return "populated " + existing.A + ", created";
                    }
                    catch (MessagePackSerializationException)
                    {
                        return "populated " + existing.A + ", cannot create";
                    }
                }
            }
            """;

        Assert.Empty(RunGenerator(source).Diagnostics);
        Assert.Contains(RunGenerator(WithoutTheFlag(source)).Diagnostics, static d => d.Id == "MsgPack004");
        Assert.Equal("populated 1, cannot create", Run(source));
    }

    static string WithoutTheFlag(string source)
    {
        Assert.Contains(Suppress, source);
        return source.Replace(", " + Suppress, "").Replace(Suppress, "");
    }

    static GeneratorDriverRunResult RunGenerator(string source)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(source, "SuppressedProbe");
        var compilerErrors = compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(compilerErrors.Length == 0, string.Join(Environment.NewLine, compilerErrors.Select(static d => d.ToString())));

        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees[0].Options;
        var driver = CSharpGeneratorDriver.Create([new MessagePackGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        return driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _, CancellationToken.None).GetRunResult();
    }

    // built without the generator: a suppressed type has no generated formatter either way, and the mistakes are
    // errors with it
    static string Run(string source)
    {
        var assembly = AnalyzerTestHost.CompileAndLoad(source, withGenerator: false);
        return (string)assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null)!;
    }
}
