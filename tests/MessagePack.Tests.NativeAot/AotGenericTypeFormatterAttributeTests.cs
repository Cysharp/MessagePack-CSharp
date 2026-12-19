using MessagePack;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests.NativeAot;

// A type-level [MessagePackFormatter] on a generic type. The instantiations the generator saw (member types, declared
// roots) are constructed by name in the generated factory, which is the only way they exist in a Native AOT
// executable; the registration by the definition (MakeGenericType) serves the rest on the JIT only.
[MessagePackFormatter(typeof(AotAttributeBoxFormatter<,,>))]
public class AotAttributeBox<T>
{
    public T? Value { get; set; }
}

// [value, 99]: the trailing marker tells this formatter from a generated one
public sealed partial class AotAttributeBoxFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, AotAttributeBox<T>?>
{
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, T?> valueFormatter = null!;

    public void Initialize(MessagePackFormatterResolver resolver)
    {
        valueFormatter = resolver.GetFormatter<TWriteBuffer, TReadBuffer, T?>();
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, AotAttributeBox<T>? value)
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

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref AotAttributeBox<T>? value)
    {
        if (buffer.TryReadNil())
        {
            value = null;
            return;
        }
        state.Enter();
        var count = buffer.ReadArrayHeader(ref state);
        var result = new AotAttributeBox<T>();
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

// the factory form: asked for every instantiation
[MessagePackFormatter(typeof(AotAttributeShiftedFactory))]
public class AotAttributeShifted<T>
{
    public int Value { get; set; }
}

public sealed partial class AotAttributeShiftedFactory : MessagePackFormatterFactory
{
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
    {
        return type == typeof(AotAttributeShifted<long>) ? new AotAttributeShiftedFormatter<TWriteBuffer, TReadBuffer, long>() : null;
    }
}

public sealed partial class AotAttributeShiftedFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, AotAttributeShifted<T>?>
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, AotAttributeShifted<T>? value)
    {
        if (value is null)
        {
            buffer.WriteNil();
            return;
        }
        buffer.WriteInt32(value.Value + 1000);
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref AotAttributeShifted<T>? value)
    {
        value = buffer.TryReadNil() ? null : new AotAttributeShifted<T> { Value = buffer.ReadInt32() - 1000 };
    }
}

[MessagePackObject]
public class AotAttributeBoxHolder
{
    [Key(0)] public AotAttributeBox<int>? Number { get; set; }
    [Key(1)] public AotAttributeBox<string>? Text { get; set; }
    [Key(2)] public AotAttributeShifted<long>? Shifted { get; set; }
}

// a root no member mentions
[MessagePackSerializable(typeof(AotAttributeBox<Guid>))]
public partial class AotAttributeRoots
{
}

public class AotGenericTypeFormatterAttributeTests
{
    static readonly MessagePackSerializerOptions Aot = MessagePackSerializerOptions.DefaultAot;

    [Fact]
    public void MemberInstantiations_Roundtrip()
    {
        var holder = new AotAttributeBoxHolder
        {
            Number = new AotAttributeBox<int> { Value = 5 },
            Text = new AotAttributeBox<string> { Value = "t" },
            Shifted = new AotAttributeShifted<long> { Value = 1 },
        };
        var bytes = V4.Serialize(holder, Aot);
        Assert.Equal("[[5,99],[\"t\",99],1001]", V4.ConvertToJson(bytes));

        var back = V4.Deserialize<AotAttributeBoxHolder>(bytes, Aot)!;
        Assert.Equal(5, back.Number!.Value);
        Assert.Equal("t", back.Text!.Value);
        Assert.Equal(1, back.Shifted!.Value);
    }

    [Fact]
    public void Instantiations_AsRoots()
    {
        Assert.Equal("[5,99]", V4.ConvertToJson(V4.Serialize(new AotAttributeBox<int> { Value = 5 }, Aot)));
        Assert.Equal("1002", V4.ConvertToJson(V4.Serialize(new AotAttributeShifted<long> { Value = 2 }, Aot)));

        // declared with [MessagePackSerializable]
        var id = Guid.NewGuid();
        var bytes = V4.Serialize(new AotAttributeBox<Guid> { Value = id }, Aot);
        Assert.Equal(id, V4.Deserialize<AotAttributeBox<Guid>>(bytes, Aot)!.Value);
    }

    [Fact]
    public void InstantiationTheGeneratorDidNotSee_IsNotServed()
    {
        Assert.Throws<InvalidOperationException>(() => V4.Serialize(new AotAttributeBox<DateTime>(), Aot));
    }
}
