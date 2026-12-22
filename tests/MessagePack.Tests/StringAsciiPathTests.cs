using System.Text;

namespace MessagePack.Tests;

// The ASCII route and the short-payload stack window of TryReadString return what the UTF-8 decoder returns, at every
// length around the 16-byte vector and the 1024-byte window, with a non-ASCII or malformed byte at every position, and
// whatever follows the payload in the window.
public class StringAsciiPathTests
{
    [Fact]
    public void EveryLength_EveryPosition_EveryTail()
    {
        byte[][] intruders = [[0xE3, 0x81, 0x82], [0xC3, 0xA9], [0xF0, 0x9F, 0x98, 0x80], [0x80], [0xFF], [0xC3], [0xE3, 0x81]];
        int[] tails = [0, 1, 7, 15, 16, 17, 40];
        byte[] tailBytes = [0x00, 0x41, 0xFF, 0x80];
        int cases = 0;
        for (int length = 0; length <= 70; length++)
        {
            var ascii = new byte[length];
            for (int i = 0; i < length; i++) ascii[i] = (byte)(0x20 + (i * 7) % 95);
            cases += Check(ascii, tails, tailBytes);

            foreach (var intruder in intruders)
            {
                for (int at = 0; at + intruder.Length <= length; at++)
                {
                    var payload = (byte[])ascii.Clone();
                    intruder.CopyTo(payload, at);
                    cases += Check(payload, tails, tailBytes);
                }
            }
        }
        Assert.True(cases > 100_000, cases.ToString());
    }

    // around the 1024-byte window (and 256 bytes, where it ended at first): one multi-byte or malformed sequence at
    // the start, the middle and the end
    [Fact]
    public void AroundTheWindow()
    {
        byte[][] intruders = [[0xE3, 0x81, 0x82], [0xF0, 0x9F, 0x98, 0x80], [0xFF], [0xE3, 0x81]];
        int[] tails = [0, 16];
        byte[] tailBytes = [0x00, 0xFF];
        foreach (int length in Enumerable.Range(240, 31).Concat(Enumerable.Range(1008, 33)))
        {
            var ascii = new byte[length];
            for (int i = 0; i < length; i++) ascii[i] = (byte)(0x20 + (i * 7) % 95);
            Check(ascii, tails, tailBytes);
            foreach (var intruder in intruders)
            {
                foreach (int at in new[] { 0, length / 2, length - intruder.Length })
                {
                    var payload = (byte[])ascii.Clone();
                    intruder.CopyTo(payload, at);
                    Check(payload, tails, tailBytes);
                }
            }

            var kana = new byte[length]; // all 3-byte sequences, the last one truncated when length is not a multiple of 3
            for (int i = 0; i < length; i++) kana[i] = (i % 3) switch { 0 => 0xE3, 1 => 0x81, _ => 0x82 };
            Check(kana, tails, tailBytes);
        }
    }

    // a payload made only of malformed bytes decodes to one U+FFFD per byte: as many chars as the window has bytes
    [Fact]
    public void EveryByteMalformed_FillsTheWindow()
    {
        byte[] malformed = [0x80, 0xBF, 0xC0, 0xC1, 0xF5, 0xFF];
        int[] tails = [0, 16];
        byte[] tailBytes = [0x00];
        foreach (int length in Enumerable.Range(1, 40).Concat(Enumerable.Range(250, 14)).Concat(Enumerable.Range(1018, 14)))
        {
            foreach (var b in malformed)
            {
                var payload = new byte[length];
                payload.AsSpan().Fill(b);
                Check(payload, tails, tailBytes);
            }

            var emoji = new byte[length]; // 4-byte sequences, the last one truncated when length is not a multiple of 4
            for (int i = 0; i < length; i++) emoji[i] = (i % 4) switch { 0 => 0xF0, 1 => 0x9F, 2 => 0x98, _ => 0x80 };
            Check(emoji, tails, tailBytes);
        }
    }

    static int Check(byte[] payload, int[] tails, byte[] tailBytes)
    {
        var expected = Encoding.UTF8.GetString(payload);
        int headerSize = payload.Length <= 31 ? 1 : payload.Length <= 255 ? 2 : 3;
        int cases = 0;
        foreach (var tail in tails)
        {
            foreach (var tailByte in tailBytes)
            {
                var source = new byte[headerSize + payload.Length + tail];
                if (headerSize == 1) source[0] = (byte)(0xA0 | payload.Length);
                else if (headerSize == 2) { source[0] = 0xD9; source[1] = (byte)payload.Length; }
                else { source[0] = 0xDA; source[1] = (byte)(payload.Length >> 8); source[2] = (byte)payload.Length; }
                payload.CopyTo(source, headerSize);
                source.AsSpan(headerSize + payload.Length).Fill(tailByte);

                var r = MessagePackPrimitives.TryReadString(source, out var value, out var tokenSize);
                Assert.Equal(DecodeResult.Success, r);
                Assert.Equal(headerSize + payload.Length, tokenSize);
                Assert.Equal(expected, value);
                cases++;
                if (tail == 0) break; // no tail: the fill byte makes no difference
            }
        }
        return cases;
    }
}
