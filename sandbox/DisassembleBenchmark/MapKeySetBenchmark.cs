using System.Reflection;
using System.Text;
using BenchmarkDotNet.Attributes;
using MessagePack;

// The generated string-key Deserialize across key sets: what the key match costs when the member names are not the
// sixteen ordinary ones MapKeyMatchBenchmark was built on.
//
// Background. The generator matches a key by its UTF-8 length first, then by constant-width reads of the key
// (ObjectEmitter.EmitStringKeyAutomata). MapKeyMatchBenchmark chose that shape on one member table where no two
// members of a length share their first read, so nothing in it showed what happens after the first read. This
// benchmark holds the member count and the payload fixed and varies only how the names relate to each other.
//
// Key sets (models in MapKeySetModels.g.cs, written by MapKeySetModels.make.py; every member an int):
//   Ordinary16   MapKeyMatchBenchmark's table: lengths 2 to 12, at most three members to a length, first reads distinct
//   Pairs16      eight pairs that share a length and their first eight bytes (shippingAddressLine1 / 2)
//   Families48   six prefixes times eight suffixes (ShippingName, ShippingCode, ...): forty 12-byte keys, eight to a
//                first read
//   Suffix<N>    Property000 ...: one length, one first read, the number in the last read
//   Prefix<N>    000Property ...: one length, every first read distinct (the control for Suffix)
//   Short<N>     Slot00 ...: the same as Suffix at the 4-byte read width
//   Middle<N>    ReportColumn000Total ...: the first read shared, the second distinct, a third behind it
//   Long<N>      CustomerBillingAddressLine000 ...: three shared reads ahead of the distinct one
// Orders (120,000 keys an invocation, CLAUDE.md's predictor pitfall; a member's value is one byte):
//   InOrder   every object carries its keys in declaration order: the payload of the same writer
//   Shuffled  a random key order for each object: another writer, or a dictionary behind it
// The row is ns for one key and its value, the object's allocation included.
//
// Setup is self-verifying: the hand-encoded in-order object equals the serializer's bytes, and every object of the
// payload reads back with every member set. VerifyCandidates (--verify) runs it for every set and order.
//
// MEASURED (2026-12-18; i7-13700KF, .NET 11.0.0, ShortRun, one run each; ns for one key):
//   Chain    the generator before: a switch on the first read, then the members that share it compared one after
//            another in declaration order, each with its remaining reads folded into one test
//   Descent  the generator after: a switch at every read while several members remain, one compare once one is left
//                    InOrder            Shuffled
//                Chain   Descent     Chain   Descent
//   Ordinary16    4.39     4.44      14.36    14.12     same generated code
//   Prefix16      4.25     4.33      15.07    14.64     same generated code
//   Prefix100     7.32     7.34      24.67    24.75     same generated code
//   Pairs16       4.81     4.69      15.60    15.27
//   Families48    8.71     5.80      21.64    20.96
//   Suffix16      4.57     4.26      11.49    14.51
//   Short16       4.54     4.24      11.30    14.57
//   Middle16      5.95     4.36      12.06    15.20
//   Long16        5.71     4.57      12.90    15.30
//   Suffix100    65.59     5.69      67.60    22.03
//   Short100     57.78     5.26      56.68    22.08
//   Middle100   126.70     7.58     125.88    25.39
//   Long100     230.82     5.80     233.54    22.44
// The three rows whose generated code is the same give the run-to-run band: 3% at most.
//   - The chain grows with the members that share a first read: at 100 a key costs 57 to 231 ns, and longer keys
//     cost more because every member of the chain compares all its remaining reads. The descent brings the four
//     sets to what Prefix100 costs, the set that never needed it.
//   - Sixteen members in a random order are the one place the chain wins, by 3 ns a key (11.3-12.9 against
//     14.5-15.3). A chain of sixteen mispredicts once, where it leaves; a search over sixteen mispredicts at
//     several of its steps. The descent rows land on Prefix16 and Ordinary16 (14.1-14.6): a set that shares its
//     first read now costs what a set that does not share it always cost.
//   - In declaration order the small sets gain too: nothing measurable for Pairs16, 7% for Suffix16 and Short16,
//     20 to 33% for Long16, Middle16 and Families48.
// The map documents of the RE:Dox corpus whose models change (RedoxBenchmark DeserializeV4Map, --iterations=10,
// two runs of each generator; us, Chain | Descent): Twitter 316, 308 | 295, 305; GitHubEvents 27.6, 28.3 | 27.1,
// 28.4; Instruments 40.2, 40.2 | 41.1, 41.2, where the array row of the same runs, which the change cannot reach,
// read 21.5, 22.6 | 22.8, 22.3. Their groups hold two or three members (profile_*, in_reply_to_*, vibrato_*) and
// nothing moves outside the band. Every other generated formatter of this project is byte-identical.
// VERDICT: the descent bounds the cost of a key by the reads of the key, not by the members that resemble it. It
// carries no member-count threshold that would keep the chain for small groups: the chain's one win above is a
// property of this benchmark's random order, and a threshold would be a number tuned to it.
//
// Usage:
//   dotnet run -c Release -- --verify
//   dotnet run -c Release -- --filter *MapKeySet* --no-disasm
public class MapKeySetBenchmark
{
    public const int KeysPerInvoke = 120_000;

    [Params("Ordinary16", "Pairs16", "Families48",
        "Suffix16", "Suffix100", "Prefix16", "Prefix100", "Short16", "Short100", "Middle16", "Middle100", "Long16", "Long100")]
    public string KeySet = "Ordinary16";

    [Params("InOrder", "Shuffled")]
    public string Order = "InOrder";

