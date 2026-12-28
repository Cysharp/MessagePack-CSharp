extern alias V3;
using BenchmarkDotNet.Attributes;

// Where the time of writing the AnswerBenchmark graph goes, V4 against LsMsgPack with the bytes of V4 (round 12
// of AnswerBenchmark: LsMsgPack writes that graph in 0.81x to 0.92x of V4's time). Two cuts:
//
// - AnswerWriteSplitBenchmark: the graph whole, without its strings (every string member and the tags null) and
//   without its numbers (every nullable value member null). A null member is one nil byte in both libraries.
// - StringLengthWriteBenchmark: an object of eight string members of one length, for the lengths of the graph
//   (its 25 strings: 2 to 12 chars 11 times, 35 to 62 chars 8 times, 101 to 181 chars 4 times, 437 once).
//
// Setup asserts that both libraries write the same bytes for every shape.
//
// MEASURED (Ryzen AI 9 HX 470, .NET 11.0.0, ShortRun x 6 iterations, --no-disasm; 2026-12-28; LsMsgPack
// 2026.12.25.1; two runs of the split, two to four runs per length; ns/op, V4 / LsMsgPack):
//   Split:   NoStrings 217 / 219 | NoNumbers 342 / 324 | Whole 413, 388 / 380, 399
//   Length:  0: 35 / 33 | 4: 51 / 38 | 6: 55 / 38 | 7: 57 / 39 | 8: 37 / 39 | 12: 38 / 44 | 40: 59 / 57
//            | 60: 62 / 63 | 70: 85 / 69 | 100: 92 / 81 | 110: 112 / 84 | 180: 140 / 115 | 440: 205 / 175
// The numbers, the nested objects and the collections cost the same in both; the difference is in the text, and
// V4 has three steps there, each of which LsMsgPack does not have:
// - under 8 chars V4 calls the transcoder (WriteUtf8 narrows in place from 8 chars on): 7 -> 8 chars takes
//   20 ns off the eight strings, 2.5 ns a string. The graph has six such strings.
// - above 64 chars V4 calls Ascii.FromUtf16 (NarrowLongAsciiHead): 60 -> 70 chars adds 23 ns where LsMsgPack
//   adds 7, 2 ns a string, less as the string grows (1.4 ns at 100). The graph has five such strings.
// - 100 -> 110 chars adds 19 ns where LsMsgPack adds 3: the eighth string asks for 3 * 110 + 5 bytes, more than
//   is left of the 1024 bytes on the stack, so the buffer rents from the ArrayPool, once a call. The graph does
//   that on every call (1658 B, and its body of 437 chars alone asks for 1316).
// For the graph that is about 14 + 10 + 18 ns of the 40 to 60 ns AnswerBenchmark measured between the two.
// The 440 rows varied by 20 ns between runs.
//
// MEASURED after UnsafeWriteString got its own way for fewer than 8 ASCII chars (same machine and day; this tree
// and one without the change by turns, three runs, four for 8 to 24 chars; V4 before -> after, ns/op):
//   Length:  0: 35 -> 19 | 4: 52 -> 28 | 7: 59 -> 28 | 8: 37.7 -> 38.1 | 12: 38.9 -> 39.0 | 16: 38.2 -> 39.1
//            | 24: 45.2 -> 45.5 | 40: 59 -> 59 | 60: 64 -> 63 | 100: 94 -> 92
// The first of the three steps is gone, and under 8 chars V4 is now ahead of LsMsgPack (38 to 40 ns): the JIT
// inlines the short way into the generated formatter, so such a string is written without a call. From 8 chars
// on a string costs 0.1 ns more at most. AnswerBenchmark.SerializeV4: 403 and 405 ns in the two quiet runs of
// three, where LsMsgPack measured 398 to 408; the third run was disturbed (518 +- 364).
// The inlined code is paid in size: Tier1 code of the generated Serialize, the graph of AnswerBenchmark, bytes:
// Comment 2678 -> 3435, ShallowUser 2054 -> 2560 (three string members each), Answer 7077 -> 7117 (its strings
// are long, so the profile keeps the short way out of line there), StringFormatter 151 -> 408.
[GroupBenchmarksBy(BenchmarkDotNet.Configs.BenchmarkLogicalGroupRule.ByParams)]
public class AnswerWriteSplitBenchmark
{
    Answer answer = default!;
    readonly LsMsgPack.LsMsgPackSerializer ls = new(LsMsgPackOptionsForV4Bytes.Arrays());

    [Params("Whole", "NoStrings", "NoNumbers")]
    public string Shape = "Whole";

