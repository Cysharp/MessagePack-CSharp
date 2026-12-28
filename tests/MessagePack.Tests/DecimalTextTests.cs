using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Text;

namespace MessagePack.Tests;

[MessagePackObject]
public class DecimalTextPrices
{
    [Key(0)] public decimal First { get; set; }
    [Key(1)] public decimal? Second { get; set; }
    [Key(2)] public decimal Last { get; set; }
}

// decimal as str: the formatter converts a mantissa of 64 bits itself (Utf8Decimal) and leaves the rest to the BCL.
// The wire format is whatever Utf8Formatter writes and the value whatever Utf8Parser reads, so both are held to
// that here: every text must be the BCL's byte for byte, every parsed value the BCL's bit for bit (scale and sign of
// a zero included), and whatever the BCL rejects must be rejected. The oracle is the BCL of the runtime the test runs
// on, which matters: a "-0" keeps its sign on .NET and loses it on .NET Framework.
//
// Public API only: this file is also compiled into MessagePack.Tests.Net8 (the netstandard2.1 asset),
// MessagePack.Tests.NetFx (netstandard2.0), MessagePack.Tests.Net9 and MessagePack.Tests.Net11.
public class DecimalTextTests
{
    static readonly byte[] Follower = Encoding.ASCII.GetBytes("12345678");

    static byte[] BclText(decimal value)
    {
        var buffer = new byte[64];
        Assert.True(Utf8Formatter.TryFormat(value, buffer, out var written));
        return buffer.AsSpan(0, written).ToArray();
    }

    static byte[] Str(byte[] text)
    {
        var header = text.Length <= 31 ? new[] { (byte)(0xa0 | text.Length) } : new byte[] { 0xd9, checked((byte)text.Length) };
        return header.Concat(text).ToArray();
    }

    static bool SameBits(decimal x, decimal y) => decimal.GetBits(x).AsSpan().SequenceEqual(decimal.GetBits(y));

    static string Describe(decimal value) => string.Join(",", decimal.GetBits(value).Select(x => x.ToString("X8")));

    // the text is the BCL's, and reading it back gives the BCL's value
    static void AssertFormat(decimal value)
    {
        var expected = BclText(value);
        var actual = MessagePackSerializer.Serialize(value);
        if (actual.Length != expected.Length + 1 || actual[0] != (0xa0 | expected.Length) || !actual.AsSpan(1).SequenceEqual(expected))
        {
            Assert.Fail($"[{Describe(value)}] is written as '{Encoding.ASCII.GetString(actual, 1, actual.Length - 1)}', the BCL writes '{Encoding.ASCII.GetString(expected)}'");
        }
        AssertParse(expected);
    }

    // the value is the BCL's, or the text is rejected when the BCL rejects it; alone (the readable window ends with
    // the text) and followed by another value (the window runs on, which lets a short text be read as one word)
    static void AssertParse(byte[] text)
    {
        var ok = Utf8Parser.TryParse(text, out decimal expected, out int consumed) && consumed == text.Length;
        var alone = Str(text);
        var followed = new byte[] { 0x92 }.Concat(alone).Concat(Str(Follower)).ToArray();

        if (!ok)
        {
            try
            {
                var wrong = MessagePackSerializer.Deserialize<decimal>(alone);
                Assert.Fail($"'{Encoding.UTF8.GetString(text)}' is read as [{Describe(wrong)}], the BCL rejects it");
            }
            catch (MessagePackSerializationException)
            {
            }
            try
            {
                var wrong = MessagePackSerializer.Deserialize<decimal[]>(followed)![0];
                Assert.Fail($"'{Encoding.UTF8.GetString(text)}' (followed) is read as [{Describe(wrong)}], the BCL rejects it");
            }
            catch (MessagePackSerializationException)
            {
            }
            return;
        }

        var a = MessagePackSerializer.Deserialize<decimal>(alone);
        if (!SameBits(expected, a))
        {
            Assert.Fail($"'{Encoding.UTF8.GetString(text)}' is read as [{Describe(a)}], the BCL reads [{Describe(expected)}]");
        }
        var b = MessagePackSerializer.Deserialize<decimal[]>(followed)!;
        if (!SameBits(expected, b[0]) || b[1] != 12345678m)
        {
            Assert.Fail($"'{Encoding.UTF8.GetString(text)}' (followed) is read as [{Describe(b[0])}], the BCL reads [{Describe(expected)}]");
        }
    }

