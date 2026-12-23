using System.Text;

namespace MessagePack.Formatters;

/// <summary>Reads and writes a <see cref="MessagePackAny"/> as [str type ID, bin payload] or nil.</summary>
public sealed partial class MessagePackAnyFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, MessagePackAny?>
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    // The identifier is part of the wire format, independent of any custom string formatter.
#pragma warning disable MsgPack104
    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, MessagePackAny? value)
    {
        if (value is null)
        {
            buffer.WriteNil();
            return;
        }
        buffer.WriteArrayHeader(2);
        buffer.WriteString(value.TypeId);
        buffer.WriteBinary(value.Payload);
    }
#pragma warning restore MsgPack104

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref MessagePackAny? value)
    {
        if (buffer.TryReadNil())
        {
            value = null;
            return;
        }
        if (buffer.ReadArrayHeader(ref state) != 2)
        {
            throw new MessagePackSerializationException("MessagePackAny requires a two-element array of type identifier and binary payload.");
        }
        var id = ReadTypeId(ref buffer);
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new MessagePackSerializationException("MessagePackAny requires a nonempty type identifier.");
        }
        // ReadBinary also accepts legacy str tokens. This envelope specifically requires a bin.
        if (!buffer.TryPeek(out var code) || code is not (MessagePackCode.Bin8 or MessagePackCode.Bin16 or MessagePackCode.Bin32))
        {
            throw new MessagePackSerializationException("MessagePackAny requires a binary payload.");
        }
        var payload = buffer.ReadBinary();
        if (payload.Length == 0)
        {
            throw new MessagePackSerializationException("MessagePackAny requires a nonempty payload.");
        }
        value = new MessagePackAny(id, payload);
    }

    // Replacement fallback could turn distinct invalid byte sequences into the same registered ID.
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    static string ReadTypeId(ref TReadBuffer buffer)
    {
        var length = buffer.ReadStringHeader();
        if (length == 0 || !buffer.TryGetSpan(length, out var span))
        {
            throw new MessagePackSerializationException("Missing or truncated MessagePackAny type identifier.");
        }
        var utf8 = span.Slice(0, length);
        if (MessagePackPrimitives.ExceedsStringLength(utf8))
        {
            throw new MessagePackSerializationException("MessagePackAny type identifier exceeds the maximum string length.");
        }
        try
        {
            var id = StrictUtf8.GetString(utf8);
            buffer.Advance(length);
            return id;
        }
        catch (DecoderFallbackException ex)
        {
            throw new MessagePackSerializationException("Invalid UTF-8 in MessagePackAny type identifier.", ex);
        }
    }
}
