namespace MessagePack.Formatters;

/// <summary>Delegates known cases to the union formatter and replays captured cases verbatim.</summary>
public sealed partial class OpenUnionFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, OpenUnion<T>>
{
    IMessagePackUnionFormatter<TWriteBuffer, TReadBuffer, T?>? formatter;

    // A downlevel union may only be available over the compatible buffers. Let the resolver finish
    // rerouting that graph before reporting a formatter that cannot read individual union cases.
    IMessagePackUnionFormatter<TWriteBuffer, TReadBuffer, T?> Formatter => formatter
        ?? throw new MessagePackSerializationException($"OpenUnion<{typeof(T)}> requires a union formatter for '{typeof(T)}' that implements IMessagePackUnionFormatter.");

    public void Initialize(MessagePackFormatterResolver resolver)
    {
        formatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, T?>() as IMessagePackUnionFormatter<TWriteBuffer, TReadBuffer, T?>;
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, OpenUnion<T> value)
    {
        if (value.Tag is not int tag)
        {
            Formatter.Serialize(ref buffer, ref state, value.Value);
            return;
        }

        state.Enter();
        OpenUnionReferences.ReserveIds(value.RawValue, ref state);
        buffer.WriteArrayHeader(2);
        buffer.WriteInt32(tag);
        buffer.WriteRaw(value.RawValue);
        state.Exit();
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref OpenUnion<T> value)
    {
        var union = Formatter;
        if (buffer.TryReadNil())
        {
            value = default;
            return;
        }

        state.Enter();
        if (buffer.ReadArrayHeader(ref state) != 2)
        {
            throw new MessagePackSerializationException("Invalid Union data was detected.");
        }
        var tag = buffer.ReadInt32();
        var item = value.Value;
        value = union.TryDeserializeCase(ref buffer, ref state, tag, ref item)
            ? new OpenUnion<T>(item)
            : new OpenUnion<T>(tag, buffer.ReadRaw(rejectCircularReferences: true));
        state.Exit();
    }
}

internal static class OpenUnionReferences
{
    // Capture already validated exactly one value and rejected back-references. Walk the owned
    // bytes without recursion or a schema. A tracked object is [uint id, array-or-map body].
    // Reserve possible ids only; never interpret or rewrite the body, even for a matching pair.
    internal static void ReserveIds(ReadOnlySpan<byte> raw, ref SerializeState state)
    {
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
                state.ReserveCircularReferenceId(id);
            }
        }
    }
}

/// <summary>Creates formatters for <see cref="OpenUnion{T}"/>.</summary>
public sealed partial class OpenUnionFormatterFactory<T> : MessagePackFormatterFactory
{
#if NET9_0_OR_GREATER
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
#else
    public object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
        where TWriteBuffer : struct, IWriteBuffer
        where TReadBuffer : struct, IReadBuffer
#endif
    {
        return type == typeof(OpenUnion<T>) ? new OpenUnionFormatter<TWriteBuffer, TReadBuffer, T>() : null;
    }
}
