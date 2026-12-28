// MsgPack104: the BclText control formatters are verbatim twins of the built-in ones; their direct str calls are the benchmarked subject.
#pragma warning disable MsgPack104

using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using InvoiceModels;
using MessagePack;
using MessagePack.Formatters;
using SerializerFoundation;

// The "invoices" document of LsMsgPack's docs/Comparison.md (mlsomers/LsMsgPack PR 113, December 2026), rebuilt here
// so the decimal-as-text cost can be measured in this repository: 100 invoices of strings, DateTimes, one Guid, enums,
// a nested customer and 3-24 lines, each line carrying five decimals (quantity, price, discount, VAT, total).
// The data follows the same distribution with the same seed (the payload totals below match that page), written
// against this repository's model twins: [Key(n)] (array) and keyAsPropertyName (map).
//
// One operation = all 100 invoices, each to its own byte[] / from its own byte[] (the entry that page measures).
// Rows:
//   Default  - the library as built (decimal and Guid as str)
//   BclText  - CONTROL: the str formatters as they were before the fast paths (Utf8Formatter / Utf8Parser), served
//              by a factory in front of the same chain, so the dispatch shape is identical and the delta is the
//              text conversion alone
//   Binary   - DotNetOptimized Guid and decimal (bin 16), the floor a text conversion can approach
// Micro rows (DecimalText_*) run the conversion alone, per value, over the document's decimals drawn in a random order.
//
// The document: 107,420 B as arrays, 278,868 B as maps, 200,638 B as arrays with binary Guid/decimal (the totals of
// that page), 7,170 decimals of which 1,541 are zero and 4,122 have no decimals, 3.7 B of text on average.
//
// MEASURED (Ryzen AI 9 HX 470, .NET 11, --iterations=6 x2; us per 100 invoices, Default / BclText / Binary):
//   Write_Array   84.6 / 176.5 / 62.2   (Default 0.47-0.49 of BclText)
//   Read_Array   140.1 / 176.2 / 109.1  (0.79-0.80)
//   Write_Map    121.7 / 201.3          (0.60-0.61)
//   Read_Map     166.6 / 207.4          (0.80-0.81)
//   per value: format 4.35 ns against Utf8Formatter's 20.6 ns, parse 6.0 ns against Utf8Parser's 19.6 ns
// Before the fast paths Default and BclText were the same row (168.6 / 169.0 writing arrays), which is what makes
// BclText a control. With the text conversion alone taking 110 of those 169 us, the decimals cost more than every
// other field of the invoices together. What is left over Binary is about 3 ns per decimal writing and 4 ns reading.
//
// A note on the micro rows: over the 7,170 decimals in document order the BCL takes 15.8 / 14.4 ns per value and a
// parser that branches on "is there a point" 4.9 ns; in a random order 20.6 / 19.6 ns and 8.4 ns. The branch-free
// parser takes 6.0 ns either way. A document this small is learned by heart by the branch predictor.
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[MemoryDiagnoser]
public class InvoiceBenchmark
{
    const int InvoiceCount = 100;
    const int DecimalSampleCount = 200_000;

    InvoiceK[] arrays = null!;
    InvoiceN[] maps = null!;
    byte[][] arrayPayloads = null!;
    byte[][] mapPayloads = null!;
    byte[][] arrayBinaryPayloads = null!;
    MessagePackSerializerOptions current = null!;
    MessagePackSerializerOptions bclText = null!;
    MessagePackSerializerOptions binary = null!;

    decimal[] decimals = null!;
    byte[] decimalText = null!;
    int[] decimalTextOffsets = null!;
    byte[] scratch = null!;

