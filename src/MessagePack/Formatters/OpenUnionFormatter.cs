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
        if (value.ReferenceIds is { } ids)
        {
            state.ReserveCircularReferenceIds(ids);
        }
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
        if (union.TryDeserializeCase(ref buffer, ref state, tag, ref item))
        {
            value = new OpenUnion<T>(item);
        }
        else
        {
            var raw = buffer.ReadRaw(rejectCircularReferences: true);
            value = new OpenUnion<T>(tag, raw, OpenUnionReferenceIds.CollectIds(raw, ref state));
        }
        state.Exit();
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
