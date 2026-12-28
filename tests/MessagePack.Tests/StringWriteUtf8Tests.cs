using System.Text;

namespace MessagePack.Tests;

// The string writer narrows the ASCII in front of a string itself, sixteen chars at a time
// (MessagePackPrimitives.WriteString.cs), and leaves what follows the first char that is not ASCII to the transcoder.
// Whatever the text, the str written is the UTF-8 encoder's (U+FFFD for half a surrogate pair), and nothing is stored
// outside the bytes GetMaxStringByteCount reserves: the destination here is exactly that many bytes inside a larger
// array whose other bytes must stay as they were.
//
// The header is guessed from the count of chars, and where the count of bytes needs the next larger one the payload is
// moved up to make room for it (MovePayloadUp): the tests of the header classes write every count of bytes such a
// payload can have.
public class StringWriteUtf8Tests
{
    const byte Guard = 0xEE;
    const int Margin = 64;

    [Fact]
    public void EmptyString_WritesOnlyTheFixStrHeader()
    {
        // Exercise both the exact-size fallback and the fast path, checking even the unused reservation.
        int reserved = MessagePackPrimitives.GetMaxStringByteCount(string.Empty);
        var memory = new byte[reserved + 2];
        for (int capacity = 0; capacity <= reserved; capacity++)
        {
            Array.Fill(memory, Guard);
            bool success = MessagePackPrimitives.TryWriteString(memory.AsSpan(1, capacity), string.Empty, out int written);
            Assert.Equal(capacity > 0, success);
            Assert.Equal(capacity > 0 ? 1 : 0, written);
            Assert.Equal(Guard, memory[0]);
            Assert.Equal(capacity > 0 ? (byte)0xa0 : Guard, memory[1]);
            Assert.True(memory.AsSpan(2).IndexOfAnyExcept(Guard) < 0);
        }
    }

    [Fact]
    public void EveryLength_EveryShape()
    {
        (string Name, Func<int, char> At)[] shapes =
        [
            ("ascii", static i => (char)('a' + i % 26)),
            ("two bytes", static i => (char)(0x0410 + i % 32)),
            ("three bytes", static i => (char)(0x3042 + i % 80)),
            ("one, two, three by turns", static i => (i % 3) switch { 0 => 'x', 1 => 'é', _ => 'あ' }),
            ("one hiragana in four", static i => (i & 3) == 3 ? 'あ' : 'x'),
            ("one ascii in five", static i => i % 5 == 4 ? 'x' : 'あ'),
            ("the widest two-byte and the narrowest three-byte", static i => (i & 1) == 0 ? '߿' : 'ࠀ'),
            ("the edges of the surrogates", static i => (i & 1) == 0 ? '퟿' : ''),
            ("the last char", static i => i % 7 == 0 ? '￿' : '\u007f'),
            // prose: ASCII with a char here and there, and ASCII and other text by turns
            ("a dash in fifty", static i => i % 50 == 10 ? '—' : 'x'),
            ("runs of 8", static i => (i / 8) % 2 == 0 ? 'x' : 'あ'),
            ("runs of 11", static i => (i / 11) % 2 == 0 ? 'あ' : 'x'),
            ("runs of 37", static i => (i / 37) % 3 == 1 ? 'あ' : 'x'),
        ];
        int cases = 0;
        foreach (int length in Lengths())
        {
            foreach (var (name, at) in shapes)
            {
                var chars = new char[length];
                for (int i = 0; i < length; i++) chars[i] = at(i);
                Check(new string(chars), $"{name}, {length} chars");
                cases++;
            }
        }
        Assert.True(cases > 1000, cases.ToString());

        static IEnumerable<int> Lengths()
        {
            for (int length = 0; length <= 200; length++) yield return length; // up to 64 the head is narrowed in place, from 65 on by Ascii.FromUtf16
            foreach (int length in new[] { 254, 255, 256, 257, 1000, 21845, 21846, 21847, 65535, 65536 }) yield return length;
        }
    }

