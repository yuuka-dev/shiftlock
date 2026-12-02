using System.Globalization;
using System.Text.RegularExpressions;

namespace Shiftlock.Core;

/// <summary>
/// 睡眠の候補 1 件．Start・End は画面に出す時刻，PieceStart・PieceEnd はかけらの時刻（答えの印と，時刻を直せる範囲）．
/// TooLong は 24 時間を超える（時刻を直さないと記録できない）．
/// </summary>
public sealed record SleepCandidate(DateTime Start, DateTime End, DateTime PieceStart, DateTime PieceEnd, bool TooLong);

/// <summary>答えの結果．Added は足した記録（既にあって足さなかった分は入れない＝取り消しの相手）．</summary>
public sealed record SleepAnswer(bool Ok, string Text, IReadOnlyList<(DateTime T, string Kind)> Added);

/// <summary>画面が覚える「取り消す」の相手: 直前に成功した答えのかけらと，その答えが足した記録（「ちがう」なら空）．</summary>
public sealed record SleepUndo((DateTime S, DateTime E) Piece, IReadOnlyList<(DateTime T, string Kind)> Added);

/// <summary>
/// 睡眠の候補（PC を触っていなかった時間から出す「寝てたかもしれない時間」．pc/shiftlock/sleepcand.py，pc-spec §6.6，issue #22）．
/// 出すのは候補だけ．睡眠の記録（events.log の neru / okita）になるのは，本人が画面で選んだものだけ．
/// 自動では何も記録しない．通知・トレイ・hook には出さない（催促しない）．
/// 書くのは events.log だけで，乗務の状態・ロック・強制モードには触らない
/// （一覧を出すとき，未確認の扱いを始めた日が無ければ state.json に書く．状況の表示と同じ）．
/// </summary>
public static partial class SleepCandidates
{
    private static readonly TimeSpan PairMax = TimeSpan.FromHours(SleepLog.PairMaxHours);

    /// <summary>sleep_cand の行のメモの時刻（YYYY-MM-DDTHH:MM だけを読む）．</summary>
    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex AnswerTimeForm();

    /// <summary>
    /// 答え済みのかけら（sleepcand.answered_pieces）．events.log の sleep_cand の行を上から読み，yes・no で足し，
    /// undo で同じかけらを外した残り（足した順）．メモは「yes｜no｜undo 開始/終わり 出所」．
    /// 形が違う行（語が違う・出所が無い・時刻が読めない・開始が終わり以降）は無視する．
    /// </summary>
    public static IReadOnlyList<(DateTime S, DateTime E)> Answered(Store store)
    {
        var answered = new List<(DateTime S, DateTime E)>();
        foreach (var line in store.EventLines())
        {
            var parts = line.Split('\t');
            if (parts.Length < 4 || parts[2] != "sleep_cand")
            {
                continue;
            }
            var toks = parts[3].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (toks.Length < 3 || toks[0] is not ("yes" or "no" or "undo"))   // 語・範囲・出所の 3 語（data-format.md）
            {
                continue;
            }
            var ends = toks[1].Split('/');
            if (ends.Length != 2 || AnswerTime(ends[0]) is not { } s || AnswerTime(ends[1]) is not { } e || s >= e)
            {
                continue;
            }
            if (toks[0] != "undo")
            {
                answered.Add((s, e));
            }
            else
            {
                answered.Remove((s, e));   // 同じかけらの答えを 1 つだけ外す
            }
        }
        return answered;
    }

    /// <summary>
    /// 今の候補のかけら（sleepcand.candidate_pieces）．無操作区間から 外出・no_sleep・プロンプト・組になった睡眠・答え済み を
    /// 引いた残り．分に切り捨て，終わりが窓の始まり以降のもの．古い順．
    /// 最短の長さではまだ絞らない（答えるときに「今のかけらと同じか」を確かめる相手）．
    /// </summary>
    public static IReadOnlyList<(DateTime S, DateTime E)> Pieces(ShiftConfig cfg, Store store, DateTime now) =>
        Compute(cfg, store, now).Pieces;

