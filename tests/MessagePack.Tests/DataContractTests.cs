extern alias V3;
using System.Runtime.Serialization;
using SerializerFoundation;
using MessagePack;
using Xunit;
using Oracle = V3::MessagePack.MessagePackSerializer;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

// [DataContract]/[DataMember]/[IgnoreDataMember]: v3's DynamicObjectResolver honored them
// as an alternative annotation family, mpc did not — v4 keeps that split (the reflection
// tier and the Default chain's tail serve them, the generator stays out), byte-checked
// against the v3 oracle. One deliberate deviation: [IgnoreDataMember] is an [IgnoreMember]
// alias in BOTH tiers now, ending v3's dynamic-vs-codegen inconsistency.
// a base [DataMember] on a virtual, excluded by the override ([IgnoreDataMember]): the most derived declaration
// carries the contract, as in the [Key] table
[DataContract]
public class ContractBase
{
    [DataMember] public virtual int V { get; set; }

    [DataMember] public int Kept { get; set; }
}

[DataContract]
public class ContractDerived : ContractBase
{
    [IgnoreDataMember] public override int V { get; set; }
}

public class DataContractTests
{
    [Fact]
    public void OverrideExclusion_WinsOverTheBaseDataMember()
    {
        var bytes = V4.Serialize(new ContractDerived { V = 7, Kept = 3 }, reflectionOptions);
        var map = V4.Deserialize<Dictionary<string, object?>>(bytes)!;
        Assert.False(map.ContainsKey("V"));
        Assert.Equal(3, Convert.ToInt32(map["Kept"]));
        var back = V4.Deserialize<ContractDerived>(bytes, reflectionOptions)!;
        Assert.Equal(0, back.V);
        Assert.Equal(3, back.Kept);
    }

    static readonly MessagePack.MessagePackSerializerOptions reflectionOptions = new(
        new MessagePackFormatterResolver(
        [
            BuiltInFormatterFactory.Instance,
            GenericFormatterFactory.Instance,
            new ReflectionFormatterFactory(annotatedOnly: true),
        ]));

    static void AssertMatchesOracle<T>(T value)
    {
        var oracle = Oracle.Serialize(value);
        // the Default chain's reflection tail serves [DataContract] with no options work
        Assert.Equal(oracle, V4.Serialize(value));
        Assert.Equal(oracle, V4.Serialize(value, reflectionOptions));

        var back = V4.Deserialize<T>(oracle, reflectionOptions);
        Assert.Equal(oracle, Oracle.Serialize(back));
    }

    [Fact]
    public void OrderedMembers_SerializeAsArray()
    {
        AssertMatchesOracle(new DcOrdered { A = 1, B = "x" });
        // [1, "x"]: Order is the int key
        Assert.Equal(new byte[] { 0x92, 0x01, 0xA1, (byte)'x' }, V4.Serialize(new DcOrdered { A = 1, B = "x" }));
    }

    [Fact]
    public void NamedMembers_SerializeAsMap()
    {
        AssertMatchesOracle(new DcNamed { A = 1, B = "x" });
    }

    [Fact]
    public void BareDataMembers_MapByMemberName()
    {
        AssertMatchesOracle(new DcBare { A = 1, B = "x" });
    }

    [Fact]
    public void MemberWithoutDataMember_IsExcluded()
    {
        AssertMatchesOracle(new DcPartial { A = 1, B = "dropped" });
        // fixarray1 [1]: B carries no [DataMember]
        Assert.Equal(new byte[] { 0x91, 0x01 }, V4.Serialize(new DcPartial { A = 1, B = "dropped" }));
    }

    // ---- [DataContract] on a collection class: its elements, as v3 wrote them ----

    [Fact]
    public void CollectionClass_IsWrittenAsItsElements()
    {
        var tags = new DcTags { "a", "b" };
        var expected = new byte[] { 0x92, 0xA1, (byte)'a', 0xA1, (byte)'b' };
        Assert.Equal(expected, Oracle.Serialize(tags));
        Assert.Equal(expected, V4.Serialize(tags)); // was 0x90: claimed as an object with no [DataMember] members
        Assert.Equal(expected, V4.Serialize(tags, reflectionOptions));
        Assert.Equal(["a", "b"], V4.Deserialize<DcTags>(expected)!); // v3 data came back as an empty list
        Assert.Equal(["a", "b"], V4.Deserialize<DcTags>(expected, reflectionOptions)!);
    }

