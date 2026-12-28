using System.Buffers.Text;
using System.Globalization;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using MessagePack.Internal;

// Is the decimal text fast path (Utf8Decimal) a win for decimals in general, or only for the invoices of
// InvoiceBenchmark, whose values all have 8 digits or fewer? One row pair per shape of value, 200,000 values drawn at
// random (10% negative), converted alone:
//   Quantity  - integers 0..999                                  short path (8 digits or fewer, one register)
//   Price2    - up to 999,999.99, two decimals                   short path
//   Rate6     - 0.000000..9.999999, six decimals                 short path
//   Money14   - up to 999,999,999,999.99, two decimals           long path (9..19 digits)
//   Digits19  - any 64-bit mantissa, scale 0..18                 long path; the 20-digit ones go to the BCL on parse
//   Wide96    - a mantissa over 64 bits, scale 0..28             declined: what the test costs in front of the BCL
//   Mixed     - each value drawn from one of the six above       the three paths in an unpredictable order
// Rows:
//   Bcl      - Utf8Formatter / Utf8Parser
//   Library  - what DecimalFormatter and DecimalCodec do: Utf8Decimal first, the BCL when it declines
//
// MEASURED (Ryzen AI 9 HX 470, .NET 11, --iterations=6, one run; ns per value, Bcl / Library):
//              text    Format                  Parse
//   Quantity    3.0 B  14.3 /  4.7  (0.33)     12.8 /  6.7  (0.52)
//   Price2      9.0 B  19.6 /  4.5  (0.23)     19.8 /  7.5  (0.38)
//   Rate6       8.1 B  18.2 /  4.6  (0.25)     19.5 /  6.7  (0.34)
//   Money14    15.0 B  32.6 / 13.7  (0.42)     24.7 /  9.7  (0.39)
//   Digits19   20.4 B  49.6 / 23.8  (0.48)     42.6 / 32.0  (0.75)   46% of the texts have 20 digits: the BCL's
//   Wide96     29.8 B  60.9 / 61.1  (1.00)     57.7 / 59.4  (1.03)   all declined
//   Mixed      14.2 B  46.3 / 23.2  (0.50)     35.6 / 25.5  (0.72)   17% / 24% declined
// Every value with a 64-bit mantissa gains, the short ones most (the invoices are the best case, not the typical
// one); a value that is declined pays for the test within the noise of the run (2 ns of 58 at most).
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory, BenchmarkLogicalGroupRule.ByParams)]
[CategoriesColumn]
public class DecimalTextShapeBenchmark
{
    const int SampleCount = 200_000;

    public enum ValueShape
    {
        Quantity,
        Price2,
        Rate6,
        Money14,
        Digits19,
        Wide96,
        Mixed,
    }

    [Params(ValueShape.Quantity, ValueShape.Price2, ValueShape.Rate6, ValueShape.Money14, ValueShape.Digits19, ValueShape.Wide96, ValueShape.Mixed)]
    public ValueShape Shape { get; set; }

    decimal[] values = null!;
    byte[] text = null!;
    int[] offsets = null!;
    byte[] scratch = null!;

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(42);
        values = new decimal[SampleCount];
        for (int i = 0; i < values.Length; i++)
        {
            var shape = Shape == ValueShape.Mixed ? (ValueShape)random.Next(6) : Shape;
            values[i] = Draw(random, shape);
        }

        scratch = new byte[64];
        var bytes = new List<byte>();
        offsets = new int[values.Length + 1];
        var declinedFormat = 0;
        var declinedParse = 0;
        Span<byte> expected = stackalloc byte[64];
        for (int i = 0; i < values.Length; i++)
        {
            offsets[i] = bytes.Count;
            var ascii = System.Text.Encoding.ASCII.GetBytes(values[i].ToString(CultureInfo.InvariantCulture));
            bytes.AddRange(ascii);

            // the two rows must do the same work: the same bytes out, the same value back
            Utf8Formatter.TryFormat(values[i], expected, out var expectedLength);
            var written = Utf8Decimal.TryFormat(values[i], scratch);
            if (written == 0)
            {
                declinedFormat++;
            }
            else if (!scratch.AsSpan(0, written).SequenceEqual(expected.Slice(0, expectedLength)))
            {
                throw new InvalidOperationException($"format differs for {values[i]}");
            }
            // against the BCL's reading of the text, not the value: a negative zero is written as "0"
            Utf8Parser.TryParse(ascii, out decimal expectedValue, out _);
            if (!Utf8Decimal.TryParse(ascii, ascii.Length, out var parsed))
            {
                declinedParse++;
            }
            else if (!decimal.GetBits(parsed).AsSpan().SequenceEqual(decimal.GetBits(expectedValue)))
            {
                throw new InvalidOperationException($"parse differs for {values[i]}");
            }
        }
        offsets[values.Length] = bytes.Count;
        // room after the last text, as a document has after a value
        bytes.AddRange(new byte[16]);
        text = bytes.ToArray();