    /// <summary>
    /// 睡眠の候補の一覧（sleepcand.sleep_candidates）．終わりの新しい順．
    /// かけらの中に片方だけの記録（寝た時刻だけ・起きた時刻だけ）があれば，表示の時刻をそれに合わせる
    /// （合わせないと，記録した後の睡眠が画面に出した時刻と食い違う）．合わせた後の長さが最短の長さ未満なら出さない．
    /// </summary>
    public static IReadOnlyList<SleepCandidate> List(ShiftConfig cfg, Store store, DateTime now)
    {
        var minLen = cfg.SleepCandidateMin;
        var (pieces, sessions) = Compute(cfg, store, now);
        var loneNeru = sessions.Where(x => x.Neru is not null && x.Okita is null).Select(x => x.Neru!.Value).ToList();
        var loneOkita = sessions.Where(x => x.Okita is not null && x.Neru is null).Select(x => x.Okita!.Value).ToList();
        var found = new List<SleepCandidate>();
        foreach (var (s, e) in pieces)
        {
            var start = loneNeru.Where(n => s <= n && n < e).DefaultIfEmpty(s).Max();
            var end = loneOkita.Where(o => start < o && o <= e).DefaultIfEmpty(e).Min();
            if (end - start < minLen)
            {
                continue;
            }
            found.Add(new SleepCandidate(start, end, s, e, end - start > PairMax));
        }
        return [.. found.OrderByDescending(c => c.End).ThenByDescending(c => c.Start)];
    }

    /// <summary>
    /// 睡眠にする（sleepcand.accept_candidate）．piece は一覧が返したかけら，start・end は記録する時刻（かけらの中で直せる）．
    /// 断るとき（何も書かない）: かけらが今の候補に無い（二度押し・古い画面）／時刻がかけらの外・逆／まだ来ていない／24 時間を超える．
    /// 書くのは events.log だけ: neru・okita の「late 出所」と，答えの印 sleep_cand の yes．
    /// </summary>
    public static SleepAnswer Accept(ShiftConfig cfg, Store store, Messages m, DateTime now,
        (DateTime S, DateTime E) piece, DateTime start, DateTime end, string via = "app")
    {
        (start, end) = (SleepLog.Floor(start), SleepLog.Floor(end));
        if (!Pieces(cfg, store, now).Contains(piece))
        {
            return Refuse(m["SLEEPCAND_STALE"]);
        }
        if (!InRange(piece, start, end))
        {
            var (a, b) = Span(piece.S, piece.E);
            return Refuse(m.Format("SLEEPCAND_BAD_RANGE", ("start", a), ("end", b)));
        }
        if (end > now)
        {
            return Refuse(m["SLEEPCAND_FUTURE"]);
        }
        if (end - start > PairMax)
        {
            return Refuse(m.Format("SLEEPCAND_TOO_LONG", ("hours", SleepLog.PairMaxHours)));
        }
        var have = SleepLog.Marks(cfg, store).ToHashSet();
        var added = new[] { (T: start, Kind: "neru"), (T: end, Kind: "okita") }.Where(x => !have.Contains(x)).ToList();
        foreach (var (t, kind) in added)
        {
            store.AppendEvent(t, "-", kind, $"late {via}");   // 行の時刻が記録の時刻（record_sleep と同じ形）
        }
        Answer(store, now, "yes", piece, via);
        var pair = SleepLog.Sessions(SleepLog.Marks(cfg, store)).FirstOrDefault(x => x.Neru == start && x.Okita is not null);
        if (pair is null)   // 前後の記録（言い直し・重複の決まり）で，足した時刻どおりの組にならなかった
        {
            return new SleepAnswer(true,
                m.Format("SLEEPCAND_RECORDED_SINGLE", ("start", TimeUtil.FmtD(start)), ("end", TimeUtil.Fmt(end))), added);
        }
        var (from, to) = Span(pair.Neru!.Value, pair.Okita!.Value);
        return new SleepAnswer(true, m.Format("SLEEPCAND_RECORDED", ("start", from), ("end", to),
            ("dur", TimeUtil.FmtDur(pair.Okita.Value - pair.Neru.Value, m))), added);
    }