    static decimal Make(ulong low, uint high, bool negative, int scale) =>
        new decimal(unchecked((int)low), unchecked((int)(low >> 32)), unchecked((int)high), negative, (byte)scale);

    [Theory]
    [InlineData(29 << 16)] // one past the maximum scale
    [InlineData(1)] // reserved low bit
    [InlineData(1 << 24)] // reserved high bit
    public void Format_RejectsInvalidFlagsBeforeFormattingOrFallingBack(int flags)
    {
        foreach (var high in new uint[] { 0, 1 })
        {
            // Both the fast path and the 96-bit fallback must accept scale 28.
            var values = new[] { Make(3, high, false, 28) };
            AssertFormat(values[0]);

            // Simulate a value supplied by interop. Find the flags word without assuming its offset.
            var words = MemoryMarshal.Cast<decimal, int>(values.AsSpan());
            var index = words.IndexOf(28 << 16);
            Assert.True(index >= 0);
            words[index] = flags;
            Assert.Equal(flags, decimal.GetBits(values[0])[3]);
            Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Serialize(values[0]));
        }
    }

    [Fact]
    public void Format_EdgesOfEveryDigitCount_AtEveryScale()
    {
        var mantissas = new List<ulong> { 0, 5, 50, 500, 12345678, 99999999, 100000000, uint.MaxValue, (ulong)uint.MaxValue + 1, 1UL << 63, ulong.MaxValue };
        ulong power = 1;
        for (int digits = 0; digits <= 19; digits++)
        {
            mantissas.Add(power - 1);
            mantissas.Add(power);
            mantissas.Add(power + 1);
            if (digits < 19)
            {
                power *= 10;
            }
        }

        foreach (var mantissa in mantissas)
        {
            for (int scale = 0; scale <= 28; scale++)
            {
                AssertFormat(Make(mantissa, 0, false, scale));
                AssertFormat(Make(mantissa, 0, true, scale));
                // over 64 bits: the BCL's own text, through the fallback
                AssertFormat(Make(mantissa, 1, false, scale));
                AssertFormat(Make(mantissa, uint.MaxValue, true, scale));
            }
        }
    }

    [Fact]
    public void Format_ShortMantissas()
    {
        // every value of the low 4 digits and of the next digit, at the scales on both sides of the short path's limit
        for (uint mantissa = 0; mantissa <= 20_000; mantissa++)
        {
            foreach (var scale in new[] { 0, 2, 7, 8 })
            {
                AssertFormat(Make(mantissa, 0, false, scale));
            }
        }
        // every value of the high 4 digits
        for (uint top = 0; top < 10_000; top++)
        {
            foreach (var low in new uint[] { 0, 1, 1234, 9999 })
            {
                AssertFormat(Make((top * 10_000) + low, 0, false, 0));
                AssertFormat(Make((top * 10_000) + low, 0, true, 2));
            }
        }
        // and a walk through all 8 digits
        for (uint mantissa = 0; mantissa < 100_000_000; mantissa += 9_973)
        {
            AssertFormat(Make(mantissa, 0, true, 0));
            AssertFormat(Make(mantissa, 0, false, 5));
            AssertFormat(Make(mantissa, 0, false, 7));
        }
    }

    [Fact]
    public void Format_Random()
    {
        var random = new Random(20261228);
        for (int i = 0; i < 100_000; i++)
        {
            // a mantissa of 1 to 96 bits, so every digit count comes up about as often
            var bits = random.Next(1, 97);
            var low = ((ulong)(uint)random.Next(int.MinValue, int.MaxValue) << 32) | (uint)random.Next(int.MinValue, int.MaxValue);
            var high = (uint)random.Next(int.MinValue, int.MaxValue);
            if (bits <= 64)
            {
                high = 0;
                low >>= 64 - bits;
            }
            else
            {
                high >>= 96 - bits;
            }
            AssertFormat(Make(low, high, random.Next(2) == 0, random.Next(0, 29)));
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.00")]
    [InlineData("-0")]
    [InlineData("-0.0")]
    [InlineData("-0.00")]
    [InlineData("-000")]
    [InlineData("1.10")]
    [InlineData("007")]
    [InlineData("00")]
    [InlineData("000.000")]
    [InlineData("0.50")]
    [InlineData(".5")]
    [InlineData("5.")]
    [InlineData("-.5")]
    [InlineData("-5.")]
    [InlineData("+5")]
    [InlineData("+0")]
    [InlineData(" 5")]
    [InlineData("5 ")]
    [InlineData("1e2")]
    [InlineData("1E2")]
    [InlineData("1.5e-3")]
    [InlineData("")]
    [InlineData("-")]
    [InlineData(".")]
    [InlineData("-.")]
    [InlineData("--1")]
    [InlineData("1-")]
    [InlineData("1,000")]
    [InlineData("1.2.3")]
    [InlineData("1..2")]
    [InlineData("12345678")]
    [InlineData("1234567.")]
    [InlineData(".1234567")]
    [InlineData("-1234567")]
    [InlineData("-12345678")]
    [InlineData("-1234.567")]
    [InlineData("123456789")]
    [InlineData("12345.6789")]
    [InlineData("9999999999999999999")]
    [InlineData("999999999.9999999999")]
    [InlineData("18446744073709551615")]
    [InlineData("18446744073709551616")]
    [InlineData("99999999999999999999")]
    [InlineData("1.0000000000000000000")]
    [InlineData("79228162514264337593543950335")]
    [InlineData("79228162514264337593543950336")]
    [InlineData("0.0000000000000000000000000001")]
    [InlineData("0.00000000000000000000000000001")]
    [InlineData("0.00000000000000000000000000005")]
    [InlineData("1.00000000000000000000000000000")]
    [InlineData("12345678901234567890123456789012345")]
    [InlineData("0000000000000000000000000000000000001")]
    [InlineData("1.10000000000000000000000000000000")]
    [InlineData("１")]
    [InlineData("１.５")]
    [InlineData("1\0")]
    [InlineData("1\0\0\0\0\0\0\0")]
    [InlineData("0x10")]
    [InlineData("Infinity")]
    [InlineData("NaN")]
    [InlineData("1_000")]
    [InlineData("1/2")]
    [InlineData("1:2")]
    public void Parse_Texts(string text)
    {
        AssertParse(Encoding.UTF8.GetBytes(text));
    }

    [Fact]
    public void Parse_Random()
    {
        var random = new Random(20261229);
        // mostly digits, with everything a number can contain and a few bytes on both sides of '0'-'9' and '.'
        var alphabet = Encoding.ASCII.GetBytes("00112233445566778899..-+eE ,/:\0");
        for (int i = 0; i < 200_000; i++)
        {
            var text = new byte[random.Next(0, 25)];
            for (int j = 0; j < text.Length; j++)
            {
                // digits only two times out of three: a longer text of pure noise almost never gets past its first bytes
                text[j] = random.Next(3) != 0 ? (byte)('0' + random.Next(10)) : alphabet[random.Next(alphabet.Length)];
            }
            AssertParse(text);
        }
    }

    [Fact]
    public void Parse_OneByteOffAValidText()
    {
        var random = new Random(20261230);
        var replacements = Encoding.ASCII.GetBytes("0159.-+eE ,/:\0\x7f");
        for (int i = 0; i < 20_000; i++)
        {
            var bits = random.Next(1, 65);
            var low = (((ulong)(uint)random.Next(int.MinValue, int.MaxValue) << 32) | (uint)random.Next(int.MinValue, int.MaxValue)) >> (64 - bits);
            var text = BclText(Make(low, 0, random.Next(2) == 0, random.Next(0, 9)));
            var at = random.Next(text.Length);
            foreach (var replacement in replacements)
            {
                var mutated = (byte[])text.Clone();
                mutated[at] = replacement;
                AssertParse(mutated);
            }
            // and the high bit, which no check on a whole word may let through as the digit below it
            var high = (byte[])text.Clone();
            high[at] |= 0x80;
            AssertParse(high);
        }
    }

    // inside an object: the last member's text ends the payload, the others are followed by more
    [Fact]
    public void Roundtrip_AsMembers()
    {
        var value = new DecimalTextPrices { First = 12.50m, Second = -0.05m, Last = 1234567.89m };
        var bytes = MessagePackSerializer.Serialize(value);
        Assert.Equal(new byte[] { 0x93 }.Concat(Str(BclText(12.50m))).Concat(Str(BclText(-0.05m))).Concat(Str(BclText(1234567.89m))), bytes);

        var back = MessagePackSerializer.Deserialize<DecimalTextPrices>(bytes)!;
        Assert.True(SameBits(value.First, back.First));
        Assert.True(SameBits(value.Second!.Value, back.Second!.Value));
        Assert.True(SameBits(value.Last, back.Last));
    }
}
