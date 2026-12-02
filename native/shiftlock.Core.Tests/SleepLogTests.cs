using System.Text.Json.Nodes;

namespace Shiftlock.Core.Tests;

/// <summary>
/// 睡眠の記録（本人が記録した「ねる」「おきた」）の読み方と組み方が，Python 版（sleeplog.sleep_marks・sleep_sessions）と
/// 同じ結果になること（docs/test-vectors/sleep.json の marks）．
/// </summary>
public sealed class SleepLogTests
{
    public static IEnumerable<object[]> MarkCases => Vectors.Cases("sleep.json", "marks");

    internal static (DateTime T, string Kind)[] MarksOf(JsonNode? list) =>
        [.. list!.AsArray().Select(m => (Vectors.Time(m![0]), m[1]!.GetValue<string>()))];

    private static DateTime? TimeOrNull(JsonNode? node) => node is null ? null : Vectors.Time(node);

    [Theory]
    [MemberData(nameof(MarkCases))]
    public void Marks_MatchPython(VectorCase c)
    {
        using var folder = Vectors.Materialize(c.Files);
        var cfg = ShiftConfig.Load(folder.ShiftsJson);

        var marks = SleepLog.Marks(cfg, new Store(folder.Dir));

        Assert.Equal(MarksOf(c.Expect["marks"]), marks);
        var expected = c.Expect["sessions"]!.AsArray()
            .Select(s => new SleepSession(TimeOrNull(s!["neru"]), TimeOrNull(s["okita"])));
        Assert.Equal(expected, SleepLog.Sessions(marks));
    }

    [Fact]
    public void Marks_DoNotWriteAnything()
    {
        using var folder = Vectors.Materialize(new JsonObject
        {
            ["shifts.json"] = new JsonObject { ["lang"] = "ja" },
            ["events.log"] = "2026-12-05T23:00\t-\tneru\tfree-day\n",
        });
        var before = Directory.GetFiles(folder.Dir).Order().ToArray();

        SleepLog.Marks(ShiftConfig.Load(folder.ShiftsJson), new Store(folder.Dir));

        Assert.Equal(before, Directory.GetFiles(folder.Dir).Order().ToArray());
        Assert.Equal("2026-12-05T23:00\t-\tneru\tfree-day\n", File.ReadAllText(folder.P("events.log")));
    }

    [Fact]
    public void Sessions_SortTheMarksFirst()
    {
        var neru = new DateTime(2026, 12, 6, 23, 0, 0);
        var okita = new DateTime(2026, 12, 7, 7, 0, 0);

        var sessions = SleepLog.Sessions([(okita, "okita"), (neru, "neru")]);

        Assert.Equal([new SleepSession(neru, okita)], sessions);
    }
}