    [GlobalSetup]
    public void Setup()
    {
        current = new MessagePackSerializerOptions(new MessagePackFormatterResolver(
        [
            SourceGeneratedFormatterFactory.Instance,
            MessagePackFormatterFactory.Default,
        ]));
        bclText = new MessagePackSerializerOptions(new MessagePackFormatterResolver(
        [
            new BclTextFormatterFactory(),
            SourceGeneratedFormatterFactory.Instance,
            MessagePackFormatterFactory.Default,
        ]));
        binary = new MessagePackSerializerOptions(new MessagePackFormatterResolver(
        [
            new BinaryGuidDecimalFormatterFactory(),
            SourceGeneratedFormatterFactory.Instance,
            MessagePackFormatterFactory.Default,
        ]));

        arrays = InvoiceData.Create(InvoiceCount);
        maps = arrays.Select(InvoiceData.ToMap).ToArray();

        arrayPayloads = arrays.Select(x => MessagePackSerializer.Serialize(x, current)).ToArray();
        mapPayloads = maps.Select(x => MessagePackSerializer.Serialize(x, current)).ToArray();
        arrayBinaryPayloads = arrays.Select(x => MessagePackSerializer.Serialize(x, binary)).ToArray();

        // the control must be a control: same bytes as the library, both forms
        for (int i = 0; i < InvoiceCount; i++)
        {
            if (!arrayPayloads[i].AsSpan().SequenceEqual(MessagePackSerializer.Serialize(arrays[i], bclText)) ||
                !mapPayloads[i].AsSpan().SequenceEqual(MessagePackSerializer.Serialize(maps[i], bclText)))
            {
                throw new InvalidOperationException($"invoice {i}: the BclText control writes other bytes than the library");
            }
            foreach (var options in new[] { current, bclText })
            {
                var a = MessagePackSerializer.Deserialize<InvoiceK>(arrayPayloads[i], options)!;
                var m = MessagePackSerializer.Deserialize<InvoiceN>(mapPayloads[i], options)!;
                if (!arrayPayloads[i].AsSpan().SequenceEqual(MessagePackSerializer.Serialize(a, current)) ||
                    !mapPayloads[i].AsSpan().SequenceEqual(MessagePackSerializer.Serialize(m, current)))
                {
                    throw new InvalidOperationException($"invoice {i}: roundtrip mismatch");
                }
            }
        }

        // every decimal of the document in document order, and its text back to back
        var list = new List<decimal>();
        foreach (var invoice in arrays)
        {
            foreach (var line in invoice.Lines!)
            {
                list.Add(line.Quantity);
                list.Add(line.UnitPrice);
                list.Add(line.DiscountPercentage);
                list.Add(line.VatPercentage);
                list.Add(line.LineTotal);
            }
            list.Add(invoice.SubTotal);
            list.Add(invoice.VatTotal);
            list.Add(invoice.Total);
        }
        // the micro rows take the document's decimals in a random order, far more of them than a branch predictor can
        // learn by heart: 7,170 values in document order are memorized within a few invocations, which hides every
        // data-dependent branch of a conversion (how many digits, a point or not)
        var random = new Random(42);
        decimals = new decimal[DecimalSampleCount];
        for (int i = 0; i < decimals.Length; i++)
        {
            decimals[i] = list[random.Next(list.Count)];
        }
        scratch = new byte[64];
        var text = new List<byte>();
        decimalTextOffsets = new int[decimals.Length + 1];
        for (int i = 0; i < decimals.Length; i++)
        {
            decimalTextOffsets[i] = text.Count;
            text.AddRange(System.Text.Encoding.ASCII.GetBytes(decimals[i].ToString(CultureInfo.InvariantCulture)));
        }
        decimalTextOffsets[decimals.Length] = text.Count;
        decimalText = text.ToArray();

        Console.WriteLine($"// invoices: array {arrayPayloads.Sum(x => (long)x.Length):N0} B, map {mapPayloads.Sum(x => (long)x.Length):N0} B, " +
            $"array with binary Guid/decimal {arrayBinaryPayloads.Sum(x => (long)x.Length):N0} B, {list.Count:N0} decimals " +
            $"({list.Count(x => Math.Abs(decimal.Truncate(x * 100)) >= 100_000_000m)} over 8 digits, {list.Count(x => x == 0)} zeros, " +
            $"{list.Count(x => x.Scale == 0)} without decimals, average text {(double)decimalText.Length / decimals.Length:N1} B)");
    }

