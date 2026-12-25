extern alias V3;
using SerializerFoundation;
using Oracle = V3::MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

public class ByteCollectionTests
{
    [Fact]
    public void AllWidthPatterns_MatchV3()
    {
        // Exercise every eight-element shuffle in both halves, with different values in each lane.
        for (int mask = 0; mask < 256; mask++)
        {
            var bytes = new List<byte>();
            var signed = new sbyte[16];
            for (int i = 0; i < 16; i++)
            {
                bool wide = (mask & (1 << (i & 7))) != 0;
                bytes.Add((byte)(wide ? 255 - i : i));
                signed[i] = (sbyte)(wide ? -33 - i : -32 + i);
            }
            var wire = Oracle.Serialize(bytes);
            Assert.Equal(wire, MessagePackSerializer.Serialize(bytes));
            Assert.Equal(bytes, MessagePackSerializer.Deserialize<List<byte>>(wire));
            Assert.Equal(bytes, MessagePackSerializer.Deserialize<byte[]>(wire));
            // The int and uint writers narrow complete groups in 0..255 to the same wire.
            var ints = bytes.Select(static b => (int)b).ToArray();
            var uints = bytes.Select(static b => (uint)b).ToArray();
            Assert.Equal(wire, MessagePackSerializer.Serialize(ints));
            Assert.Equal(wire, MessagePackSerializer.Serialize(uints));
            Assert.Equal(ints, MessagePackSerializer.Deserialize<int[]>(wire));
            Assert.Equal(uints, MessagePackSerializer.Deserialize<uint[]>(wire));
            var signedWire = Oracle.Serialize(signed);
            Assert.Equal(signedWire, MessagePackSerializer.Serialize(signed));
            Assert.Equal(signed, MessagePackSerializer.Deserialize<sbyte[]>(signedWire));
        }
    }

    [Theory]
    [InlineData(MessagePackCode.UInt8)]
    [InlineData(MessagePackCode.Int8)]
    public void AllInputMasks_IgnorePayloadBits(byte tag)
    {
        // Every possible classification of the first eight bytes, including a prefix at byte 7,
        // a non-minimal two-byte encoding of a fixint and a payload that looks like a prefix.
        for (int mask = 0; mask < 256; mask++)
        {
            var wire = new List<byte> { 0xdc, 0, 16 };
            var expected = new byte[16];
            for (int i = 0; i < expected.Length; i++)
            {
                int p = wire.Count - 3;
                if ((mask & (1 << p)) != 0)
                {
                    wire.Add(tag);
                    p++;
                }
                expected[i] = (mask & (1 << p)) != 0 ? tag : (byte)i;
                wire.Add(expected[i]);
            }
            if (tag == MessagePackCode.UInt8)
            {
                Assert.Equal(expected, MessagePackSerializer.Deserialize<List<byte>>(wire.ToArray()));
                Assert.Equal(expected, MessagePackSerializer.Deserialize<byte[]>(wire.ToArray()));
                Assert.Equal(expected.Select(static b => (int)b), MessagePackSerializer.Deserialize<int[]>(wire.ToArray()));
                Assert.Equal(expected.Select(static b => (uint)b), MessagePackSerializer.Deserialize<uint[]>(wire.ToArray()));
            }
            else
            {
                Assert.Equal(expected.Select(static v => unchecked((sbyte)v)), MessagePackSerializer.Deserialize<sbyte[]>(wire.ToArray()));
            }
        }
    }

    [Fact]
    public void UncommonWidthsAndInvalidTokens_KeepScalarSemantics()
    {
        for (int i = 0; i < 32; i++)
        {
            // An unusual but valid encoding of 42. Then overflow it, and replace it with a reserved code.
            byte[] body = [.. Enumerable.Repeat((byte)1, i), 0xcd, 0, 42, .. Enumerable.Repeat((byte)1, 31 - i)];
            byte[] wire = [0xdc, 0, 32, .. body];
            Assert.Equal(42, MessagePackSerializer.Deserialize<List<byte>>(wire)[i]);
            Assert.Equal(42, MessagePackSerializer.Deserialize<byte[]>(wire)[i]);
            Assert.Equal(42, MessagePackSerializer.Deserialize<sbyte[]>(wire)[i]);
            wire[4 + i] = 1;
            foreach (byte code in new byte[] { 0xcd, 0xc1 })
            {
                wire[3 + i] = code;
                var reused = Enumerable.Repeat((byte)9, 32).ToList();
                Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize(wire, ref reused));
                Assert.Equal(Enumerable.Repeat((byte)1, i).Concat(Enumerable.Repeat((byte)9, 32 - i)), reused);
                Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<byte[]>(wire));
                Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<sbyte[]>(wire));
            }
        }
    }

    [Fact]
    public void TruncatedBinDoesNotResizeTheList()
    {
        var list = new List<byte> { 1, 2, 3 };
        Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize([0xc6, 0x7f, 0xff, 0xff, 0xff], ref list));
        Assert.Equal([1, 2, 3], list);
    }

    [Fact]
    public void ByteList_UsesCustomElementFormatter()
    {
        var options = new MessagePackSerializerOptions(new MessagePackFormatterResolver(
            [new FlippedByteFormatterFactory(), MessagePackFormatterFactory.Default]));
        var list = Enumerable.Range(0, 256).Select(static i => (byte)i).ToList();
        var wire = Oracle.Serialize(list.AsEnumerable().Reverse().ToList());
        Assert.Equal(wire, MessagePackSerializer.Serialize(list, options));
        Assert.Equal(list, MessagePackSerializer.Deserialize<List<byte>>(wire, options));
    }
}

public sealed partial class FlippedByteFormatterFactory : MessagePackFormatterFactory
{
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type) =>
        type == typeof(byte) ? new Formatter<TWriteBuffer, TReadBuffer>() : null;

    sealed class Formatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, byte>
        where TWriteBuffer : struct, IWriteBuffer, allows ref struct
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        public void Initialize(MessagePackFormatterResolver resolver) { }
        public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, byte value) => buffer.WriteByte((byte)(255 - value));
        public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref byte value) => value = (byte)(255 - buffer.ReadByte());
    }
}
