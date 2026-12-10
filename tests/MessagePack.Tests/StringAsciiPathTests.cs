using System.Text;

namespace MessagePack.Tests;

// The ASCII route of TryReadString returns what the UTF-8 decoder returns, at every length around the 16-byte vector,
// with a non-ASCII or malformed byte at every position, and whatever follows the payload in the window.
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

    static int Check(byte[] payload, int[] tails, byte[] tailBytes)
    {
        var expected = Encoding.UTF8.GetString(payload);
        int headerSize = payload.Length <= 31 ? 1 : 2;
        int cases = 0;
        foreach (var tail in tails)
        {
            foreach (var tailByte in tailBytes)
            {
                var source = new byte[headerSize + payload.Length + tail];
                if (headerSize == 1) source[0] = (byte)(0xA0 | payload.Length);
                else { source[0] = 0xD9; source[1] = (byte)payload.Length; }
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