    [BenchmarkCategory("Write_Array"), Benchmark]
    public byte[] Write_Array_Default() => Write(arrays, current);

    [BenchmarkCategory("Write_Array"), Benchmark(Baseline = true)]
    public byte[] Write_Array_BclText() => Write(arrays, bclText);

    [BenchmarkCategory("Write_Array"), Benchmark]
    public byte[] Write_Array_Binary() => Write(arrays, binary);

    [BenchmarkCategory("Read_Array"), Benchmark]
    public InvoiceK Read_Array_Default() => Read<InvoiceK>(arrayPayloads, current);

    [BenchmarkCategory("Read_Array"), Benchmark(Baseline = true)]
    public InvoiceK Read_Array_BclText() => Read<InvoiceK>(arrayPayloads, bclText);

    [BenchmarkCategory("Read_Array"), Benchmark]
    public InvoiceK Read_Array_Binary() => Read<InvoiceK>(arrayBinaryPayloads, binary);

    [BenchmarkCategory("Write_Map"), Benchmark]
    public byte[] Write_Map_Default() => Write(maps, current);

    [BenchmarkCategory("Write_Map"), Benchmark(Baseline = true)]
    public byte[] Write_Map_BclText() => Write(maps, bclText);

    [BenchmarkCategory("Read_Map"), Benchmark]
    public InvoiceN Read_Map_Default() => Read<InvoiceN>(mapPayloads, current);

    [BenchmarkCategory("Read_Map"), Benchmark(Baseline = true)]
    public InvoiceN Read_Map_BclText() => Read<InvoiceN>(mapPayloads, bclText);

    static byte[] Write<T>(T[] values, MessagePackSerializerOptions options)
    {
        byte[] last = null!;
        for (int i = 0; i < values.Length; i++)
        {
            last = MessagePackSerializer.Serialize(values[i], options);
        }
        return last;
    }

    static T Read<T>(byte[][] payloads, MessagePackSerializerOptions options)
    {
        T last = default!;
        for (int i = 0; i < payloads.Length; i++)
        {
            last = MessagePackSerializer.Deserialize<T>(payloads[i], options)!;
        }
        return last;
    }

    [BenchmarkCategory("DecimalText_Format"), Benchmark(Baseline = true, OperationsPerInvoke = DecimalSampleCount)]
    public int DecimalText_Format_Bcl()
    {
        var sum = 0;
        var destination = scratch;
        foreach (var value in decimals)
        {
            Utf8Formatter.TryFormat(value, destination, out var written);
            sum += written;
        }
        return sum;
    }

    [BenchmarkCategory("DecimalText_Format"), Benchmark(OperationsPerInvoke = DecimalSampleCount)]
    public int DecimalText_Format_Fast()
    {
        var sum = 0;
        var destination = scratch;
        foreach (var value in decimals)
        {
            sum += MessagePack.Internal.Utf8Decimal.TryFormat(value, destination);
        }
        return sum;
    }

    [BenchmarkCategory("DecimalText_Parse"), Benchmark(OperationsPerInvoke = DecimalSampleCount)]
    public decimal DecimalText_Parse_Fast()
    {
        var sum = 0m;
        var offsets = decimalTextOffsets;
        ReadOnlySpan<byte> text = decimalText;
        for (int i = 0; i < offsets.Length - 1; i++)
        {
            // the window runs on to the end of the texts, as it does inside a document
            MessagePack.Internal.Utf8Decimal.TryParse(text.Slice(offsets[i]), offsets[i + 1] - offsets[i], out var value);
            sum = value;
        }
        return sum;
    }