    Runner runner = default!;
    byte[] payload = default!;
    int[] offsets = default!;

    [GlobalSetup]
    public void Setup()
    {
        runner = KeySet switch
        {
            "Ordinary16" => new Runner<KeySetOrdinary16>(),
            "Pairs16" => new Runner<KeySetPairs16>(),
            "Families48" => new Runner<KeySetFamilies48>(),
            "Suffix16" => new Runner<KeySetSuffix16>(),
            "Suffix100" => new Runner<KeySetSuffix100>(),
            "Prefix16" => new Runner<KeySetPrefix16>(),
            "Prefix100" => new Runner<KeySetPrefix100>(),
            "Short16" => new Runner<KeySetShort16>(),
            "Short100" => new Runner<KeySetShort100>(),
            "Middle16" => new Runner<KeySetMiddle16>(),
            "Middle100" => new Runner<KeySetMiddle100>(),
            "Long16" => new Runner<KeySetLong16>(),
            "Long100" => new Runner<KeySetLong100>(),
            _ => throw new InvalidOperationException(KeySet),
        };

        var keys = runner.Keys;
        var objectCount = KeysPerInvoke / keys.Length;
        if (objectCount * keys.Length != KeysPerInvoke)
        {
            throw new InvalidOperationException($"{KeySet}: {keys.Length} members do not divide {KeysPerInvoke}");
        }

        var inOrder = Enumerable.Range(0, keys.Length).ToArray();
        if (!EncodeObject(keys, inOrder).AsSpan().SequenceEqual(runner.SerializeInOrder()))
        {
            throw new InvalidOperationException($"{KeySet}: the hand-encoded object is not the serializer's bytes");
        }

        var rand = new Random(42);
        var stream = new MemoryStream();
        offsets = new int[objectCount + 1];
        for (int o = 0; o < objectCount; o++)
        {
            var order = inOrder;
            if (Order == "Shuffled")
            {
                order = (int[])inOrder.Clone();
                rand.Shuffle(order);
            }
            else if (Order != "InOrder")
            {
                throw new InvalidOperationException(Order);
            }
            offsets[o] = (int)stream.Length;
            stream.Write(EncodeObject(keys, order));
        }
        offsets[objectCount] = (int)stream.Length;
        payload = stream.ToArray();

        runner.Verify(payload, offsets);
    }

    [Benchmark(OperationsPerInvoke = KeysPerInvoke)]
    public object Deserialize() => runner.Run(payload, offsets);

    public static void VerifyCandidates()
    {
        var sets = typeof(MapKeySetBenchmark).GetField(nameof(KeySet))!.GetCustomAttribute<ParamsAttribute>()!.Values;
        foreach (var set in sets)
        {
            foreach (var order in new[] { "InOrder", "Shuffled" })
            {
                var benchmark = new MapKeySetBenchmark { KeySet = (string)set!, Order = order };
                benchmark.Setup();
                benchmark.Deserialize();
            }
        }
    }

    static int ValueOf(int memberIndex) => 1 + (memberIndex % 100);

    // fixmap or map 16, fixstr keys, positive fixint values
    static byte[] EncodeObject(byte[][] keys, int[] order)
    {
        var bytes = new List<byte>();
        if (keys.Length <= 15)
        {
            bytes.Add((byte)(0x80 | keys.Length));
        }
        else
        {
            bytes.Add(0xde);
            bytes.Add((byte)(keys.Length >> 8));
            bytes.Add((byte)keys.Length);
        }
        foreach (var index in order)
        {
            var key = keys[index];
            if (key.Length > 31)
            {
                throw new InvalidOperationException("fixstr keys only");
            }
            bytes.Add((byte)(0xa0 | key.Length));
            bytes.AddRange(key);
            bytes.Add((byte)ValueOf(index));
        }
        return [.. bytes];
    }

    abstract class Runner
    {
        public abstract byte[][] Keys { get; }

        public abstract byte[] SerializeInOrder();

        public abstract object Run(byte[] payload, int[] offsets);

        public abstract void Verify(byte[] payload, int[] offsets);
    }

    sealed class Runner<T> : Runner
        where T : class, new()
    {
        // declaration order: the models name their members M000, M001, ...
        static readonly PropertyInfo[] Members = [.. typeof(T).GetProperties().OrderBy(static p => p.Name, StringComparer.Ordinal)];

        public override byte[][] Keys { get; } = [.. Members.Select(static p => Encoding.UTF8.GetBytes(p.GetCustomAttribute<KeyAttribute>()!.StringKey!))];

        public override byte[] SerializeInOrder()
        {
            var value = new T();
            for (int i = 0; i < Members.Length; i++)
            {
                Members[i].SetValue(value, ValueOf(i));
            }
            return MessagePackSerializer.Serialize(value);
        }

        public override object Run(byte[] payload, int[] offsets)
        {
            T last = default!;
            for (int o = 0; o < offsets.Length - 1; o++)
            {
                last = MessagePackSerializer.Deserialize<T>(payload.AsSpan(offsets[o], offsets[o + 1] - offsets[o]));
            }
            return last;
        }

        public override void Verify(byte[] payload, int[] offsets)
        {
            for (int o = 0; o < offsets.Length - 1; o++)
            {
                var value = MessagePackSerializer.Deserialize<T>(payload.AsSpan(offsets[o], offsets[o + 1] - offsets[o]));
                for (int i = 0; i < Members.Length; i++)
                {
                    if ((int)Members[i].GetValue(value)! != ValueOf(i))
                    {
                        throw new InvalidOperationException($"{typeof(T).Name}: object {o}, member {Members[i].Name} did not read back");
                    }
                }
            }
        }
    }
}
