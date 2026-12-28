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

    /// <summary>Wraps a known union value.</summary>
    public OpenUnion(T? value) => Value = value;

    // Only the formatter can supply raw bytes, after validating and copying exactly one MessagePack value.
    internal OpenUnion(int tag, byte[] rawValue)
    {
        Tag = tag;
        this.rawValue = rawValue;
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
