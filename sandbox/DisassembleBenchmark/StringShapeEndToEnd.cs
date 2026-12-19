using System.Diagnostics;
using System.Text;
using MessagePack;

// The shapes of an outside string suite (16 strings as a string[], MessagePackSerializer.Serialize to a new byte[] and
// Deserialize<string[]> from it), on both sides of every place where the str header guessed from the char count
// differs from the one the UTF-8 byte count needs. Self-contained (public API only), so the same file measures any
// commit: --string-shapes [write|read] [--rounds=N]
//
// A row is 16 strings of one shape; the figures are ns for one string (the array's share included).
//
// MEASURED (2026-12-19; Ryzen AI 9 HX 470, .NET 11.0.0; fastest round, two runs of each build by turns).
// Three builds: 4.1.1 (master) | the string and collection changes of PRs 2365, 2371, 2372, 2373 | those and the two
// changes this file was written for.
//
// 1. WRITE, the header guessed a class too small (the rows marked MISS). The payload was moved up by Span.CopyTo, and
//    for ranges that overlap the runtime's Memmove calls the C library's memmove through a P/Invoke (seen in the JIT's
//    listing of SpanHelpers.Memmove: tail call of MemmoveNative, which sets up a P/Invoke frame). MovePayloadUp moves
//    up to 65535 bytes with vectors instead:
//      3-byte x11 (33 B)    23.3 | 24.1-25.7 | 18.6-19.2      ascii 30 + 2-byte (32 B)  16.9 | 17.8-18.0 | 14.9
//      3-byte x20 (60 B)    31.4 | 31.4-35.0 | 26.0-26.1      latin 30 (32 B)           21.8 | 22.7-25.3 | 20.7-21.2
//      3-byte x31 (93 B)    41.7 | 43.5-45.4 | 37.5-39.6      3-byte x86 (258 B)        90.4 | 88.3-97.9 | 82.9-85.0
//      3-byte x150 (450 B) 142   | 148-151   | 135-142        3-byte x255 (765 B)      228   | 234       | 225-230
//    The rows on the other side of a boundary (x10, x32, x85, x256) and ASCII did not move.
//    In one process, the string writer alone (a switch in the library, since removed; ns a string, Span.CopyTo ->
//    blocks of 32 bytes | blocks of 16): 33 B 23.4 -> 18.2 | 17.9, 60 B 26.8 -> 22.7 | 22.8, 93 B 39.2 -> 33.9 | 34.7,
//    258 B 78.8 -> 73.1 | 74.1, 450 B 129.7 -> 124.4 | 124.9, 765 B 208.7 -> 202.2 | 210.6.
//    Counting the bytes first in the lengths that can miss (Encoding.UTF8.GetByteCount, then the exact header) was
//    level with Span.CopyTo on the rows that miss (0.93-1.05) and doubled ASCII of 11 to 31 chars: not taken.
//
// 2. READ, text that is not ASCII above the 256-byte stack window, which went to GetString. The window is 1024 bytes:
//      3-byte x86 (258 B)   129 | 128-130 |  90-94       latin 240 (260 B)        172 | 173-176 | 101-104
//      3-byte x150 (450 B)  209 | 210     | 148-151      latin 300 (325 B)        208 | 199-207 | 113-119
//      3-byte x255 (765 B)  344 | 339     | 245-248      sparse/100 1000 (1010 B) 230 | 206-213 | 159-175
//      3-byte x341 (1023 B) 449 | 443-459 | 317-320      ascii 299 + 2-byte       37  | 38-40   | 40
//    Up to 256 bytes the wider window reads as the narrower one did (the two in one process: 0.99-1.02).
//    Above 1024 bytes, a buffer from ArrayPool<char> in place of GetString, the reader alone in one process:
//    3-byte text 0.72-0.77 of GetString (3000 B to 65 KB), latin 0.55-0.67, sparse/100 0.67-0.85, sparse/1000
//    0.99-1.09, and ASCII with one 2-byte char at its end 1.23-1.25 (3001 B: 160 -> 196 ns; the copy out of the buffer
//    costs more than GetString's count of text that is nearly all ASCII). Not taken: it is a trade, not a gain.
//
// The machine is a laptop and the rows that allocate most (from 3000 B up) differ by 10% between runs of one build;
// a first set of runs showed the third build behind on rows whose code it does not change, and the same rows alone,
// and a second set in the opposite order, showed them level.
public static class StringShapeEndToEnd
{
    const int Count = 16;

    static string Repeat(string unit, int times) => string.Concat(Enumerable.Repeat(unit, times));

