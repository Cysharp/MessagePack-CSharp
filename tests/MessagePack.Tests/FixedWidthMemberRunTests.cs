using System.Buffers;
using SerializerFoundation;
using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

public class FixedWidthMemberRunTests
{
    static readonly MessagePackSerializerOptions Aot = MessagePackSerializerOptions.DefaultAot with { RejectTrailingData = true };

    [MessagePackObject]
    public sealed class Sample
    {
        [Key(0)] public int Id { get; set; }
        [Key(1)] public float X { get; set; }
        [Key(2)] public bool Active { get; set; }
        [Key(3)] public double Y { get; set; }
        [Key(4)] public int Count { get; set; }
        [Key(5)] public bool First { get; set; }
        [Key(6)] public bool Second { get; set; }
        [Key(8)] public bool Visible { get; set; }
        [Key(9)] public float Scale { get; set; }
        public MessagePackUnknownMembers? Extra { get; set; }
    }

    [Fact]
    public void MultipleRuns_PreserveBitsAndUnknownSlotsAcrossEverySplit()
    {
        // Three runs separated by a variable-width integer and a retired key, then an unknown tail.
        var nan = BitConverter.Int32BitsToSingle(0x7fc12345);
        // Use the typed integer encodings. The object formatter preserves boxed integers' widths.
        byte[] bytes = [0x9b, .. V4.Serialize(100000), .. V4.Serialize(nan), 0xc2, .. V4.Serialize(-0d),
            .. V4.Serialize(-200), 0xc3, 0xc2, .. V4.Serialize("old"), 0xc3, .. V4.Serialize(2.5f), 0x92, 1, 2];
        Check(V4.Deserialize<Sample>(bytes, Aot));
        for (int i = 1; i < bytes.Length; i++)
        {
            var first = new Segment(bytes.AsMemory(0, i));
            var last = new Segment(bytes.AsMemory(i), first);
            Check(V4.Deserialize<Sample>(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length), Aot));
        }

        void Check(Sample result)
        {
            Assert.Equal(2, result.Extra!.Count);
            Assert.Equal(bytes, V4.Serialize(result, Aot));
        }
    }

    [Fact]
    public void ForeignWidthsAndShortRun_RespectArrayCountAndKeepMissingValues()
    {
        // Interchange float32 and float64. The byte following the short array is itself a valid boolean.
        byte[] bytes = [.. V4.Serialize(new object[] { 1, 1.5d, true, 2.25f, 4, false }), 0xc2];
        var buffer = new ReadOnlySpanReadBuffer(bytes);
        var original = new Sample { First = true, Second = true, Scale = 10f };
        var target = original;
        V4.Deserialize(ref buffer, ref target, Aot);
        Assert.Same(original, target);
        Assert.Equal((1, 1.5f, true, 2.25d, 4), (target.Id, target.X, target.Active, target.Y, target.Count));
        Assert.Equal((false, true, 10f), (target.First, target.Second, target.Scale));
        Assert.Equal(1, buffer.BytesRemaining);
    }

    [Fact]
    public void InvalidBoolean_OnlyEarlierMembersAreApplied()
    {
        var bytes = V4.Serialize(new object[] { 1, 2f, false, 3d, 4, true, true });
        for (int code = 0; code <= byte.MaxValue; code++)
        {
            if (code is 0xc2 or 0xc3) continue;
            bytes[^1] = (byte)code;
            var target = new Sample();
            var buffer = new ReadOnlySpanReadBuffer(bytes);
            try
            {
                V4.Deserialize(ref buffer, ref target, Aot);
                Assert.Fail($"Accepted 0x{code:x2} as a boolean");
            }
            catch (MessagePackSerializationException)
            {
                Assert.Equal(1, buffer.BytesRemaining);
                Assert.Equal((4, true, false), (target.Count, target.First, target.Second));
            }
        }
    }

    [MessagePackObject]
    public sealed record Position([property: Key(0)] bool Visible, [property: Key(1)] float X, [property: Key(2)] bool Active = true);

    [MessagePackObject]
    public record struct MutablePosition([property: Key(0)] bool Visible, [property: Key(1)] float X, [property: Key(2)] bool Active);

    [MessagePackObject]
    public readonly record struct ImmutablePosition([property: Key(0)] bool Visible, [property: Key(1)] float X, [property: Key(2)] bool Active);

    [Fact]
    public void PositionalRecords_ReadMixedRunsAndPreserveConstructorDefaults()
    {
        var value = new Position(true, -1.25f, false);
        var bytes = V4.Serialize(value, Aot);
        Assert.Equal(value, V4.Deserialize<Position>(bytes, Aot));
        Assert.Equal(new MutablePosition(true, -1.25f, false), V4.Deserialize<MutablePosition>(bytes, Aot));
        Assert.Equal(new ImmutablePosition(true, -1.25f, false), V4.Deserialize<ImmutablePosition>(bytes, Aot));
        Assert.Equal(new Position(false, 7f, true), V4.Deserialize<Position>([0x92, 0xc2, 7], Aot));
    }

    [MessagePackObject]
    public class Flags
    {
        [Key(0)] public bool First { get; set; }
        [Key(1)] public bool Second { get; set; }
        [Key(2)] public bool Custom { get => false; set { if (value) throw new InvalidOperationException(); } }
        [Key(3)] public virtual bool Overridable { get; set; }
        [Key(4)] public bool Last { get; set; }
    }

    sealed class DerivedFlags : Flags
    {
        public override bool Overridable { get => false; set => throw new InvalidOperationException(); }
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public void ThrowingSetter_ConsumesExactlyItsOwnToken(bool throwInCustom, int remaining)
    {
        byte[] bytes = [0x95, 0xc3, 0xc3, throwInCustom ? (byte)0xc3 : (byte)0xc2, 0xc3, 0xc3];
        var buffer = new ReadOnlySpanReadBuffer(bytes);
        Flags target = new DerivedFlags();
        try
        {
            V4.Deserialize(ref buffer, ref target, Aot);
            Assert.Fail("The setter should have thrown");
        }
        catch (InvalidOperationException)
        {
            Assert.Equal(remaining, buffer.BytesRemaining);
            Assert.Equal((true, true, false), (target.First, target.Second, target.Last));
        }
    }

    sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, Segment? previous = null)
        {
            Memory = memory;
            if (previous is null) return;
            RunningIndex = previous.RunningIndex + previous.Memory.Length;
            previous.Next = this;
        }
    }
}