    [BenchmarkCategory("DecimalText_Parse"), Benchmark(Baseline = true, OperationsPerInvoke = DecimalSampleCount)]
    public decimal DecimalText_Parse_Bcl()
    {
        var sum = 0m;
        var offsets = decimalTextOffsets;
        ReadOnlySpan<byte> text = decimalText;
        for (int i = 0; i < offsets.Length - 1; i++)
        {
            Utf8Parser.TryParse(text.Slice(offsets[i], offsets[i + 1] - offsets[i]), out decimal value, out _);
            sum = value; // keep the last: summing would measure decimal addition
        }
        return sum;
    }
}

// the str formatters as they were before the fast paths, to be served in front of the default chain
public sealed partial class BclTextFormatterFactory : MessagePackFormatterFactory
{
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
    {
        if (type == typeof(decimal)) return new BclTextDecimalFormatter<TWriteBuffer, TReadBuffer>();
        if (type == typeof(Guid)) return new BclTextGuidFormatter<TWriteBuffer, TReadBuffer>();
        return null;
    }
}

public sealed partial class BinaryGuidDecimalFormatterFactory : MessagePackFormatterFactory
{
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
    {
        if (type == typeof(decimal)) return new DotNetOptimizedDecimalFormatter<TWriteBuffer, TReadBuffer>();
        if (type == typeof(Guid)) return new DotNetOptimizedGuidFormatter<TWriteBuffer, TReadBuffer>();
        return null;
    }
}

public sealed class BclTextDecimalFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, decimal>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, decimal value)
    {
        var span = buffer.GetSpan(1 + MessagePackRange.MaxFixStringLength);
        if (Utf8Formatter.TryFormat(value, span.Slice(1, MessagePackRange.MaxFixStringLength), out var written))
        {
            span[0] = (byte)(MessagePackCode.MinFixStr | written);
            buffer.Advance(1 + written);
        }
        else
        {
            buffer.WriteString(value.ToString(CultureInfo.InvariantCulture));
        }
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref decimal value)
    {
        var byteCount = buffer.ReadStringHeader();
        if (!buffer.TryGetSpan(byteCount, out var payload))
        {
            throw new MessagePackSerializationException("Truncated MessagePack data reading decimal.");
        }
        if (!Utf8Parser.TryParse(payload.Slice(0, byteCount), out decimal result, out var consumed) || consumed != byteCount)
        {
            throw new MessagePackSerializationException("Can't parse to decimal, input string was not in a correct format.");
        }
        buffer.Advance(byteCount);
        value = result;
    }
}

public sealed class BclTextGuidFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Guid>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Guid value)
    {
        var span = buffer.GetSpan(2 + 36);
        BinaryPrimitives.WriteUInt16LittleEndian(span, (36 << 8) | MessagePackCode.Str8);
        Utf8Formatter.TryFormat(value, span.Slice(2, 36), out _);
        buffer.Advance(2 + 36);
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Guid value)
    {
        var byteCount = buffer.ReadStringHeader();
        if (byteCount != 36)
        {
            throw new MessagePackSerializationException("Unexpected length of string.");
        }
        if (!buffer.TryGetSpan(36, out var payload))
        {
            throw new MessagePackSerializationException("Truncated MessagePack data reading Guid.");
        }
        if (!Utf8Parser.TryParse(payload.Slice(0, 36), out Guid result, out _))
        {
            throw new MessagePackSerializationException("Can't parse to Guid, input string was not in a correct format.");
        }
        buffer.Advance(36);
        value = result;
    }
}

namespace InvoiceModels
{
    public enum InvoiceStatus { Draft, Sent, Paid, Overdue, Cancelled }

    public enum UnitOfMeasure { Piece, Hour, Kilogram, Meter, Liter, Box }

    [MessagePackObject]
    public partial class AddressK
    {
        [Key(0)] public string? Street { get; set; }
        [Key(1)] public string? HouseNumber { get; set; }
        [Key(2)] public string? PostalCode { get; set; }
        [Key(3)] public string? City { get; set; }
        [Key(4)] public string? Region { get; set; }
        [Key(5)] public string? CountryCode { get; set; }
    }

