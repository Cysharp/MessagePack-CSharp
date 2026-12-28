namespace MessagePack;

/// <summary>
/// A union that preserves unrecognized cases when a message passes through an older reader.
/// Its wire format is identical to <typeparamref name="T"/>'s. The default value represents nil.
/// </summary>
/// <remarks>
/// Unknown cases cannot contain circular-reference back-references. Preserve the order of tracked
/// objects and unknown cases from the same message, since captured definition IDs cannot be rewritten.
/// </remarks>
/// <typeparam name="T">A union root with a generated or reflection-based union formatter.</typeparam>
public readonly struct OpenUnion<T>
{
    readonly byte[]? rawValue;
    internal OpenUnionReferenceIds? ReferenceIds { get; }

    /// <summary>Wraps a known union value.</summary>
    public OpenUnion(T? value) => Value = value;

    // Only the formatter can supply raw bytes, after validating and copying exactly one MessagePack value.
    internal OpenUnion(int tag, byte[] rawValue, OpenUnionReferenceIds? referenceIds)
    {
        Tag = tag;
        this.rawValue = rawValue;
        ReferenceIds = referenceIds;
    }

    /// <summary>The decoded union, or default for nil and unrecognized tags.</summary>
    public T? Value { get; }

    /// <summary>Whether an unrecognized case was captured, including one whose payload is nil.</summary>
    public bool IsUnknown => rawValue is not null;

    /// <summary>The captured tag, or null for a known union value or nil.</summary>
    public int? Tag { get; }

    /// <summary>The original MessagePack payload following an unrecognized tag, otherwise empty.</summary>
    public ReadOnlySpan<byte> RawValue => rawValue;
}

// Reserve an upper bound for ordinary ids without allocating a set per message. A pair with
// a large integer can just be application data. Do not let it exhaust the uint id space.
internal sealed class OpenUnionReferenceIds
{
    internal uint NextId { get; private set; }
    internal HashSet<uint>? SparseIds { get; private set; }

    // Capture already validated exactly one value and rejected back-references. Walk the owned
    // bytes without recursion or a schema. A tracked object is [uint id, array-or-map body].
    // Reserve possible ids only; never interpret or rewrite the body, even for a matching pair.
    internal static OpenUnionReferenceIds? CollectIds(ReadOnlySpan<byte> raw, ref DeserializeState state)
    {
        OpenUnionReferenceIds? ids = null;
        while (!raw.IsEmpty)
        {
            if (MessagePackPrimitives.TryReadToken(raw, out var payloadLength, out var children, out var header) != DecodeResult.Success
                || payloadLength > raw.Length - header)
            {
                throw new MessagePackSerializationException("Invalid captured union payload.");
            }
            var code = raw[0];
            raw = raw.Slice(header + (int)payloadLength);
            if (children == 2 && MessagePackCode.ToMessagePackType(code) == MessagePackType.Array
                && MessagePackPrimitives.TryReadUInt32(raw, out var id, out var width) == DecodeResult.Success
                && width < raw.Length && MessagePackCode.ToMessagePackType(raw[width]) is MessagePackType.Array or MessagePackType.Map)
            {
                ids = state.OpenUnionIds ??= new();
                ids.Add(id);
            }
        }
        return ids;
    }

    void Add(uint id)
    {
        if (id <= int.MaxValue)
        {
            NextId = Math.Max(NextId, id + 1);
        }
        else
        {
            (SparseIds ??= new(HashFloodingResistantEqualityComparer.Get<uint>())).Add(id);
        }
    }
}

/// <summary>
/// A union formatter that also lets <see cref="OpenUnion{T}"/> read individual cases.
/// </summary>
public interface IMessagePackUnionFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, T>
    where TWriteBuffer : struct, IWriteBuffer
#if NET9_0_OR_GREATER
    , allows ref struct
#endif
    where TReadBuffer : struct, IReadBuffer
#if NET9_0_OR_GREATER
    , allows ref struct
#endif
{
    /// <summary>
    /// Reads the payload after the caller has entered the union and read its tag.
    /// Returns false without consuming any bytes if the tag is unknown. Invalid known cases throw.
    /// </summary>
    bool TryDeserializeCase(ref TReadBuffer buffer, ref DeserializeState state, int tag, ref T value);
}
