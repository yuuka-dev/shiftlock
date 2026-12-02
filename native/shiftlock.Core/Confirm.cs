using System.Globalization;
using System.Text.Json.Nodes;

namespace Shiftlock.Core;

/// <summary>
/// 終わった乗務の確認（「出た？休んだ？」）．乗務の翌日に 1 日 1 件，新しい乗務から聞く（pc/shiftlock/confirm.py）．
/// </summary>
public static class Confirm
{
    /// <summary>ログの 1 行が表す分数（store.TICK_MIN）．</summary>
    private const int TickMinutes = 5;

    /// <summary>今日まだ聞いていなければ，いちばん新しい未確認の乗務と残りの件数（confirm.pick_unconfirmed）．</summary>
    public static (Plan? Pick, int Others) PickUnconfirmed(ShiftConfig cfg, Store store, DateTime now)
    {
        var today = Planner.DayKey(DateOnly.FromDateTime(now));
        if (JsonX.Str(cfg.Section("confirm")["mode"]) != "ask" || JsonX.Str(store.ReadJson("state.json")["confirm_last_ask"]) == today)
        {
            return (null, 0);
        }
        var unconfirmed = Unconfirmed(cfg, store, now);
        return unconfirmed.Count > 0 ? (unconfirmed[^1], unconfirmed.Count - 1) : (null, 0);
    }

    /// <summary>通知の文（confirm.confirm_text のユーザー向け）．乗務の時間帯に PC を触っていたら一言付ける．</summary>
    public static string UserText(ShiftConfig cfg, Store store, Messages m, Plan p, DateTime now, int others)
    {
        var hint = HomeActivityMinutes(cfg, store, p) >= cfg.SectionInt("confirm", "home_activity_minutes")
            ? m["CONFIRM_HOME_HINT"]
            : "";
        var more = others > 0 ? m.Format("CONFIRM_MORE", ("n", others)) : "";
        return m.Format("CONFIRM_USER", ("label", LateReport.Label(Day(p))), ("hint", hint), ("more", more));
    }

    /// <summary>未確認の乗務の一覧の文（confirm.kakunin_text．shl kakunin）．聞いた乗務も並べる．</summary>
    public static string KakuninText(ShiftConfig cfg, Store store, Messages m, DateTime now)
    {
        var unconfirmed = Unconfirmed(cfg, store, now, includeAsked: true);
        return unconfirmed.Count == 0
            ? m["CONFIRM_KAKUNIN_NONE"]
            : m["CONFIRM_KAKUNIN_HEAD"] + "\n" + string.Join("\n", unconfirmed.Select(p => "  " + LateReport.Label(Day(p))));
    }

    /// <summary>聞いたことを残す（confirm.mark_confirm_asked）．聞くのは 1 日 1 件．</summary>
    public static void MarkAsked(Store store, string day, DateTime now)
    {
        var state = store.ReadStateForWrite();
        Store.ShiftForWrite(Store.ShiftsForWrite(state), day)["confirm_asked"] = TimeUtil.Iso(now);
        state["confirm_last_ask"] = Planner.DayKey(DateOnly.FromDateTime(now));
        store.WriteState(state);
    }

    /// <summary>
    /// 終わった乗務で「出た／休んだ」が無いもの（confirm.unconfirmed_shifts）．記録開始日以降，直近 lookback_days．古い順．
    /// includeAsked が偽なら，もう聞いた乗務は除く．未確認の扱いを始めた日が無ければ state.json に書く．
    /// </summary>
    public static IReadOnlyList<Plan> Unconfirmed(ShiftConfig cfg, Store store, DateTime now, bool includeAsked = false)
    {
        var cf = cfg.Section("confirm");
        if (store.FirstLogDate() is not { } since)
        {
            return [];
        }
        var introduced = ConfirmSince(store, now);
        if (introduced > since)
        {
            since = introduced;
        }
        var status = store.ShiftStatus();
        var result = new List<Plan>();
        foreach (var p in Planner.Plans(cfg, DateOnly.FromDateTime(now), back: cfg.SectionInt("confirm", "lookback_days"), fwd: 0))
        {
            var d = Day(p);
            if (d < since || ShiftEnd(cfg, d) > now)
            {
                continue;
            }
            var me = status[p.Day] as JsonObject;
            var st = JsonX.Str(me?["status"]);
            if (st is "yasumi" or "worked" || (st == "okita" && JsonX.Truthy(cf["okita_means_worked"])))
            {
                continue;
            }
            if (!includeAsked && JsonX.Truthy(me?["confirm_asked"]))
            {
                continue;
            }
            result.Add(p);
        }
        return result;
    }