    [MessagePackObject]
    public partial class CustomerK
    {
        [Key(0)] public int CustomerId { get; set; }
        [Key(1)] public string? CompanyName { get; set; }
        [Key(2)] public string? ContactName { get; set; }
        [Key(3)] public string? Email { get; set; }
        [Key(4)] public string? Phone { get; set; }
        [Key(5)] public string? VatNumber { get; set; }
        [Key(6)] public AddressK? BillingAddress { get; set; }
        [Key(7)] public AddressK? ShippingAddress { get; set; }
    }

    [MessagePackObject]
    public partial class InvoiceLineK
    {
        [Key(0)] public int LineNumber { get; set; }
        [Key(1)] public string? ProductCode { get; set; }
        [Key(2)] public string? Description { get; set; }
        [Key(3)] public decimal Quantity { get; set; }
        [Key(4)] public UnitOfMeasure Unit { get; set; }
        [Key(5)] public decimal UnitPrice { get; set; }
        [Key(6)] public decimal DiscountPercentage { get; set; }
        [Key(7)] public decimal VatPercentage { get; set; }
        [Key(8)] public decimal LineTotal { get; set; }
    }

    [MessagePackObject]
    public partial class InvoiceK
    {
        [Key(0)] public Guid Id { get; set; }
        [Key(1)] public string? InvoiceNumber { get; set; }
        [Key(2)] public DateTime InvoiceDate { get; set; }
        [Key(3)] public DateTime DueDate { get; set; }
        [Key(4)] public DateTime? PaidDate { get; set; }
        [Key(5)] public InvoiceStatus Status { get; set; }
        [Key(6)] public string? Currency { get; set; }
        [Key(7)] public string? Reference { get; set; }
        [Key(8)] public string? Notes { get; set; }
        [Key(9)] public CustomerK? Customer { get; set; }
        [Key(10)] public List<InvoiceLineK>? Lines { get; set; }
        [Key(11)] public decimal SubTotal { get; set; }
        [Key(12)] public decimal VatTotal { get; set; }
        [Key(13)] public decimal Total { get; set; }
    }

    [MessagePackObject(keyAsPropertyName: true)]
    public partial class AddressN
    {
        public string? Street { get; set; }
        public string? HouseNumber { get; set; }
        public string? PostalCode { get; set; }
        public string? City { get; set; }
        public string? Region { get; set; }
        public string? CountryCode { get; set; }
    }

    [MessagePackObject(keyAsPropertyName: true)]
    public partial class CustomerN
    {
        public int CustomerId { get; set; }
        public string? CompanyName { get; set; }
        public string? ContactName { get; set; }
        public string? Email { get; set; }
        public string? Phone { get; set; }
        public string? VatNumber { get; set; }
        public AddressN? BillingAddress { get; set; }
        public AddressN? ShippingAddress { get; set; }
    }

    [MessagePackObject(keyAsPropertyName: true)]
    public partial class InvoiceLineN
    {
        public int LineNumber { get; set; }
        public string? ProductCode { get; set; }
        public string? Description { get; set; }
        public decimal Quantity { get; set; }
        public UnitOfMeasure Unit { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal DiscountPercentage { get; set; }
        public decimal VatPercentage { get; set; }
        public decimal LineTotal { get; set; }
    }

    [MessagePackObject(keyAsPropertyName: true)]
    public partial class InvoiceN
    {
        public Guid Id { get; set; }
        public string? InvoiceNumber { get; set; }
        public DateTime InvoiceDate { get; set; }
        public DateTime DueDate { get; set; }
        public DateTime? PaidDate { get; set; }
        public InvoiceStatus Status { get; set; }
        public string? Currency { get; set; }
        public string? Reference { get; set; }
        public string? Notes { get; set; }
        public CustomerN? Customer { get; set; }
        public List<InvoiceLineN>? Lines { get; set; }
        public decimal SubTotal { get; set; }
        public decimal VatTotal { get; set; }
        public decimal Total { get; set; }
    }