        Console.WriteLine($"// {Shape}: average text {(double)offsets[values.Length] / values.Length:N1} B, " +
            $"left to the BCL: {declinedFormat * 100.0 / values.Length:N1}% formatting, {declinedParse * 100.0 / values.Length:N1}% parsing");
    }

    static decimal Draw(Random random, ValueShape shape)
    {
        var negative = random.Next(10) == 0;
        switch (shape)
        {
            case ValueShape.Quantity:
                return new decimal(random.Next(1000), 0, 0, negative, 0);
            case ValueShape.Price2:
                return new decimal(random.Next(100_000_000), 0, 0, negative, 2);
            case ValueShape.Rate6:
                return new decimal(random.Next(10_000_000), 0, 0, negative, 6);
            case ValueShape.Money14:
                {
                    var cents = random.NextInt64(100_000_000_000_000);
                    return new decimal((int)cents, (int)(cents >> 32), 0, negative, 2);
                }
            case ValueShape.Digits19:
                {
                    var mantissa = random.NextInt64(long.MinValue, long.MaxValue);
                    return new decimal((int)mantissa, (int)(mantissa >> 32), 0, negative, (byte)random.Next(19));
                }
            default:
                return new decimal(random.Next(), random.Next(), random.Next(1, int.MaxValue), negative, (byte)random.Next(29));
        }
    }

    [BenchmarkCategory("Format"), Benchmark(Baseline = true, OperationsPerInvoke = SampleCount)]
    public int Format_Bcl()
    {
        var sum = 0;
        var destination = scratch;
        foreach (var value in values)
        {
            Utf8Formatter.TryFormat(value, destination, out var written);
            sum += written;
        }
        return sum;
    }

    [BenchmarkCategory("Format"), Benchmark(OperationsPerInvoke = SampleCount)]
    public int Format_Library()
    {
        var sum = 0;
        var destination = scratch;
        foreach (var value in values)
        {
            var written = Utf8Decimal.TryFormat(value, destination);
            if (written == 0)
            {
                Utf8Formatter.TryFormat(value, destination, out written);
            }
            sum += written;
        }
        return sum;
    }

    [BenchmarkCategory("Parse"), Benchmark(Baseline = true, OperationsPerInvoke = SampleCount)]
    public decimal Parse_Bcl()
    {
        var last = 0m;
        var offsets = this.offsets;
        ReadOnlySpan<byte> text = this.text;
        for (int i = 0; i < offsets.Length - 1; i++)
        {
            Utf8Parser.TryParse(text.Slice(offsets[i], offsets[i + 1] - offsets[i]), out decimal value, out _);
            last = value; // keep the last: summing would measure decimal addition
        }
        return last;
    }

    [BenchmarkCategory("Parse"), Benchmark(OperationsPerInvoke = SampleCount)]
    public decimal Parse_Library()
    {
        var last = 0m;
        var offsets = this.offsets;
        ReadOnlySpan<byte> text = this.text;
        for (int i = 0; i < offsets.Length - 1; i++)
        {
            // the window runs on past the text, as it does inside a document
            var length = offsets[i + 1] - offsets[i];
            if (!Utf8Decimal.TryParse(text.Slice(offsets[i]), length, out var value))
            {
                Utf8Parser.TryParse(text.Slice(offsets[i], length), out value, out _);
            }
            last = value;
        }
        return last;
    }
}
