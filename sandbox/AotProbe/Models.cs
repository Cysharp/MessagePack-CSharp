using MessagePack;

namespace AotProbe;

// A collection as the one member of an object: under Native AOT the formatter of string[] or Dictionary<string, V> is
// the one the generator constructs for a member type it has seen (no generic formatter is closed at run time).

[MessagePackObject]
public sealed partial class StringArrayHolder
{
    [Key(0)]
    public string[]? Items { get; set; }
}

[MessagePackObject]
public sealed partial class StringListHolder
{
    [Key(0)]
    public List<string>? Items { get; set; }
}

[MessagePackObject]
public sealed partial class StringMapHolder
{
    [Key(0)]
    public Dictionary<string, string>? Items { get; set; }
}

[MessagePackObject]
public sealed partial class IntMapHolder
{
    [Key(0)]
    public Dictionary<string, int>? Items { get; set; }
}

[MessagePackObject]
public sealed partial class LongMapHolder
{
    [Key(0)]
    public Dictionary<string, long>? Items { get; set; }
}

/// <summary>What a record usually has of such collections: a few tags, a few key-value pairs.</summary>
[MessagePackObject]
public sealed partial class Tagged
{
    [Key(0)]
    public int Id { get; set; }

    [Key(1)]
    public string? Name { get; set; }

    [Key(2)]
    public string[]? Tags { get; set; }

    [Key(3)]
    public Dictionary<string, string>? Meta { get; set; }
}

[MessagePackObject]
public sealed partial class TaggedList
{
    [Key(0)]
    public Tagged[]? Items { get; set; }
}