    public static class InvoiceData
    {
        static readonly string[] Companies = ["Acme Corporation", "Globex B.V.", "Initech Ltd.", "Umbrella GmbH", "Stark Industries", "Wayne Enterprises", "Hooli Inc.", "Vandelay Industries"];
        static readonly string[] Contacts = ["Jan de Vries", "Maria Jansen", "Peter Smith", "Anna Müller", "Luca Rossi", "Sofia García", "Tom Bakker", "Emma Visser"];
        static readonly string[] Streets = ["Keizersgracht", "Main Street", "Hauptstraße", "Rue de la Paix", "Via Roma", "Kalverstraat", "Baker Street", "Coolsingel"];
        static readonly string[] Cities = ["Amsterdam", "Rotterdam", "London", "Berlin", "Paris", "Rome", "Madrid", "Utrecht"];
        static readonly string[] Countries = ["NL", "NL", "GB", "DE", "FR", "IT", "ES", "NL"];
        static readonly string[] Products = ["Consultancy services", "Software license (annual)", "Office chair, ergonomic", "USB-C docking station", "Printer paper A4, 500 sheets", "Travel expenses", "On-site support", "Cloud hosting, standard tier", "Coffee beans, 1kg", "Network cable Cat6, 5m"];
        static readonly decimal[] VatRates = [21m, 9m, 0m];

        // fixed seed and a fixed order of draws: the payload sizes are comparable across runs and with the page this document comes from
        public static InvoiceK[] Create(int count)
        {
            var random = new Random(42);
            var invoices = new InvoiceK[count];
            for (int i = 0; i < count; i++)
            {
                invoices[i] = CreateInvoice(random, i + 1);
            }
            return invoices;
        }

        static AddressK CreateAddress(Random random, int i)
        {
            var city = random.Next(Cities.Length);
            var street = Streets[random.Next(Streets.Length)];
            var houseNumber = random.Next(1, 500).ToString(CultureInfo.InvariantCulture) + (i % 5 == 0 ? "a" : "");
            var postalCode = random.Next(1000, 9999).ToString(CultureInfo.InvariantCulture) + " " + (char)('A' + random.Next(26)) + (char)('A' + random.Next(26));
            return new AddressK
            {
                Street = street,
                HouseNumber = houseNumber,
                PostalCode = postalCode,
                City = Cities[city],
                Region = i % 3 == 0 ? null : "Region " + city.ToString(CultureInfo.InvariantCulture),
                CountryCode = Countries[city],
            };
        }

        static CustomerK CreateCustomer(Random random, int i)
        {
            var company = Companies[random.Next(Companies.Length)];
            var billing = CreateAddress(random, i);
            var contact = Contacts[random.Next(Contacts.Length)];
            var phone = "+31 " + random.Next(10, 99).ToString(CultureInfo.InvariantCulture) + " " + random.Next(1000000, 9999999).ToString(CultureInfo.InvariantCulture);
            var vatNumber = "NL" + random.Next(100000000, 999999999).ToString(CultureInfo.InvariantCulture) + "B01";
            return new CustomerK
            {
                CustomerId = 10000 + i,
                CompanyName = company,
                ContactName = contact,
                Email = "invoices@" + company.Split(' ')[0].ToLowerInvariant() + ".example.com",
                Phone = phone,
                VatNumber = vatNumber,
                BillingAddress = billing,
                ShippingAddress = i % 4 == 0 ? CreateAddress(random, i + 1) : billing,
            };
        }

