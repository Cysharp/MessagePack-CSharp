using MessagePack;

namespace MessagePack.Tests.Trimmed.GeneratedTypes;

[MessagePackObject]
public class TrimGeneratedBox<T>
{
    [Key(0)] public T? Value { get; set; }
}

[MessagePackObject]
public class TrimGeneratedPair<TFirst, TSecond>
{
    [Key(0)] public TFirst? First { get; set; }
    [Key(1)] public TSecond? Second { get; set; }
}

// a type-level [MessagePackFormatter] on a generic type: the generator registers the formatter definition, and an
// instantiation it never saw is closed at run time (its constructor has to survive the trimmer)
[MessagePackFormatter(typeof(TrimAttributeBoxFormatter<,,>))]
public class TrimAttributeBox<T>
{
    public T? Value { get; set; }
}

// [value, 99]
public sealed partial class TrimAttributeBoxFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, TrimAttributeBox<T>?>
{
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, T?> valueFormatter = null!;

    public void Initialize(MessagePackFormatterResolver resolver)
    {
        valueFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, T?>();
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, TrimAttributeBox<T>? value)
    {
        if (value is null)
        {
            buffer.WriteNil();
            return;
        }
        state.Enter();
        buffer.WriteArrayHeader(2);
        valueFormatter.Serialize(ref buffer, ref state, value.Value);
        buffer.WriteInt32(99);
        state.Exit();
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref TrimAttributeBox<T>? value)
    {
        if (buffer.TryReadNil())
        {
            value = null;
            return;
        }
        state.Enter();
        var count = buffer.ReadArrayHeader(ref state);
        var result = new TrimAttributeBox<T>();
        for (int i = 0; i < count; i++)
        {
            if (i == 0)
            {
                T? item = default;
                valueFormatter.Deserialize(ref buffer, ref state, ref item);
                result.Value = item;
            }
            else
            {
                buffer.Skip();
            }
        }
        state.Exit();
        value = result;
    }
}