    /// <summary>
    /// 候補 c を start〜end で記録できる形か（画面が「睡眠にする」を押せるかを先に確かめる用）．
    /// Accept の「時刻がかけらの中で，寝た時刻が起きた時刻より前」「24 時間以内」と同じ条件（秒は切り捨ててから比べる）．
    /// かけらが今も候補にあるか・まだ来ていない時刻でないかは，押したときに Accept が確かめる．
    /// </summary>
    public static bool CanRecord(SleepCandidate c, DateTime start, DateTime end)
    {
        (start, end) = (SleepLog.Floor(start), SleepLog.Floor(end));
        return InRange((c.PieceStart, c.PieceEnd), start, end) && end - start <= PairMax;
    }

    /// <summary>
    /// 答え（Accept・Dismiss）か取り消し（Undo）の結果を受けて，画面が次に覚える「取り消す」の相手．
    /// <list type="bullet">
    /// <item>答えが成功した → その答え（前に覚えていたものは置き換える）</item>
    /// <item>答えが断られた（古い行を押した，など）→ 前のまま（前の答えはまだ取り消せる）</item>
    /// <item>取り消しをした → 忘れる（成功なら相手はもう無い．断られたなら，ほかの書き手がもう取り消している）</item>
    /// </list>
    /// </summary>
    public static SleepUndo? UndoAfter(SleepUndo? before, (DateTime S, DateTime E) piece, SleepAnswer answer, bool wasUndo) =>
        wasUndo ? null
        : answer.Ok ? new SleepUndo(piece, answer.Added)
        : before;

    private static bool InRange((DateTime S, DateTime E) piece, DateTime start, DateTime end) =>
        piece.S <= start && start < end && end <= piece.E;

    /// <summary>ちがう（睡眠にしない．sleepcand.dismiss_candidate）．答えの印 sleep_cand の no だけ書く．かけらが今の候補に無ければ断る．</summary>
    public static SleepAnswer Dismiss(ShiftConfig cfg, Store store, Messages m, DateTime now,
        (DateTime S, DateTime E) piece, string via = "app")
    {
        if (!Pieces(cfg, store, now).Contains(piece))
        {
            return Refuse(m["SLEEPCAND_STALE"]);
        }
        Answer(store, now, "no", piece, via);
        var (a, b) = Span(piece.S, piece.E);
        return new SleepAnswer(true, m.Format("SLEEPCAND_DISMISSED", ("start", a), ("end", b)), []);
    }

    /// <summary>
    /// 答えの取り消し（押し間違い用．sleepcand.undo_candidate）．added は Accept が返した「足した記録」（「ちがう」の取り消しなら空）．
    /// added の記録だけを「clear 出所」の行で消し（前からあった記録は消さない．かけらの外の時刻・neru / okita 以外は無視する），
    /// 答えの印 sleep_cand の undo を書く．かけらが答え済みでなければ断る（何も書かない）．
    /// </summary>
    public static SleepAnswer Undo(ShiftConfig cfg, Store store, Messages m, DateTime now,
        (DateTime S, DateTime E) piece, IReadOnlyList<(DateTime T, string Kind)> added, string via = "app")
    {
        if (!Answered(store).Contains(piece))
        {
            return Refuse(m["SLEEPCAND_UNDO_NONE"]);
        }
        var have = SleepLog.Marks(cfg, store).ToHashSet();
        foreach (var (t, kind) in added)
        {
            // 消すのはかけらの中の neru / okita だけ（呼ぶ側が古い「足した記録」を渡しても，別の夜の記録を消さない）
            if (kind is "neru" or "okita" && piece.S <= t && t <= piece.E && have.Contains((t, kind)))
            {
                store.AppendEvent(t, "-", kind, $"clear {via}");
            }
        }
        Answer(store, now, "undo", piece, via);
        var (a, b) = Span(piece.S, piece.E);
        return new SleepAnswer(true, m.Format("SLEEPCAND_UNDONE", ("start", a), ("end", b)), []);
    }

