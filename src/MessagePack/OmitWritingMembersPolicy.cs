namespace MessagePack;

/// <summary>
/// Which members a string-keyed <c>[MessagePackObject]</c> type leaves out of the map it writes, set through
/// <see cref="MessagePackObjectAttribute.OmitWritingMembers"/>.
/// A member that is left out costs neither its key nor its value. Reading is not affected: a key that is absent leaves the member as the type constructs it.
/// </summary>
public enum OmitWritingMembersPolicy
{
    /// <summary>Every member is written. The default.</summary>
    Never = 0,

    /// <summary>A member whose value is null is not written.</summary>
    Null,

    /// <summary>A member whose value is the default of its type (null, 0, false, ...) is not written.</summary>
    DefaultValue,
}