    [Fact]
    public void GenericCollectionClass_IsWrittenAsItsElements()
    {
        var tags = new DcGenericTags<int> { 1, 2 };
        var expected = new byte[] { 0x92, 0x01, 0x02 };
        Assert.Equal(expected, Oracle.Serialize(tags));
        Assert.Equal(expected, V4.Serialize(tags));
        Assert.Equal([1, 2], V4.Deserialize<DcGenericTags<int>>(expected)!);
    }

    [Fact]
    public void DictionaryClass_IsWrittenAsItsEntries()
    {
        var scores = new DcScores { ["a"] = "x" };
        var expected = new byte[] { 0x81, 0xA1, (byte)'a', 0xA1, (byte)'x' };
        Assert.Equal(expected, Oracle.Serialize(scores));
        Assert.Equal(expected, V4.Serialize(scores));
        Assert.Equal("x", V4.Deserialize<DcScores>(expected)!["a"]);
    }

    [Fact]
    public void CollectionClass_ReadsTheFixedWidthIntegersV3Wrote()
    {
        // v3 wrote a non-generic class derived from List<int> through its non-generic view: boxed, fixed-width int32
        var v3 = Oracle.Serialize(new DcNumbers { 1, 2 });
        Assert.Equal(new byte[] { 0x92, 0xD2, 0, 0, 0, 1, 0xD2, 0, 0, 0, 2 }, v3);
        Assert.Equal([1, 2], V4.Deserialize<DcNumbers>(v3)!);
        Assert.Equal(new byte[] { 0x92, 0x01, 0x02 }, V4.Serialize(new DcNumbers { 1, 2 }));
    }

    [Fact]
    public void CollectionClass_WithDataMembers_IsStillItsElements()
    {
        // v3's order (DynamicGenericResolver ahead of DynamicObjectResolver) and the generator's collection harvest:
        // the elements are the contract, a [DataMember] next to them is not written
        var tags = new DcNamedTags { "a" };
        tags.Name = "n";
        var expected = new byte[] { 0x91, 0xA1, (byte)'a' };
        Assert.Equal(expected, Oracle.Serialize(tags));
        Assert.Equal(expected, V4.Serialize(tags));
        Assert.Equal(expected, V4.Serialize(tags, reflectionOptions));
    }

    [Fact]
    public void CollectionClass_HasOneFormat_AsRootAndAsMember()
    {
        // the generator's harvest registers the collection formatter for a member type; a type no member mentions is
        // resolved at run time, and both must agree (the run-time tier wrote [] for DcRootOnlyTags)
        var holder = new DcTagsHolder { Tags = ["a"] };
        var expected = new byte[] { 0x91, 0x91, 0xA1, (byte)'a' };
        Assert.Equal(expected, V4.Serialize(holder));
        Assert.Equal(expected, V4.Serialize(holder, MessagePack.MessagePackSerializerOptions.DefaultAot));
        Assert.Equal(new byte[] { 0x91, 0xA1, (byte)'a' }, V4.Serialize(new DcHeldTags { "a" }));
        Assert.Equal(new byte[] { 0x91, 0xA1, (byte)'a' }, V4.Serialize(new DcRootOnlyTags { "a" }));
    }

    [Fact]
    public void EnumerableTheCatchAllCannotConstruct_IsStillServedAsTheObject()
    {
        // IEnumerable<int> alone, no constructor taking a collection: no collection formatter applies, so the
        // reflection tier's [DataContract] table serves it, as v3's DynamicObjectResolver did
        var value = new DcEnumerableObject { A = 7 };
        var expected = new byte[] { 0x91, 0x07 };
        Assert.Equal(expected, Oracle.Serialize(value));
        Assert.Equal(expected, V4.Serialize(value));
        Assert.Equal(expected, V4.Serialize(value, reflectionOptions));
        Assert.Equal(7, V4.Deserialize<DcEnumerableObject>(expected)!.A);
    }

    [Fact]
    public void MessagePackObjectCollectionClass_KeepsItsObjectClaim_WithDataContractBesideIt()
    {
        var value = new DcKeyedBag { Name = "n", Items = { 1 } };
        var bytes = V4.Serialize(value, reflectionOptions);
        Assert.Equal(new byte[] { 0x92, 0xA1, (byte)'n', 0x91, 0x01 }, bytes);
        Assert.Equal(bytes, V4.Serialize(value)); // the generated formatter
    }