    /// <summary>(かけらの列, 睡眠の記録の組)．sleepcand._pieces．</summary>
    private static (IReadOnlyList<(DateTime S, DateTime E)> Pieces, IReadOnlyList<SleepSession> Sessions) Compute(
        ShiftConfig cfg, Store store, DateTime now)
    {
        var look = cfg.SleepCandidateLookbackDays;
        var today = DateOnly.FromDateTime(now);
        var t0 = now.Date.AddDays(-look);
        var readFrom = t0 - PairMax;   // 窓の始まりをまたぐ区間の開始を知るため（記録できる長さの上限ぶん）
        var until = now.AddMinutes(1);
        var ticks = store.LogRead("pc", readFrom, until);
        if (ticks.Count == 0)
        {
            return ([], []);   // 入れた直後．外出区間を計算しない（state.json を作らない）
        }
        var since = store.FirstLogDate();
        // 記録を始める前の日は乗務扱いにしない（レポートと同じ）
        var planByDay = Planner.Plans(cfg, today, back: look + 3, fwd: 0)
            .Where(p => since is { } first && Confirm.Day(p) >= first)
            .ToDictionary(p => p.Day, StringComparer.Ordinal);
        var away = Confirm.AwayIntervals(cfg, store, planByDay, Confirm.ShiftStates(cfg, store, now, planByDay));
        var sessions = SleepLog.Sessions(SleepLog.Marks(cfg, store).Where(mark => mark.T <= now));
        var cuts = new List<(DateTime Start, DateTime End)>(away);
        cuts.AddRange(Planner.NoSleepIntervals(cfg, DateOnly.FromDateTime(readFrom).AddDays(-1), today));
        // Claude にプロンプトを送った＝起きていた（1 分ぶん）
        cuts.AddRange(store.LogRead("claude", readFrom, until)
            .Where(r => JsonX.Str(r.Rec["k"]) == "p")
            .Select(r => (r.T, r.T.AddMinutes(1))));
        cuts.AddRange(sessions.Where(x => x.Neru is not null && x.Okita is not null).Select(x => (x.Neru!.Value, x.Okita!.Value)));
        cuts.AddRange(Answered(store));
        var pieces = new HashSet<(DateTime S, DateTime E)>();
        foreach (var (gs, gapEnd) in Usage.GapsFromTicks(ticks, away, Usage.GameIdleLimit(cfg), keepHoles: true))
        {
            var ge = gapEnd < now ? gapEnd : now;   // いまより後の候補は出さない
            if (gs >= ge)
            {
                continue;
            }
            foreach (var (rawStart, rawEnd) in TimeUtil.Subtract((gs, ge), cuts))
            {
                var (s, e) = (SleepLog.Floor(rawStart), SleepLog.Floor(rawEnd));
                if (s < e && e >= t0)
                {
                    pieces.Add((s, e));
                }
            }
        }
        return ([.. pieces.OrderBy(p => p.S).ThenBy(p => p.E)], sessions);
    }

    private static SleepAnswer Refuse(string text) => new(false, text, []);

    /// <summary>答えの行（events.log の sleep_cand）．行の時刻は答えた時刻，乗務日は -，メモは「語 開始/終わり 出所」．</summary>
    private static void Answer(Store store, DateTime now, string word, (DateTime S, DateTime E) piece, string via) =>
        store.AppendEvent(now, "-", "sleep_cand", $"{word} {TimeUtil.Iso(piece.S)}/{TimeUtil.Iso(piece.E)} {via}");

    /// <summary>返事に出す範囲の (開始, 終わり)．終わりは時刻だけ（24 時間以上あるときは日付も付ける．同じ時刻が並ぶと区別が付かない）．</summary>
    private static (string Start, string End) Span(DateTime s, DateTime e) =>
        (TimeUtil.FmtD(s), e - s < TimeSpan.FromHours(24) ? TimeUtil.Fmt(e) : TimeUtil.FmtD(e));

    private static DateTime? AnswerTime(string tok) =>
        AnswerTimeForm().IsMatch(tok)
        && DateTime.TryParseExact(tok, "yyyy'-'MM'-'dd'T'HH':'mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? t
            : null;
}
