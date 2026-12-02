using System.Text.Json.Nodes;

namespace Shiftlock.Core.Tests;

/// <summary>
/// 睡眠の候補（PC の無操作から「寝てたかもしれない時間」を出し，本人が選んだものだけ睡眠の記録にする）が，
/// Python 版（usage._gaps_from_ticks・confirm.shift_states / away_intervals・sleepcand.py）と同じ結果になること
/// （docs/test-vectors/sleep.json の settings・spans・candidates・answers）．
/// </summary>
public sealed class SleepCandidatesTests
{
    private const string Thu =
        """{"lang":"ja","work_weekdays":["wed","thu","fri"],"start_target":"17:00","start_latest":"17:30","prep_minutes":60,"sleep_target_hours":8,"sleep_min_hours":6,"lastcall_minutes":40}""";

    public static IEnumerable<object[]> SettingCases => Vectors.Cases("sleep.json", "settings");

    public static IEnumerable<object[]> SpanCases => Vectors.Cases("sleep.json", "spans");

    private static DateTime T(JsonNode? node) => TimeUtil.ParseIso(node!.GetValue<string>())!.Value;

    private static DateTime T(string s) => TimeUtil.ParseIso(s)!.Value;

    private static (DateTime, DateTime)[] Pairs(JsonNode? list) => [.. list!.AsArray().Select(p => (T(p![0]), T(p[1])))];

    // ファイルから読んだ行と同じ形（JSON を読んで作る．コードで組んだ数は GetValue&lt;double&gt; で読めない）
    private static (DateTime T, JsonObject Rec) Row(string t, int idle) =>
        (T(t), JsonNode.Parse($$"""{"t": "{{t}}", "idle": {{idle}}, "game": 0}""")!.AsObject());

    private sealed record Env(TempFolder Folder, ShiftConfig Cfg, Store Store) : IDisposable
    {
        public void Dispose() => Folder.Dispose();
    }

    private static Env Open(JsonObject files)
    {
        var folder = Vectors.Materialize(files);
        return new Env(folder, ShiftConfig.Load(folder.ShiftsJson), new Store(folder.Dir));
    }

    // ---- 設定

    [Theory]
    [MemberData(nameof(SettingCases))]
    public void Settings_MatchPython(VectorCase c)
    {
        using var env = Open(c.Files);

        Assert.Equal(c.Expect["min_seconds"]!.GetValue<double>(), env.Cfg.SleepCandidateMin.TotalSeconds, 6);
        Assert.Equal(c.Expect["lookback_days"]!.GetValue<int>(), env.Cfg.SleepCandidateLookbackDays);
    }

    // ---- 無操作区間

    [Theory]
    [MemberData(nameof(SpanCases))]
    public void Spans_MatchPython(VectorCase c)
    {
        var ticks = c.Input["rows"]!.AsArray().Select(r => (T(r!["t"]), r.AsObject())).ToList();
        TimeSpan? gameIdle = c.Input["game_idle_minutes"] is { } minutes ? TimeSpan.FromMinutes(minutes.GetValue<double>()) : null;

        var gaps = Usage.GapsFromTicks(ticks, Pairs(c.Input["away"]), gameIdle, c.Input["keep_holes"]!.GetValue<bool>());

        Assert.Equal(Pairs(c.Expect["gaps"]), gaps);
    }

    [Theory]
    [InlineData(60 * 86400, true)]        // ちょうど 60 日はそのまま読む
    [InlineData(60 * 86400 + 1, false)]   // それを超えたら壊れた値（＝触っている扱い）
    public void Spans_IdleOverSixtyDaysIsBroken(int idle, bool gap)
    {
        var ticks = new[] { Row("2026-12-10T12:00:00", idle), Row("2026-12-10T12:05:00", 0) };

        var gaps = Usage.GapsFromTicks(ticks, [], null, keepHoles: true);

        (DateTime, DateTime)[] expected = gap ? [(T("2026-12-10T12:00:00").AddSeconds(-idle), T("2026-12-10T12:05:00"))] : [];
        Assert.Equal(expected, gaps);
    }

    // ---- 乗務の外出区間

    private static Env OpenShift(string state, string events = "") => Open(new JsonObject
    {
        ["shifts.json"] = JsonNode.Parse(Thu),
        ["state.json"] = state,
        ["events.log"] = events,
        ["log/pc-2026-12.jsonl"] = "{\"t\": \"2026-12-01T00:05:00\", \"idle\": 0, \"game\": 0}\n",
    });

    private static Dictionary<string, Plan> PlansByDay(ShiftConfig cfg, DateTime now, int back) =>
        Planner.Plans(cfg, DateOnly.FromDateTime(now), back, fwd: 0).ToDictionary(p => p.Day);

    [Fact]
    public void AwayIntervals_UseDepartureAndKitaku()
    {
        using var env = OpenShift(
            """{"confirm_since":"2026-12-01","shifts":{"2026-12-10":{"status":"worked","at":"2026-12-10T16:10","kitaku":"2026-12-11T08:00"}}}""",
            "2026-12-10T16:10\t2026-12-10\tworked\tshuppatsu\n");
        var now = T("2026-12-11T12:00");
        var plans = PlansByDay(env.Cfg, now, back: 1);

        var states = Confirm.ShiftStates(env.Cfg, env.Store, now, plans);

        Assert.Equal("worked", states["2026-12-10"]);
        Assert.Equal([(T("2026-12-10T16:10"), T("2026-12-11T08:00"))], Confirm.AwayIntervals(env.Cfg, env.Store, plans, states));
    }

    [Fact]
    public void AwayIntervals_FallBackToPlanTimes()
    {
        // 「行ってきます」「ただいま」が無い乗務は 出発目安〜翌朝 shift_end_earliest．休み・これからの乗務は外出にしない
        using var env = OpenShift("""{"confirm_since":"2026-12-01","shifts":{"2026-12-09":{"status":"yasumi","at":"2026-12-09T12:00"}}}""");
        var now = T("2026-12-11T12:00");   // 12/11（金）の乗務はまだ始まっていない
        var plans = PlansByDay(env.Cfg, now, back: 2);

        var states = Confirm.ShiftStates(env.Cfg, env.Store, now, plans);

        Assert.Equal(("yasumi", "unconfirmed", "planned"), (states["2026-12-09"], states["2026-12-10"], states["2026-12-11"]));
        Assert.Equal([(T("2026-12-10T16:00"), T("2026-12-11T07:00"))], Confirm.AwayIntervals(env.Cfg, env.Store, plans, states));
    }

    [Fact]
    public void ShiftStates_BeforeConfirmSinceIsWorked()
    {
        using var env = OpenShift("""{"confirm_since":"2026-12-10"}""");
        var now = T("2026-12-11T12:00");

        var states = Confirm.ShiftStates(env.Cfg, env.Store, now, PlansByDay(env.Cfg, now, back: 2));

        Assert.Equal(("worked", "unconfirmed"), (states["2026-12-09"], states["2026-12-10"]));
    }
}