    // every string of a row has the same length and class, with content that differs so nothing is folded
    static string[] Make(Func<int, string> make) => Enumerable.Range(0, Count).Select(make).ToArray();

    static string Ascii(int i, int length) => string.Create(length, i, static (span, seed) =>
    {
        for (int k = 0; k < span.Length; k++) span[k] = (char)('a' + ((k + seed) % 26));
    });

    static string Latin(int i, int length, int every = 12) => string.Create(length, (i, every), static (span, state) =>
    {
        for (int k = 0; k < span.Length; k++) span[k] = (k + state.i) % state.every == state.every - 1 ? 'é' : (char)('a' + ((k + state.i) % 26));
    });

    static string Kana(int i, int length) => string.Create(length, i, static (span, seed) =>
    {
        for (int k = 0; k < span.Length; k++) span[k] = (char)('あ' + ((k + seed) % 40));
    });

    public static (string Name, string[] Values)[] Shapes() =>
    [
        ("empty", Make(static _ => "")),
        ("ascii 8", Make(static i => Ascii(i, 8))),
        ("ascii 16", Make(static i => Ascii(i, 16))),
        ("ascii 31", Make(static i => Ascii(i, 31))),
        ("ascii 32", Make(static i => Ascii(i, 32))),
        ("ascii 64", Make(static i => Ascii(i, 64))),
        ("ascii 255", Make(static i => Ascii(i, 255))),
        ("ascii 256", Make(static i => Ascii(i, 256))),
        ("ascii 1024", Make(static i => Ascii(i, 1024))),
        ("ascii 14 + two 2-byte (18 B)", Make(static i => Ascii(i, 7) + "é" + Ascii(i, 7) + "ü")),
        ("ascii 30 + 2-byte (32 B) MISS", Make(static i => Ascii(i, 30) + "é")),
        ("ascii 31 + 2-byte (33 B)", Make(static i => Ascii(i, 31) + "é")),
        ("ascii 32 + 2-byte (34 B)", Make(static i => Ascii(i, 32) + "é")),
        ("3-byte x8 (24 B)", Make(static i => Kana(i, 8))),
        ("3-byte x10 (30 B)", Make(static i => Kana(i, 10))),
        ("3-byte x11 (33 B) MISS", Make(static i => Kana(i, 11))),
        ("3-byte x20 (60 B) MISS", Make(static i => Kana(i, 20))),
        ("3-byte x31 (93 B) MISS", Make(static i => Kana(i, 31))),
        ("3-byte x32 (96 B)", Make(static i => Kana(i, 32))),
        ("3-byte x42 (126 B)", Make(static i => Kana(i, 42))),
        ("3-byte x43 (129 B)", Make(static i => Kana(i, 43))),
        ("3-byte x85 (255 B)", Make(static i => Kana(i, 85))),
        ("3-byte x86 (258 B) MISS", Make(static i => Kana(i, 86))),
        ("3-byte x150 (450 B) MISS", Make(static i => Kana(i, 150))),
        ("3-byte x255 (765 B) MISS", Make(static i => Kana(i, 255))),
        ("3-byte x256 (768 B)", Make(static i => Kana(i, 256))),
        ("3-byte x341 (1023 B)", Make(static i => Kana(i, 341))),
        ("3-byte x342 (1026 B)", Make(static i => Kana(i, 342))),
        ("3-byte x1000 (3000 B)", Make(static i => Kana(i, 1000))),
        ("3-byte x21845 (65535 B)", Make(static i => Kana(i, 21845))),
        ("3-byte x21846 (65538 B) MISS", Make(static i => Kana(i, 21846))),
        // mostly ASCII with a 2-byte char in every twelve: text in a Latin script with accents
        ("latin 24 (26 B)", Make(static i => Latin(i, 24))),
        ("latin 30 (32 B) MISS", Make(static i => Latin(i, 30))),
        ("latin 120 (130 B)", Make(static i => Latin(i, 120))),
        ("latin 240 (260 B) MISS", Make(static i => Latin(i, 240))),
        ("latin 300 (325 B)", Make(static i => Latin(i, 300))),
        ("latin 1000 (1083 B)", Make(static i => Latin(i, 1000))),
        ("latin 3000 (3250 B)", Make(static i => Latin(i, 3000))),
        ("latin 20000 (21666 B)", Make(static i => Latin(i, 20000))),
        ("latin 62000 (67166 B) MISS", Make(static i => Latin(i, 62000))),
        // sparse: a 2-byte char in every hundred or thousand
        ("sparse/100 600", Make(static i => Latin(i, 600, 100))),
        ("sparse/100 1000", Make(static i => Latin(i, 1000, 100))),
        ("sparse/100 3000", Make(static i => Latin(i, 3000, 100))),
        ("sparse/100 20000", Make(static i => Latin(i, 20000, 100))),
        ("sparse/1000 3000", Make(static i => Latin(i, 3000, 1000))),
        ("sparse/1000 20000", Make(static i => Latin(i, 20000, 1000))),
        // one char that is not ASCII, at the end of a long text
        ("ascii 299 + 2-byte (301 B)", Make(static i => Ascii(i, 299) + "é")),
        ("ascii 2999 + 2-byte (3001 B)", Make(static i => Ascii(i, 2999) + "é")),
    ];

