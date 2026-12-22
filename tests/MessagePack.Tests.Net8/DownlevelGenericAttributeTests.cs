using System.Runtime.Serialization;
using MessagePack;

namespace MessagePack.Tests.Net8;

// The netstandard2.1 core (what a net8.0 consumer and Unity load) for two things added after 4.1.1: the
// [DataContract] collection class, and a type-level [MessagePackFormatter] on a generic type, whose registration and
// harvested constructions go through the generated factory's Type-based dispatch here.
public class DownlevelGenericAttributeTests
{
    [Fact]
    public void DataContractCollectionClass_IsWrittenAsItsElements()
    {
        var bytes = MessagePackSerializer.Serialize(new DownlevelContractTags { "a", "b" });
        Assert.Equal(new byte[] { 0x92, 0xA1, (byte)'a', 0xA1, (byte)'b' }, bytes);
        Assert.Equal(new[] { "a", "b" }, MessagePackSerializer.Deserialize<DownlevelContractTags>(bytes));
    }

    // What v3's Deserialize<T>(bytes, out int bytesRead) was for, on the targets without the buffer-level entries:
    // MessagePackReader reads one value and keeps the position
    [Fact]
    public void OneValue_AndWhereItEnded_ThroughMessagePackReader()
    {
        var options = MessagePackSerializerOptions.DefaultAot;
        byte[] first = MessagePackSerializer.Serialize(new string('a', 100), options);
        byte[] data = [.. first, 0xFF, 0xFF, .. MessagePackSerializer.Serialize(7, options)]; // two bytes that are not MessagePack's

        ReadOnlyMemory<byte> rest = data;
        Assert.Equal(new string('a', 100), ReadOne<string>(ref rest, options));
        Assert.Equal(data.Length - first.Length, rest.Length);
        rest = rest.Slice(2);
        Assert.Equal(7, ReadOne<int>(ref rest, options));
        Assert.True(rest.IsEmpty);

        static T ReadOne<T>(ref ReadOnlyMemory<byte> source, MessagePackSerializerOptions options)
        {
            var reader = new MessagePackReader(source);
            try
            {
                var value = reader.Deserialize<T>(options);
                source = source.Slice((int)reader.BytesConsumed);
                return value;
            }
            finally
            {
                reader.Dispose();
            }
        }
    }

    [Fact]
    public void GenericTypeFormatterAttribute_Formatter()
    {
        var aot = MessagePackSerializerOptions.DefaultAot;

        // a member's instantiation: constructed by the generated factory
        var holder = new DownlevelBoxHolder { Number = new DownlevelBox<int> { Value = 5 } };
        var bytes = MessagePackSerializer.Serialize(holder, aot);
        Assert.Equal("[[5],null]", MessagePackSerializer.ConvertToJson(bytes));
        Assert.Equal(5, MessagePackSerializer.Deserialize<DownlevelBoxHolder>(bytes, aot)!.Number!.Value);

        // an instantiation no member mentions: closed by the registry
        var text = MessagePackSerializer.Serialize(new DownlevelBox<string> { Value = "t" });
        Assert.Equal("[\"t\"]", MessagePackSerializer.ConvertToJson(text));
        Assert.Equal("t", MessagePackSerializer.Deserialize<DownlevelBox<string>>(text)!.Value);
    }

    [Fact]
    public void GenericTypeFormatterAttribute_Factory()
    {
        foreach (var options in new[] { MessagePackSerializerOptions.Default, MessagePackSerializerOptions.DefaultAot })
        {
            var holder = new DownlevelBoxHolder { Shifted = new DownlevelShifted<int> { Value = 1 } };
            var bytes = MessagePackSerializer.Serialize(holder, options);
            Assert.Equal("[null,1001]", MessagePackSerializer.ConvertToJson(bytes));
            Assert.Equal(1, MessagePackSerializer.Deserialize<DownlevelBoxHolder>(bytes, options)!.Shifted!.Value);
            Assert.Equal("1002", MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(new DownlevelShifted<int> { Value = 2 }, options)));
        }
    }
}

[DataContract]
public class DownlevelContractTags : List<string>
{
}

[MessagePackFormatter(typeof(DownlevelBoxFormatter<,,>))]
public class DownlevelBox<T>
{
    public T? Value { get; set; }
}

public sealed partial class DownlevelBoxFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, DownlevelBox<T>?>
{
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, T?> valueFormatter = null!;

    public void Initialize(MessagePackFormatterResolver resolver)
    {
        valueFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, T?>();
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, DownlevelBox<T>? value)
    {
        if (value is null)
        {
            buffer.WriteNil();
            return;
        }
        state.Enter();
        buffer.WriteArrayHeader(1);
        valueFormatter.Serialize(ref buffer, ref state, value.Value);
        state.Exit();
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref DownlevelBox<T>? value)
    {
        if (buffer.TryReadNil())
        {
            value = null;
            return;
        }
        state.Enter();
        var count = buffer.ReadArrayHeader(ref state);
        var result = new DownlevelBox<T>();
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

[MessagePackFormatter(typeof(DownlevelShiftedFactory))]
public class DownlevelShifted<T>
{
    public int Value { get; set; }
}

public sealed partial class DownlevelShiftedFactory : MessagePackFormatterFactory
{
    public object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
        where TWriteBuffer : struct, SerializerFoundation.IWriteBuffer
        where TReadBuffer : struct, SerializerFoundation.IReadBuffer
    {
        return type == typeof(DownlevelShifted<int>) ? new DownlevelShiftedFormatter<TWriteBuffer, TReadBuffer, int>() : null;
    }
}

public sealed partial class DownlevelShiftedFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, DownlevelShifted<T>?>
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, DownlevelShifted<T>? value)
    {
        if (value is null)
        {
            buffer.WriteNil();
            return;
        }
        buffer.WriteInt32(value.Value + 1000);
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref DownlevelShifted<T>? value)
    {
        value = buffer.TryReadNil() ? null : new DownlevelShifted<T> { Value = buffer.ReadInt32() - 1000 };
    }
}

[MessagePackObject]
public class DownlevelBoxHolder
{
    [Key(0)]
    public DownlevelBox<int>? Number { get; set; }

    [Key(1)]
    public DownlevelShifted<int>? Shifted { get; set; }
}
