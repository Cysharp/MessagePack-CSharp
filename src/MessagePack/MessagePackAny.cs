using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace MessagePack;

/// <summary>
/// Assigns a stable, case-sensitive identifier to a payload type for <see cref="MessagePackAny"/>.
/// Use distinct identifiers for distinct contracts across all producers and consumers.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum, Inherited = false)]
public sealed class MessagePackTypeIdAttribute : Attribute
{
    /// <summary>The identifier written to the wire.</summary>
    public string Id { get; }

    /// <summary>Declares the identifier for this type.</summary>
    public MessagePackTypeIdAttribute(string id) => Id = id;
}

/// <summary>
/// An opaque MessagePack payload paired with a stable <see cref="MessagePackTypeIdAttribute"/> identifier.
/// Reading the envelope never looks up a type by name. The caller selects the contract when unpacking.
/// </summary>
public sealed class MessagePackAny
{
    readonly byte[] payload;

    internal MessagePackAny(string typeId, byte[] payload)
    {
        TypeId = typeId;
        this.payload = payload;
    }

    /// <summary>The logical type identifier supplied by the writer.</summary>
    public string TypeId { get; }

    /// <summary>The original MessagePack bytes, owned by this envelope.</summary>
    public ReadOnlySpan<byte> Payload => payload;

    /// <summary>
    /// Packs a value using the identifier declared on <typeparamref name="T"/>.
    /// A whole-message processor applies to the outer message only.
    /// </summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static MessagePackAny Pack<T>(T value) => Pack(value, MessagePackSerializerOptions.Default);

    /// <inheritdoc cref="Pack{T}(T)"/>
    public static MessagePackAny Pack<T>(T value, MessagePackSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var id = Contract<T>.Id;
        if (id is null || string.IsNullOrWhiteSpace(id))
        {
            throw new MessagePackSerializationException($"'{typeof(T)}' needs a nonempty [MessagePackTypeId] on a non-generic type to be packed.");
        }

        var inner = options.MessageProcessor is null ? options : options with { MessageProcessor = null };
        return new MessagePackAny(id, MessagePackSerializer.Serialize(value, inner));
    }

    /// <summary>Checks the identifier against the declared type without decoding the payload.</summary>
    public bool Is<T>() => string.Equals(TypeId, Contract<T>.Id, StringComparison.Ordinal);

    /// <summary>
    /// Decodes a matching payload. Returns false for a different or missing type identifier.
    /// A matching nil payload can return true with a null value.
    /// A matching identifier with malformed data is a deserialization error.
    /// </summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public bool TryUnpack<T>(out T? value) => TryUnpack(out value, MessagePackSerializerOptions.Default);

    /// <inheritdoc cref="TryUnpack{T}(out T)"/>
    public bool TryUnpack<T>(out T? value, MessagePackSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        value = default;
        if (!Is<T>())
        {
            return false;
        }

        MessagePackSerializer.DeserializeUnframed(payload, ref value, options, rejectTrailingData: true);
        return true;
    }

    /// <summary>Decodes the payload as <typeparamref name="T"/>. A mismatched identifier throws.</summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public T? Unpack<T>() => Unpack<T>(MessagePackSerializerOptions.Default);

    /// <inheritdoc cref="Unpack{T}()"/>
    public T? Unpack<T>(MessagePackSerializerOptions options)
    {
        if (!TryUnpack<T>(out var value, options))
        {
            throw new MessagePackSerializationException($"The MessagePackAny type identifier does not match the [MessagePackTypeId] of '{typeof(T)}'.");
        }
        return value;
    }

    // Only inspect a type the caller explicitly selects. Never build a process-wide map from input IDs to CLR types.
    // A generic definition's attribute would give every closed construction the same identity.
    static class Contract<T>
    {
        internal static readonly string? Id = typeof(T).IsGenericType
            ? null
            : typeof(T).GetCustomAttribute<MessagePackTypeIdAttribute>(inherit: false)?.Id;
    }
}