    [Fact]
    public void MixedOrderAndName_Throws()
    {
        Assert.Throws<MessagePackSerializationException>(
            () => V4.Serialize(new DcMixed { A = 1, B = "x" }, reflectionOptions));
    }

    [Fact]
    public void Contractless_HonorsIgnoreMember()
    {
        var contractless = new MessagePack.MessagePackSerializerOptions(new MessagePackFormatterResolver(
        [
            BuiltInFormatterFactory.Instance,
            GenericFormatterFactory.Instance,
            new ReflectionFormatterFactory(annotatedOnly: false),
        ]));
        // {"A":1}: v3's DynamicContractlessObjectResolver honored [IgnoreMember] and
        // [IgnoreDataMember] (oracle-probed), and v4's contractless table now does too
        Assert.Equal(new byte[] { 0x81, 0xA1, (byte)'A', 0x01 }, V4.Serialize(new ContractlessSkipPoco { A = 1, Skip = "no" }, contractless));
    }

    [Fact]
    public void IgnoreDataMember_ExcludesInBothTiers()
    {
        var value = new DcIgnoreAlias { A = 1, Skip = "no" };
        var oracle = Oracle.Serialize(value);
        // {"A":1}: the generated formatter (Default chain) and the reflection tier both
        // treat [IgnoreDataMember] as [IgnoreMember]
        Assert.Equal(new byte[] { 0x81, 0xA1, (byte)'A', 0x01 }, oracle);
        Assert.Equal(oracle, V4.Serialize(value));
        Assert.Equal(oracle, V4.Serialize(value, reflectionOptions));
    }
}

[DataContract]
public class DcOrdered
{
    [DataMember(Order = 0)] public int A { get; set; }
    [DataMember(Order = 1)] public string? B { get; set; }
}

[DataContract]
public class DcNamed
{
    [DataMember(Name = "alpha")] public int A { get; set; }
    [DataMember(Name = "beta")] public string? B { get; set; }
}

[DataContract]
public class DcBare
{
    [DataMember] public int A { get; set; }
    [DataMember] public string? B { get; set; }
}

[DataContract]
public class DcPartial
{
    [DataMember(Order = 0)] public int A { get; set; }
    public string? B { get; set; }
}

[DataContract]
public class DcMixed
{
    [DataMember(Order = 0)] public int A { get; set; }
    [DataMember(Name = "beta")] public string? B { get; set; }
}

public sealed class ContractlessSkipPoco
{
    public int A { get; set; }
    [IgnoreMember] public string? Skip { get; set; }
}

// the V3-aliased attribute IS MessagePack.MessagePackObjectAttribute by full name, so the
// oracle's dynamic resolver AND v4's source generator both serve this one declaration
[V3::MessagePack.MessagePackObject(true)]
public class DcIgnoreAlias
{
    public int A { get; set; }
    [IgnoreDataMember] public string? Skip { get; set; }
}

[DataContract]
public class DcTags : List<string> { }

[DataContract]
public class DcGenericTags<T> : List<T> { }

[DataContract]
public class DcScores : Dictionary<string, string> { }

[DataContract]
public class DcNumbers : List<int> { }

[DataContract]
public class DcNamedTags : List<string>
{
    [DataMember] public string? Name { get; set; }
}

[DataContract]
public class DcHeldTags : List<string> { }

// mentioned by no member: the generator's harvest never sees it
[DataContract]
public class DcRootOnlyTags : List<string> { }

[MessagePackObject]
public class DcTagsHolder
{
    [Key(0)] public DcHeldTags? Tags { get; set; }
}

[DataContract]
public class DcEnumerableObject : IEnumerable<int>
{
    [DataMember(Order = 0)] public int A { get; set; }

    public IEnumerator<int> GetEnumerator()
    {
        yield return A;
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

[DataContract]
[MessagePackObject]
public class DcKeyedBag : IEnumerable<int>
{
    [Key(0)] public string? Name { get; set; }

    [Key(1)] public List<int> Items { get; set; } = new();

    public IEnumerator<int> GetEnumerator() => Items.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