    [GlobalSetup]
    public void Setup()
    {
        answer = AnswerBenchmark.CreateAnswer();
        if (Shape == "NoStrings")
        {
            answer.body = answer.body_markdown = answer.title = answer.link = answer.share_link = null;
            answer.tags = null;
            foreach (var comment in answer.comments!)
            {
                comment.body = comment.body_markdown = comment.link = null;
            }

            foreach (var user in Users(answer))
            {
                user.display_name = user.profile_image = user.link = null;
            }
        }
        else if (Shape == "NoNumbers")
        {
            answer.question_id = answer.answer_id = answer.score = answer.up_vote_count = answer.down_vote_count = answer.comment_count = null;
            answer.locked_date = answer.creation_date = answer.last_edit_date = answer.last_activity_date = answer.community_owned_date = null;
            answer.is_accepted = answer.upvoted = answer.downvoted = answer.accepted = null;
            foreach (var comment in answer.comments!)
            {
                comment.comment_id = comment.post_id = comment.score = null;
                comment.creation_date = null;
                comment.post_type = null;
                comment.edited = comment.upvoted = null;
            }

            foreach (var user in Users(answer))
            {
                user.user_id = user.reputation = user.accept_rate = null;
                user.user_type = null;
                user.badge_counts!.gold = user.badge_counts.silver = user.badge_counts.bronze = null;
            }
        }

        if (!V4().AsSpan().SequenceEqual(LsMsgPack())) throw new InvalidOperationException($"verify failed: {Shape}: LsMsgPack bytes != V4 bytes");
    }

    static IEnumerable<ShallowUser> Users(Answer answer)
    {
        yield return answer.owner!;
        yield return answer.last_editor!;
        foreach (var comment in answer.comments!)
        {
            yield return comment.owner!;
            if (comment.reply_to_user is { } replyTo) yield return replyTo;
        }
    }

    [Benchmark(Baseline = true)]
    public byte[] V4() => MessagePack.MessagePackSerializer.Serialize(answer);

    [Benchmark]
    public byte[] LsMsgPack() => ls.Serialize(answer);
}

[GroupBenchmarksBy(BenchmarkDotNet.Configs.BenchmarkLogicalGroupRule.ByParams)]
public class StringLengthWriteBenchmark
{
    EightStrings value = default!;
    readonly LsMsgPack.LsMsgPackSerializer ls = new(LsMsgPackOptionsForV4Bytes.Arrays());

    // 0: the cost of the call and the object without any text
    [Params(0, 4, 7, 8, 12, 40, 60, 70, 100, 110, 180, 440)]
    public int Length;

    [GlobalSetup]
    public void Setup()
    {
        // eight different instances of plain ASCII prose, as the bodies and links of the graph are
        const string Prose = "Strings are immutable in C#. When you use the += operator on a string inside a loop, a new string instance is allocated. ";
        string Text(int seed)
        {
            var chars = new char[Length];
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = Prose[(i + seed * 7) % Prose.Length];
            }

            return new string(chars);
        }

        value = new EightStrings { s0 = Text(0), s1 = Text(1), s2 = Text(2), s3 = Text(3), s4 = Text(4), s5 = Text(5), s6 = Text(6), s7 = Text(7) };
        if (!V4().AsSpan().SequenceEqual(LsMsgPack())) throw new InvalidOperationException($"verify failed: length {Length}: LsMsgPack bytes != V4 bytes");
    }

    [Benchmark(Baseline = true)]
    public byte[] V4() => MessagePack.MessagePackSerializer.Serialize(value);

    [Benchmark]
    public byte[] LsMsgPack() => ls.Serialize(value);
}

static class LsMsgPackOptionsForV4Bytes
{
    // the setup of AnswerBenchmark's first LsMsgPack row
    public static LsMsgPack.LsMsgPackOptions Arrays()
    {
        var options = global::LsMsgPack.LsMsgPackPresets.MessagePackCSharp();
        options.ObjectLayout = global::LsMsgPack.ObjectLayout.Array;
        options.PropertyOrder = global::LsMsgPack.PropertyOrder.Declaration;
        return options;
    }
}

[V3::MessagePack.MessagePackObject]
public partial class EightStrings
{
    [V3::MessagePack.Key(0)]
    public string? s0 { get; set; }
    [V3::MessagePack.Key(1)]
    public string? s1 { get; set; }
    [V3::MessagePack.Key(2)]
    public string? s2 { get; set; }
    [V3::MessagePack.Key(3)]
    public string? s3 { get; set; }
    [V3::MessagePack.Key(4)]
    public string? s4 { get; set; }
    [V3::MessagePack.Key(5)]
    public string? s5 { get; set; }
    [V3::MessagePack.Key(6)]
    public string? s6 { get; set; }
    [V3::MessagePack.Key(7)]
    public string? s7 { get; set; }
}