    // one char or pair of another kind at every position of text of one kind: the head ends at every place of every
    // sixteen chars, the last sixteen (which overlap the ones before) included
    [Fact]
    public void AnIntruderAtEveryPosition()
    {
        char[] bases = ['a', 'é', 'あ'];
        string[] intruders = ["x", "é", "あ", "😀", "\ud83d", "\ude00", "\ude00\ud83d", "\0", "\u007f", "\u0080", "߿", "ࠀ", "￿"];
        int cases = 0;
        // every length up to 45, and those around multiples of sixteen and the 64 chars where the narrowing changes hands
        foreach (int length in Enumerable.Range(1, 45).Concat([58, 62, 63, 64, 65, 66, 71, 72, 73, 79, 80, 81, 82, 95, 96, 97, 111, 112, 113, 127, 128, 129, 130]))
        {
            foreach (char fill in bases)
            {
                foreach (string intruder in intruders)
                {
                    for (int at = 0; at + intruder.Length <= length; at++)
                    {
                        var chars = new char[length];
                        Array.Fill(chars, fill);
                        intruder.CopyTo(0, chars, at, intruder.Length);
                        Check(new string(chars), $"'{fill}' x {length} with U+{(int)intruder[0]:X4} at {at}");
                        cases++;
                    }
                }
            }
        }
        Assert.True(cases > 100_000, cases.ToString());
    }

    // two intruders, in text that is not ASCII (all of it the transcoder's, halves of pairs included) and in ASCII
    // (the first ends the head, the second lies in what the transcoder has)
    [Fact]
    public void TwoIntruders()
    {
        string[] intruders = ["😀", "\ud83d", "\ude00", "x", "é"];
        int[] lengths = [10, 13, 16, 19, 22, 25, 28, 31, 34, 37, 40, 64, 67, 80, 83, 96, 99];
        foreach (var (fill, length) in from fill in new[] { 'あ', 'a' } from length in lengths select (fill, length))
        {
            foreach (string first in intruders)
            {
                foreach (string second in intruders)
                {
                    for (int a = 0; a + first.Length <= length; a += 1)
                    {
                        for (int b = a + first.Length; b + second.Length <= length; b += 3)
                        {
                            var chars = new char[length];
                            Array.Fill(chars, fill);
                            first.CopyTo(0, chars, a, first.Length);
                            second.CopyTo(0, chars, b, second.Length);
                            Check(new string(chars), $"'{fill}' x {length}, U+{(int)first[0]:X4} at {a}, U+{(int)second[0]:X4} at {b}");
                        }
                    }
                }
            }
        }
    }

    // Text of 11 to 31 chars, whose header is guessed a fixstr, with every count of bytes from the char count to three
    // times it: from 32 bytes on it is a str8 and the payload is moved up by one byte. Every byte of the payload is
    // told from its neighbours (the ASCII runs through the alphabet), so a block that lands in the wrong place shows.
    [Fact]
    public void FixStrGuess_EveryByteCount()
    {
        int moved = MovedPayloads(11, 31, out var byteCounts);
        Assert.True(moved > 1000, moved.ToString());
        Assert.Equal(Enumerable.Range(32, 93 - 32 + 1), byteCounts.Where(static n => n > 31));
    }

    // The same for 86 to 255 chars, guessed a str8: from 256 bytes on it is a str16.
    [Fact]
    public void Str8Guess_EveryByteCount()
    {
        int moved = MovedPayloads(86, 255, out var byteCounts);
        Assert.True(moved > 10_000, moved.ToString());
        Assert.Equal(Enumerable.Range(256, 765 - 256 + 1), byteCounts.Where(static n => n > 255));
    }

    // 21846 to 65535 chars, guessed a str16: from 65536 bytes on it is a str32, and the payload is moved up by two.
    [Fact]
    public void Str16Guess_AroundTheBoundary()
    {
        foreach (int length in new[] { 21846, 21847, 30000, 65535 })
        {
            foreach (int wide in new[] { 0, 1, (65536 - length + 1) / 2 - 1, (65536 - length + 1) / 2, (65536 - length + 1) / 2 + 1, length - 1, length })
            {
                if ((uint)wide <= (uint)length)
                {
                    Check(Text(length, wide, two: 0, placement: wide % 3), $"{length} chars, {wide} of three bytes");
                    if (wide < length)
                    {
                        Check(Text(length, wide, two: 1, placement: wide % 3), $"{length} chars, {wide} of three bytes and one of two");
                    }
                }
            }
        }
    }

