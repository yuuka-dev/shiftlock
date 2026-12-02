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

    // ---- 画面が覚える「取り消す」の相手

    private static readonly (DateTime S, DateTime E) NightPiece = (T("2026-12-09T23:20"), T("2026-12-10T07:10"));
    private static readonly (DateTime S, DateTime E) OtherPiece = (T("2026-12-08T22:00"), T("2026-12-09T06:00"));

    private static SleepAnswer Ok(params (DateTime T, string Kind)[] added) => new(true, "記録した", added);

    private static SleepAnswer Refused() => new(false, "候補が変わった", []);

    [Fact]
    public void UndoAfter_SuccessfulAnswerIsRemembered()
    {
        var added = new[] { (NightPiece.S, "neru"), (NightPiece.E, "okita") };

        var accepted = SleepCandidates.UndoAfter(null, NightPiece, Ok(added), wasUndo: false);
        var dismissed = SleepCandidates.UndoAfter(accepted, OtherPiece, Ok(), wasUndo: false);

        Assert.Equal(NightPiece, accepted!.Piece);
        Assert.Equal(added, accepted.Added);
        Assert.Equal(OtherPiece, dismissed!.Piece);   // 次の答えが成功したら，そちらに置き換わる
        Assert.Empty(dismissed.Added);
    }

    [Fact]
    public void UndoAfter_RefusedAnswerKeepsThePreviousOne()
    {
        // 「睡眠にする」が成功したあと，別の行の答えが断られても（古い行を押した，など），前の答えは取り消せるまま
        var before = SleepCandidates.UndoAfter(null, NightPiece, Ok((NightPiece.S, "neru")), wasUndo: false);

        var after = SleepCandidates.UndoAfter(before, OtherPiece, Refused(), wasUndo: false);

        Assert.Same(before, after);
    }

    [Theory]
    [InlineData(true)]    // 取り消せた → もう相手は無い
    [InlineData(false)]   // 取り消す答えが無かった（ほかの書き手がもう取り消した） → 覚えていても使えない
    public void UndoAfter_UndoForgets(bool ok)
    {
        var before = SleepCandidates.UndoAfter(null, NightPiece, Ok(), wasUndo: false);

        Assert.Null(SleepCandidates.UndoAfter(before, NightPiece, ok ? Ok() : Refused(), wasUndo: true));
    }

    // ---- 既存の読み手・読めないとき

    [Fact]
    public void ExistingReaders_IgnoreSleepCandLines()
    {
        // 「睡眠にする」の後のフォルダと，そこから sleep_cand の行だけを抜いたフォルダで，既存の読み手の結果が同じ
        const string pc = "{\"t\": \"2026-12-09T23:20:00\", \"idle\": 0, \"game\": 0}\n{\"t\": \"2026-12-10T07:12:00\", \"idle\": 120, \"game\": 0}\n";
        JsonObject Files(string? events) => new()
        {
            ["shifts.json"] = JsonNode.Parse(Thu),
            ["state.json"] = """{"confirm_since":"2026-12-01"}""",
            ["log/pc-2026-12.jsonl"] = pc,
            ["events.log"] = events ?? "2026-12-09T16:10\t2026-12-09\tworked\tshuppatsu\n2026-12-10T06:50\t2026-12-09\tkitaku\tapp 2026-12-10T06:50\n",
        };
        var now = T("2026-12-10T07:30");
        using var env = Open(Files(null));
        var piece = SleepCandidates.Pieces(env.Cfg, env.Store, now).Single();
        Assert.True(SleepCandidates.Accept(env.Cfg, env.Store, env.Cfg.Msg, now, piece, piece.S, piece.E).Ok);
        var lines = File.ReadAllText(env.Folder.P("events.log")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var kept = lines.Where(line => line.Split('\t')[2] != "sleep_cand").ToArray();
        Assert.Equal(lines.Length - 1, kept.Length);
        using var plain = Open(Files(string.Concat(kept.Select(line => line + "\n"))));

        Assert.Equal(SleepLog.Marks(plain.Cfg, plain.Store), SleepLog.Marks(env.Cfg, env.Store));
        var (shuppatsu, kitaku) = env.Store.Departures();
        var (shuppatsu2, kitaku2) = plain.Store.Departures();
        Assert.True(shuppatsu.SetEquals(shuppatsu2) && kitaku.SetEquals(kitaku2));
        Assert.Equal(Confirm.Unconfirmed(plain.Cfg, plain.Store, now, includeAsked: true), Confirm.Unconfirmed(env.Cfg, env.Store, now, includeAsked: true));
        Assert.Equal(Commands.StatusText(plain.Cfg, plain.Store, plain.Cfg.Msg, now), Commands.StatusText(env.Cfg, env.Store, env.Cfg.Msg, now));
    }

    [Fact]
    public void LockedEventsLog_IsBusyNotEmpty()
    {
        // events.log がほかのプロセスに掴まれて読めないとき，「記録なし」として進めない（候補も答えも StateBusyException）
        using var env = Open(new JsonObject
        {
            ["shifts.json"] = new JsonObject { ["lang"] = "ja", ["work_weekdays"] = new JsonArray() },
            ["log/pc-2026-12.jsonl"] = "{\"t\": \"2026-12-09T23:20:00\", \"idle\": 0, \"game\": 0}\n{\"t\": \"2026-12-10T07:12:00\", \"idle\": 120, \"game\": 0}\n",
            ["events.log"] = "2026-12-09T23:30\t-\tneru\tfree-day\n",
        });
        var now = T("2026-12-10T07:30");
        using (new FileStream(env.Folder.P("events.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<StateBusyException>(() => SleepLog.Marks(env.Cfg, env.Store));
            Assert.Throws<StateBusyException>(() => SleepCandidates.Answered(env.Store));
            // 一覧は先に帰宅の履歴（Store.Departures．やり直しなしで読む既存の読み手）で IOException になる．どちらにしても空の一覧は返さない
            var e = Assert.ThrowsAny<Exception>(() => SleepCandidates.List(env.Cfg, env.Store, now));
            Assert.True(e is IOException or StateBusyException, e.GetType().Name);
        }
        Assert.Single(SleepCandidates.List(env.Cfg, env.Store, now));   // 放したら読める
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
