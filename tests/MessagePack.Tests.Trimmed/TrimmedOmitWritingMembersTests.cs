using MessagePack;

namespace MessagePack.Tests.Trimmed;

// no generated formatter in this project (the generated types of the trimmed run live in
// MessagePack.Tests.Trimmed.GeneratedTypes), so the Default chain hands this type to the reflection tier
[MessagePackObject(true, OmitWritingMembers = OmitWritingMembersPolicy.Null)]
public class TrimOmit
{
    public int Id { get; set; }

    public string? Name { get; set; }
}

// MessagePackObjectAttribute.OmitWritingMembers is the generated formatter's; the reflection tier has to notice the
// option in order to refuse the type, and it reads attribute properties by name. A getter the trimmer removed would
// read as "not set", and the tier would quietly write every member: another wire form for the same declaration.
public class TrimmedOmitWritingMembersTests
{
    [Fact]
    public void ReflectionTier_RefusesTheType()
    {
        var exception = Assert.Throws<MessagePackSerializationException>(() => Trimmed.Serialize(new TrimOmit { Id = 1 }, Chains.Default));
        Assert.Contains("OmitWritingMembers", exception.Message);
    }
}