    // every text of minimum to maximum chars made of ASCII, any number of 3-byte chars and none or one 2-byte char
    static int MovedPayloads(int minimum, int maximum, out SortedSet<int> byteCounts)
    {
        byteCounts = [];
        int limit = minimum <= 31 ? 31 : 255;
        int moved = 0;
        for (int length = minimum; length <= maximum; length++)
        {
            for (int wide = 0; wide <= length; wide++)
            {
                for (int two = 0; two <= 1 && wide + two <= length; two++)
                {
                    // the short texts with the wide chars in every place, the long ones in one of the three by turns
                    for (int placement = 0; placement < 3; placement++)
                    {
                        if (maximum > 31 && placement != (length + wide) % 3)
                        {
                            continue;
                        }
                        var text = Text(length, wide, two, placement);
                        Check(text, $"{length} chars, {wide} of three bytes, {two} of two, placement {placement}", roundTrip: maximum <= 31);
                        int byteCount = length + 2 * wide + two;
                        byteCounts.Add(byteCount);
                        if (byteCount > limit) moved++;
                    }
                }
            }
        }
        return moved;
    }

    // length chars: wide of three bytes (in front, behind, or spread through the text), two of two bytes, the rest ASCII
    static string Text(int length, int wide, int two, int placement)
    {
        var chars = new char[length];
        for (int i = 0; i < length; i++) chars[i] = (char)('!' + i % 94);
        switch (placement)
        {
            case 0:
                for (int i = 0; i < wide; i++) chars[i] = (char)(0x3042 + i % 80);
                for (int i = 0; i < two; i++) chars[length - 1 - i] = (char)(0x0410 + i % 32);
                break;
            case 1:
                for (int i = 0; i < wide; i++) chars[length - 1 - i] = (char)(0x3042 + i % 80);
                for (int i = 0; i < two; i++) chars[i] = (char)(0x0410 + i % 32);
                break;
            default:
                // spread: the wide chars at even steps from the front, the 2-byte one in the first place left
                int placed = 0;
                for (int i = 0; i < length && placed < wide; i++)
                {
                    if ((long)(i + 1) * wide / length > placed)
                    {
                        chars[i] = (char)(0x3042 + i % 80);
                        placed++;
                    }
                }
                for (int i = 0, left = two; i < length && left > 0; i++)
                {
                    if (chars[i] < 0x80)
                    {
                        chars[i] = (char)(0x0410 + i % 32);
                        left--;
                    }
                }
                break;
        }
        return new string(chars);
    }

    [Fact]
    public void RandomText()
    {
        var random = new Random(20261216);
        for (int n = 0; n < 20_000; n++)
        {
            var chars = new char[random.Next(0, n % 4 == 0 ? 400 : 120)]; // one in four longer than the 64 chars narrowed in place
            int mode = random.Next(4);
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = (mode == 0 ? random.Next(6) : random.Next(3)) switch
                {
                    0 => (char)random.Next(0x20, 0x7f),
                    1 => (char)random.Next(0x80, 0x800),
                    2 => (char)random.Next(0x800, 0xd800),
                    3 => (char)random.Next(0xd800, 0xdc00),
                    4 => (char)random.Next(0xdc00, 0xe000),
                    _ => (char)random.Next(0xe000, 0x10000),
                };
            }
            Check(new string(chars), $"random text {n}");
        }
    }

    static void Check(string value, string label, bool roundTrip = true)
    {
        var utf8 = Encoding.UTF8.GetBytes(value); // replaces half a pair by U+FFFD, as the writer does
        var expected = new byte[5 + utf8.Length];
        int header = MessagePackPrimitives.UnsafeWriteStringHeader(ref expected[0], utf8.Length);
        utf8.CopyTo(expected, header);
        expected = expected.AsSpan(0, header + utf8.Length).ToArray();

        int reserved = MessagePackPrimitives.GetMaxStringByteCount(value);
        var memory = new byte[Margin + reserved + Margin];
        Array.Fill(memory, Guard);
        Assert.True(MessagePackPrimitives.TryWriteString(memory.AsSpan(Margin, reserved), value, out int written), label);
        Assert.True(memory.AsSpan(Margin, written).SequenceEqual(expected), $"{label}: the bytes differ from the UTF-8 encoder's");
        Assert.True(memory.AsSpan(0, Margin).IndexOfAnyExcept(Guard) < 0, $"{label}: a byte in front of the destination was written");
        Assert.True(memory.AsSpan(Margin + reserved).IndexOfAnyExcept(Guard) < 0, $"{label}: a byte behind the reserved {reserved} was written");
        if (!roundTrip)
        {
            return;
        }

        // the serializer's own route (the buffer's WriteString), and back
        var message = MessagePackSerializer.Serialize(value);
        Assert.True(message.AsSpan().SequenceEqual(expected), $"{label}: Serialize differs");
        Assert.Equal(Encoding.UTF8.GetString(utf8), MessagePackSerializer.Deserialize<string>(message));
    }
}