        static InvoiceK CreateInvoice(Random random, int i)
        {
            var invoiceDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(random.Next(365));
            var status = (InvoiceStatus)random.Next(5);
            DateTime? paidDate = status == InvoiceStatus.Paid ? invoiceDate.AddDays(random.Next(1, 30)) : null;
            var reference = "PO-" + random.Next(100000, 999999).ToString(CultureInfo.InvariantCulture);

            var invoice = new InvoiceK
            {
                Id = Guid.NewGuid(),
                InvoiceNumber = "INV-2026-" + i.ToString("D5", CultureInfo.InvariantCulture),
                InvoiceDate = invoiceDate,
                DueDate = invoiceDate.AddDays(30),
                PaidDate = paidDate,
                Status = status,
                Currency = "EUR",
                Reference = reference,
                Notes = i % 2 == 0 ? "Please mention the invoice number when making the payment. Thank you for your business!" : null,
                Customer = CreateCustomer(random, i),
                Lines = [],
            };

            var lineCount = random.Next(3, 25);
            for (int l = 1; l <= lineCount; l++)
            {
                decimal quantity = random.Next(1, 100);
                var unitPrice = Math.Round((decimal)(random.NextDouble() * 500), 2);
                var discount = l % 4 == 0 ? 10m : 0m;
                var vat = VatRates[random.Next(VatRates.Length)];
                var lineTotal = Math.Round(quantity * unitPrice * (100m - discount) / 100m, 2);
                var productCode = "P" + random.Next(1000, 9999).ToString(CultureInfo.InvariantCulture);
                var description = Products[random.Next(Products.Length)];

                invoice.Lines.Add(new InvoiceLineK
                {
                    LineNumber = l,
                    ProductCode = productCode,
                    Description = description,
                    Quantity = quantity,
                    Unit = (UnitOfMeasure)random.Next(6),
                    UnitPrice = unitPrice,
                    DiscountPercentage = discount,
                    VatPercentage = vat,
                    LineTotal = lineTotal,
                });

                invoice.SubTotal += lineTotal;
                invoice.VatTotal += Math.Round(lineTotal * vat / 100m, 2);
            }
            invoice.Total = invoice.SubTotal + invoice.VatTotal;
            return invoice;
        }

        static AddressN? ToMap(AddressK? x) => x is null ? null : new AddressN
        {
            Street = x.Street,
            HouseNumber = x.HouseNumber,
            PostalCode = x.PostalCode,
            City = x.City,
            Region = x.Region,
            CountryCode = x.CountryCode,
        };

        public static InvoiceN ToMap(InvoiceK x)
        {
            var billing = ToMap(x.Customer!.BillingAddress);
            return new InvoiceN
            {
                Id = x.Id,
                InvoiceNumber = x.InvoiceNumber,
                InvoiceDate = x.InvoiceDate,
                DueDate = x.DueDate,
                PaidDate = x.PaidDate,
                Status = x.Status,
                Currency = x.Currency,
                Reference = x.Reference,
                Notes = x.Notes,
                Customer = new CustomerN
                {
                    CustomerId = x.Customer.CustomerId,
                    CompanyName = x.Customer.CompanyName,
                    ContactName = x.Customer.ContactName,
                    Email = x.Customer.Email,
                    Phone = x.Customer.Phone,
                    VatNumber = x.Customer.VatNumber,
                    BillingAddress = billing,
                    ShippingAddress = ReferenceEquals(x.Customer.ShippingAddress, x.Customer.BillingAddress) ? billing : ToMap(x.Customer.ShippingAddress),
                },
                Lines = x.Lines!.Select(l => new InvoiceLineN
                {
                    LineNumber = l.LineNumber,
                    ProductCode = l.ProductCode,
                    Description = l.Description,
                    Quantity = l.Quantity,
                    Unit = l.Unit,
                    UnitPrice = l.UnitPrice,
                    DiscountPercentage = l.DiscountPercentage,
                    VatPercentage = l.VatPercentage,
                    LineTotal = l.LineTotal,
                }).ToList(),
                SubTotal = x.SubTotal,
                VatTotal = x.VatTotal,
                Total = x.Total,
            };
        }
    }
}
