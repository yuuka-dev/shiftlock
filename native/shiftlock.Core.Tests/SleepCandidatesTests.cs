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

    // ---- 候補の一覧

    public static IEnumerable<object[]> CandidateCases => Vectors.Cases("sleep.json", "candidates");

    public static IEnumerable<object[]> AnswerCases => Vectors.Cases("sleep.json", "answers");

    private static SleepCandidate[] Candidates(JsonNode? list) =>
    [
        .. list!.AsArray().Select(c => new SleepCandidate(T(c!["start"]), T(c["end"]), T(c["piece_start"]), T(c["piece_end"]),
            c["too_long"]!.GetValue<bool>())),
    ];

    private static void AssertState(VectorCase c, Env env)
    {
        var path = env.Folder.P("state.json");
        if (c.Expect["state"] is { } expected)
        {
            var actual = JsonNode.Parse(File.ReadAllBytes(path));
            Assert.True(JsonNode.DeepEquals(expected, actual), $"state.json が違う:\n{actual}");
        }
        else
        {
            Assert.False(File.Exists(path));
        }
    }

    [Theory]
    [MemberData(nameof(CandidateCases))]
    public void Candidates_MatchPython(VectorCase c)
    {
        using var env = Open(c.Files);
        var now = T(c.Input["now"]);

        var list = SleepCandidates.List(env.Cfg, env.Store, now);

        Assert.Equal(Candidates(c.Expect["candidates"]), list);
        Assert.Equal(Pairs(c.Expect["pieces"]), SleepCandidates.Pieces(env.Cfg, env.Store, now));
        AssertState(c, env);
    }

    // ---- 答える（睡眠にする・ちがう・取り消す）

    [Theory]
    [MemberData(nameof(AnswerCases))]
    public void Answers_MatchPython(VectorCase c)
    {
        using var env = Open(c.Files);
        var steps = c.Input["steps"]!.AsArray();
        var results = c.Expect["results"]!.AsArray();
        // 画面が覚えるのと同じ: 直前に成功した答えが足した記録（「ちがう」・取り消しの後は空）
        IReadOnlyList<(DateTime T, string Kind)> lastAdded = [];
        var now = default(DateTime);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i]!;
            now = T(step["now"]);
            var piece = (T(step["piece"]![0]), T(step["piece"]![1]));
            SleepAnswer r;
            switch (step["op"]!.GetValue<string>())
            {
                case "accept":
                    r = SleepCandidates.Accept(env.Cfg, env.Store, env.Cfg.Msg, now, piece,
                        step["start"] is { } s ? T(s) : piece.Item1, step["end"] is { } e ? T(e) : piece.Item2);
                    Assert.Equal(SleepLogTests.MarksOf(results[i]!["added"]), r.Added);
                    lastAdded = r.Ok ? r.Added : lastAdded;
                    break;
                case "dismiss":
                    r = SleepCandidates.Dismiss(env.Cfg, env.Store, env.Cfg.Msg, now, piece);
                    Assert.Empty(r.Added);
                    lastAdded = r.Ok ? [] : lastAdded;
                    break;
                case "undo":
                    r = SleepCandidates.Undo(env.Cfg, env.Store, env.Cfg.Msg, now, piece,
                        step["added"] is { } given ? SleepLogTests.MarksOf(given) : lastAdded);
                    Assert.Empty(r.Added);
                    lastAdded = r.Ok ? [] : lastAdded;
                    break;
                default:
                    throw new ArgumentException(step["op"]!.GetValue<string>());
            }
            Assert.Equal(results[i]!["text"]!.GetValue<string>(), r.Text);
            Assert.Equal(results[i]!["ok"]!.GetValue<bool>(), r.Ok);
        }

        // events.log はバイト単位で同じ（タブ区切り・LF）．1 行も無ければファイルも無い
        var events = c.Expect["events"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
        var log = env.Folder.P("events.log");
        Assert.Equal(string.Concat(events.Select(line => line + "\n")), File.Exists(log) ? File.ReadAllText(log) : "");
        Assert.Equal(SleepLogTests.MarksOf(c.Expect["marks"]), SleepLog.Marks(env.Cfg, env.Store));
        Assert.Equal(Candidates(c.Expect["candidates"]), SleepCandidates.List(env.Cfg, env.Store, now));
        AssertState(c, env);
        Assert.DoesNotContain(Directory.GetFiles(env.Folder.Dir), n => n.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public void Answered_ReadsOnlyWellFormedLines()
    {
        using var env = Open(new JsonObject
        {
            ["shifts.json"] = new JsonObject { ["lang"] = "ja" },
            ["events.log"] = "2026-12-10T07:30\t-\tsleep_cand\tno 2026-12-09T23:20/2026-12-10T07:10 app\n"
                + "2026-12-10T07:31\t-\tsleep_cand\tyes 2026-12-08T23:00/2026-12-09T07:00 app extra\n"
                + "2026-12-10T07:32\t-\tsleep_cand\tno ２０２６-12-09T23:20/2026-12-10T07:10 app\n"   // 全角の数字は読まない
                + "2026-12-10T07:33\t-\tneru\tno 2026-12-07T23:00/2026-12-08T07:00 app\n",          // 種類が違う
        });

        var answered = SleepCandidates.Answered(env.Store);

        Assert.Equal([(T("2026-12-09T23:20"), T("2026-12-10T07:10")), (T("2026-12-08T23:00"), T("2026-12-09T07:00"))], answered);
    }

    [Theory]
    [InlineData("2026-12-09T23:20", "2026-12-10T07:10", true)]    // かけらの両端
    [InlineData("2026-12-10T02:00", "2026-12-10T07:00", true)]    // 中で直した
    [InlineData("2026-12-09T23:19", "2026-12-10T07:10", false)]   // 範囲の外（前）
    [InlineData("2026-12-09T23:20", "2026-12-10T07:11", false)]   // 範囲の外（後）
    [InlineData("2026-12-10T07:10", "2026-12-09T23:20", false)]   // 逆
    [InlineData("2026-12-10T02:00", "2026-12-10T02:00", false)]   // 長さ 0
    [InlineData("2026-12-10T02:00:59", "2026-12-10T02:01:10", true)]   // 秒は切り捨ててから比べる
    public void CanRecord_SameChecksAsAccept(string start, string end, bool expected)
    {
        var c = new SleepCandidate(T("2026-12-09T23:20"), T("2026-12-10T07:10"), T("2026-12-09T23:20"), T("2026-12-10T07:10"), false);

        Assert.Equal(expected, SleepCandidates.CanRecord(c, T(start), T(end)));
    }

    [Theory]
    [InlineData("2026-12-07T22:00", true)]    // ちょうど 24 時間
    [InlineData("2026-12-07T22:01", false)]   // 24 時間 1 分
    public void CanRecord_LimitsTheLength(string end, bool expected)
    {
        var c = new SleepCandidate(T("2026-12-06T22:00"), T("2026-12-09T22:00"), T("2026-12-06T22:00"), T("2026-12-09T22:00"), true);

        Assert.Equal(expected, SleepCandidates.CanRecord(c, T("2026-12-06T22:00"), T(end)));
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