    /// <summary>
    /// 乗務日 → "yasumi"｜"planned"｜"worked"｜"unconfirmed"（confirm.shift_states．睡眠の候補が外出を除くのに使う）．
    /// <list type="bullet">
    /// <item>yasumi: 休みの記録がある</item>
    /// <item>planned: 出庫の最終時刻がまだ来ていない</item>
    /// <item>worked: 出た記録がある／起きた記録があり okita_means_worked／未確認の扱いを始める前の日</item>
    /// <item>unconfirmed: 本人の確認が無い日（出た前提で外出を除く）</item>
    /// </list>
    /// 未確認の扱いを始めた日が無ければ state.json に書く（Unconfirmed と同じ）．
    /// </summary>
    public static Dictionary<string, string> ShiftStates(ShiftConfig cfg, Store store, DateTime now,
        IReadOnlyDictionary<string, Plan> planByDay)
    {
        var status = store.ShiftStatus();
        var okitaMeansWorked = JsonX.Truthy(cfg.Section("confirm")["okita_means_worked"]);
        var since = Planner.DayKey(ConfirmSince(store, now));
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (day, p) in planByDay)
        {
            var st = JsonX.Str((status[day] as JsonObject)?["status"]);
            states[day] = st == "yasumi" ? "yasumi"
                : p.StartLatest > now ? "planned"
                : st == "worked" || (st == "okita" && okitaMeansWorked) || string.CompareOrdinal(day, since) < 0 ? "worked"
                : "unconfirmed";
        }
        return states;
    }

    /// <summary>
    /// 乗務で家にいない区間（worked・unconfirmed の乗務の 出発〜帰宅．confirm.away_intervals）．乗務日の古い順．
    /// 出発は「行ってきます」の時刻（state の at が events.log の shuppatsu 行と一致するとき．無ければ出発目安），
    /// 帰宅は「ただいま」の記録（出発後 24 時間以内の最初のもの．無ければ翌朝 shift_end_earliest）．
    /// 履歴は events.log から読む（Store.DeparturesOrBusy）．時刻として読めない記録は使わない．
    /// events.log が掴まれていて読めないときは StateBusyException（睡眠の記録を読む側と同じ扱い）．
    /// </summary>
    public static List<(DateTime Start, DateTime End)> AwayIntervals(ShiftConfig cfg, Store store,
        IReadOnlyDictionary<string, Plan> planByDay, IReadOnlyDictionary<string, string> states)
    {
        var status = store.ShiftStatus();
        var (shuppatsu, kitakuHistory) = store.DeparturesOrBusy();
        foreach (var (_, v) in status)
        {
            if (JsonX.Str((v as JsonObject)?["kitaku"]) is { Length: > 0 } k)
            {
                kitakuHistory.Add(k);
            }
        }
        var kitakus = kitakuHistory.Select(TimeUtil.ParseIso).OfType<DateTime>().Order().ToList();
        var away = new List<(DateTime Start, DateTime End)>();
        foreach (var day in states.Where(s => s.Value is "worked" or "unconfirmed").Select(s => s.Key).Order(StringComparer.Ordinal))
        {
            var p = planByDay[day];
            var me = status[day] as JsonObject;
            var dep = p.DepartTarget;
            if (JsonX.Str(me?["status"]) == "worked" && JsonX.Str(me?["at"]) is { Length: > 0 } at
                && shuppatsu.Contains((day, at)) && TimeUtil.ParseIso(at) is { } left)
            {
                dep = left;
            }
            var home = ShiftEnd(cfg, Day(p));
            foreach (var k in kitakus)
            {
                if (dep < k && k <= dep.AddHours(24))
                {
                    home = k;
                    break;
                }
            }
            away.Add((dep, home));
        }
        return away;
    }

    /// <summary>
    /// 未確認の扱いを始めた日（confirm.confirm_since）．無ければ前日を state.json に書く．
    /// それより前の乗務は従来どおり「出た」扱い（導入前の日が全部「出た？」にならないように）．
    /// </summary>
    private static DateOnly ConfirmSince(Store store, DateTime now)
    {
        if (ParseDay(JsonX.Str(store.ReadJson("state.json")["confirm_since"])) is { } since)
        {
            return since;
        }
        var yesterday = DateOnly.FromDateTime(now).AddDays(-1);
        var state = store.ReadStateForWrite();
        state["confirm_since"] = Planner.DayKey(yesterday);
        store.WriteState(state);
        return yesterday;
    }

    /// <summary>乗務の時間帯（出発目安〜翌朝 shift_end_earliest）に PC を触っていた分数（confirm.home_activity_minutes）．目安．</summary>
    private static int HomeActivityMinutes(ShiftConfig cfg, Store store, Plan p) =>
        store.LogRead("pc", p.DepartTarget, ShiftEnd(cfg, Day(p)))
            .Count(r => JsonX.Truthy(r.Rec["game"]) || (r.Rec.ContainsKey("idle") ? Py.Int(r.Rec["idle"]) ?? int.MaxValue : 0) < TickMinutes * 60)
        * TickMinutes;

    /// <summary>乗務日 d の乗務が終わったとみなす時刻（翌朝の shift_end_earliest）．</summary>
    private static DateTime ShiftEnd(ShiftConfig cfg, DateOnly d) =>
        TimeUtil.At(d.AddDays(1), JsonX.Str(cfg.Raw["shift_end_earliest"]) ?? "07:00");

    internal static DateOnly Day(Plan p) => DateOnly.ParseExact(p.Day, "yyyy'-'MM'-'dd", CultureInfo.InvariantCulture);

    private static DateOnly? ParseDay(string? s) =>
        DateOnly.TryParseExact(s, "yyyy'-'MM'-'dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}