    public static void Run(string[] args)
    {
        int rounds = 31;
        if (args.FirstOrDefault(static a => a.StartsWith("--rounds=", StringComparison.Ordinal)) is { } r)
        {
            rounds = int.Parse(r.Substring("--rounds=".Length));
        }
        bool write = !args.Contains("read");
        bool read = !args.Contains("write");
        var filter = args.FirstOrDefault(static a => a.StartsWith("--only=", StringComparison.Ordinal))?.Substring("--only=".Length);

        var shapes = Shapes().Where(s => filter == null || s.Name.Contains(filter, StringComparison.Ordinal)).ToArray();
        var rows = new List<(string Name, Action Run, int Calls)>();
        foreach (var (name, values) in shapes)
        {
            var bytes = MessagePackSerializer.Serialize(values);
            // the bytes are what the UTF-8 encoder gives, and they read back
            var expected = Expected(values);
            if (!bytes.AsSpan().SequenceEqual(expected)) throw new InvalidOperationException($"bytes differ: {name}");
            if (!MessagePackSerializer.Deserialize<string[]>(bytes)!.SequenceEqual(values)) throw new InvalidOperationException($"round trip: {name}");

            int size = Math.Max(1, values.Sum(static v => v.Length));
            int calls = Math.Clamp(4_000_000 / (size + 200), 40, 20_000);
            if (write) rows.Add(("write " + name, () => MessagePackSerializer.Serialize(values), calls));
            if (read) rows.Add(("read  " + name, () => MessagePackSerializer.Deserialize<string[]>(bytes), calls));
        }

        // to Tier 1 first
        for (int round = 0; round < 6; round++)
        {
            foreach (var row in rows)
            {
                for (int i = 0; i < Math.Max(row.Calls, 2000); i++) row.Run();
            }
            Thread.Sleep(300);
        }

        var times = new double[rows.Count][];
        for (int i = 0; i < times.Length; i++) times[i] = new double[rounds];
        for (int round = 0; round < rounds; round++)
        {
            for (int at = 0; at < rows.Count; at++)
            {
                var (_, run, calls) = rows[at];
                var start = Stopwatch.GetTimestamp();
                for (int i = 0; i < calls; i++) run();
                times[at][round] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / calls / Count;
            }
        }

        Console.WriteLine($"{rounds} rounds, ns for one string of {Count}: fastest round | middle half's mean");
        for (int at = 0; at < rows.Count; at++)
        {
            Array.Sort(times[at]);
            var middle = times[at].Skip(rounds / 4).Take(rounds - 2 * (rounds / 4)).Average();
            Console.WriteLine($"  {rows[at].Name,-40} {times[at][0],9:F2} | {middle,9:F2}");
        }
    }

    static byte[] Expected(string[] values)
    {
        var stream = new MemoryStream();
        // array16: Count is 16, one more than a fixarray holds
        stream.WriteByte(0xdc);
        stream.WriteByte((byte)(values.Length >> 8));
        stream.WriteByte((byte)values.Length);
        foreach (var value in values)
        {
            var utf8 = Encoding.UTF8.GetBytes(value);
            if (utf8.Length <= 31)
            {
                stream.WriteByte((byte)(0xa0 | utf8.Length));
            }
            else if (utf8.Length <= 255)
            {
                stream.WriteByte(0xd9);
                stream.WriteByte((byte)utf8.Length);
            }
            else if (utf8.Length <= 65535)
            {
                stream.WriteByte(0xda);
                stream.WriteByte((byte)(utf8.Length >> 8));
                stream.WriteByte((byte)utf8.Length);
            }
            else
            {
                stream.WriteByte(0xdb);
                stream.WriteByte((byte)(utf8.Length >> 24));
                stream.WriteByte((byte)(utf8.Length >> 16));
                stream.WriteByte((byte)(utf8.Length >> 8));
                stream.WriteByte((byte)utf8.Length);
            }
            stream.Write(utf8);
        }
        return stream.ToArray();
    }
}
