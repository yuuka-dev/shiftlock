using System.Globalization;
using System.Text.RegularExpressions;

namespace Shiftlock.Core;

/// <summary>ひと続きの睡眠．片方しか記録が無ければ，もう片方は null（分からないものを埋めない）．</summary>
public sealed record SleepSession(DateTime? Neru, DateTime? Okita);

/// <summary>
/// 睡眠の記録（本人が記録した「ねる」「おきた」の時刻）を読む側（pc/shiftlock/sleeplog.py の sleep_marks・sleep_sessions）．
/// PC を触っていない時間からの推定はしない．記録が無い日は「無い」まま返す．
/// 読むもの: events.log と mood.csv（iPhone のショートカット）．何も書かない．
/// 後から足す・消す側（record_sleep）はまだ移していない（docs/native-gap.md の S4）．
/// </summary>
public static partial class SleepLog
{
    /// <summary>「ねる」からこの時間を超えた「おきた」は同じ睡眠にしない（間の記録が抜けているとみなす）．</summary>
    public const int PairMaxHours = 24;

    /// <summary>この時間内の「ねる」の言い直し・「おきた」の重複は 1 回として扱う．</summary>
    public const int RedoHours = 2;

    /// <summary>
    /// undo 行（「今のなし」）が戻せる記録の古さ．「今のなし」が効くのは記録から 60 分，
    /// 聞き返しに答えて記録した場合は行の時刻が元の発言の時刻で最大 20 分古い．
    /// </summary>
    private static readonly TimeSpan UndoWindow = TimeSpan.FromMinutes(80);

    /// <summary>
    /// okita 行のメモ「neru 07:10-11:40」の終わり（＝起きた時刻）．数字は半角だけを読む
    /// （Python 版の \d は全角の数字にも合うが，メモを書くのはこのソフトだけで，半角しか書かない）．
    /// </summary>
    [GeneratedRegex(@"[0-9]{1,2}:[0-9]{2}-([0-9]{1,2}):([0-9]{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex SpanEnd();

    /// <summary>
    /// 本人が記録した (時刻, "neru"｜"okita") を時刻順に（sleeplog.sleep_marks）．同じ時刻・同じ種類は 1 つ．
    /// <list type="bullet">
    /// <item>mood.csv の neru / okita（乗務のない日のぶんも含めて全部）</item>
    /// <item>events.log の sleep_at（時刻はメモの発言時刻），neru / okita（乗務のない日の free-day，後から足した late は行の時刻）</item>
    /// <item>乗務日の okita 行はメモの終わりの時刻が起きた時刻（メモに無ければ行の時刻）</item>
    /// <item>メモに時刻を持たない古い sleep_at 行: claude は行の時刻．phone は使わない（mood.csv が正）</item>
    /// <item>取り消し: undo 行（同じ乗務日の直前の同じ種類を戻す．80 分より古ければ何も戻さない．同じ分の iPhone の記録は残る）と，
    /// メモが clear の行（同じ時刻・同じ種類を消す．iPhone の分も）</item>
    /// <item>clear のあとの入れ直しは有効．iPhone 由来の行（メモが phone）は clear のあとに取り込まれても戻さない</item>
    /// <item>数えないもの: 自動の「起きた」（メモが auto）</item>
    /// </list>
    /// events.log が掴まれていて読めないときは StateBusyException（空として読むと，記録済みの睡眠が候補に出てしまう）．
    /// </summary>
    public static IReadOnlyList<(DateTime T, string Kind)> Marks(ShiftConfig cfg, Store store)
    {
        // 記録 → 出所の列（"phone" / "log"）．「今のなし」は log の 1 件だけ戻す
        var marks = new Dictionary<(DateTime T, string Kind), List<string>>();
        foreach (var (t, kind, _) in Phone.ReadMarks(cfg))
        {
            if (kind is "neru" or "okita")
            {
                Add(marks, (t, kind), "phone");
            }
        }
        var undoable = new List<(DateTime At, string Day, string Kind, (DateTime T, string Kind) Mark)>();   // 「今のなし」で戻せる記録
        var cleared = new HashSet<(DateTime T, string Kind)>();                                               // clear で消した（時刻, 種類）
        foreach (var line in store.EventLines())
        {
            var parts = line.Split('\t');
            if (parts.Length < 3 || TimeUtil.ParseIso(parts[0]) is not { } stamp)
            {
                continue;
            }
            var (day, kind, memo) = (parts[1], parts[2], parts.Length >= 4 ? parts[3] : "");
            var t = Floor(stamp);
            if (kind == "undo")
            {
                foreach (var what in memo.Split(','))
                {
                    Undo(marks, undoable, t, day, what);
                }
                continue;
            }
            (DateTime T, string Kind) mark;
            if (kind == "sleep_at")
            {
                if (Store.MemoTime(memo) is { } said)
                {
                    mark = (Floor(TimeUtil.ParseIso(said)!.Value), "neru");
                }
                else if (memo is "clear" or "phone")   // 値を消しただけの行／時刻を持たない古い iPhone の行
                {
                    continue;
                }
                else
                {
                    mark = (t, "neru");
                }
            }
            else if (kind is "neru" or "okita")
            {
                if (memo.StartsWith("clear", StringComparison.Ordinal))
                {
                    marks.Remove((t, kind));
                    cleared.Add((t, kind));
                    continue;
                }
                if (memo.StartsWith("auto", StringComparison.Ordinal))
                {
                    continue;
                }
                mark = (kind == "okita" && MemoEnd(memo, t) is { } end ? end : t, kind);
            }
            else
            {
                continue;
            }
            var phone = memo.StartsWith("phone", StringComparison.Ordinal);
            if (phone)
            {
                if (cleared.Contains(mark))
                {
                    continue;
                }
            }
            else
            {
                cleared.Remove(mark);
            }
            Add(marks, mark, phone ? "phone" : "log");
            if (!phone && !memo.StartsWith("late", StringComparison.Ordinal))   // iPhone の記録と後から足した記録は「今のなし」の対象外
            {
                undoable.Add((t, day, mark.Kind, mark));
            }
        }
        return Sorted(marks.Keys);
    }

    /// <summary>
    /// 記録の列をひと続きの睡眠に組む（sleeplog.sleep_sessions）．時刻順．
    /// <list type="bullet">
    /// <item>「ねる」のあと PairMaxHours 以内の最初の「おきた」と組む．超えていたら組まず，別々に残す</item>
    /// <item>片方しか無い記録は，もう片方を null にして残す</item>
    /// <item>「ねる」の言い直し（RedoHours 以内）は後のほうを採る．離れていれば前のほうは起きた時刻なしで残す</item>
    /// <item>「おきた」の重複（直前の「おきた」から RedoHours 以内で，間に「ねる」が無い）は最初の 1 回だけ</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<SleepSession> Sessions(IEnumerable<(DateTime T, string Kind)> marks)
    {
        var sessions = new List<SleepSession>();
        DateTime? open = null;
        DateTime? lastOkita = null;
        var pairMax = TimeSpan.FromHours(PairMaxHours);
        var redo = TimeSpan.FromHours(RedoHours);
        foreach (var (t, kind) in Sorted(marks))
        {
            if (kind == "neru")
            {
                if (open is { } prev && t - prev > redo)
                {
                    sessions.Add(new SleepSession(prev, null));
                }
                open = t;
            }
            else if (kind == "okita")
            {
                if (open is { } neru && t - neru <= pairMax)
                {
                    sessions.Add(new SleepSession(neru, t));
                    (open, lastOkita) = (null, t);
                    continue;
                }
                if (open is { } alone)
                {
                    sessions.Add(new SleepSession(alone, null));
                    open = null;
                }
                else if (lastOkita is { } last && t - last <= redo)
                {
                    continue;
                }
                sessions.Add(new SleepSession(null, t));
                lastOkita = t;
            }
        }
        if (open is { } rest)
        {
            sessions.Add(new SleepSession(rest, null));
        }
        return sessions;
    }

    /// <summary>秒を切り捨てる．</summary>
    internal static DateTime Floor(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0);

    private static (DateTime T, string Kind)[] Sorted(IEnumerable<(DateTime T, string Kind)> marks) =>
        [.. marks.OrderBy(m => m.T).ThenBy(m => m.Kind, StringComparer.Ordinal)];

    private static void Add(Dictionary<(DateTime T, string Kind), List<string>> marks, (DateTime T, string Kind) mark, string source)
    {
        if (!marks.TryGetValue(mark, out var sources))
        {
            marks[mark] = sources = [];
        }
        sources.Add(source);
    }

    /// <summary>
    /// undo 行の 1 語ぶん．同じ乗務日・同じ種類の直前の記録を 1 件だけ見て，UndoWindow 以内なら戻す
    /// （古ければ何も戻さない＝記録されなかった発言への「今のなし」で前の記録を消さない）．
    /// </summary>
    private static void Undo(Dictionary<(DateTime T, string Kind), List<string>> marks,
        List<(DateTime At, string Day, string Kind, (DateTime T, string Kind) Mark)> undoable, DateTime t, string day, string what)
    {
        for (var i = undoable.Count - 1; i >= 0; i--)
        {
            if (undoable[i].Day != day || undoable[i].Kind != what)
            {
                continue;
            }
            var age = t - undoable[i].At;
            if (age >= TimeSpan.Zero && age <= UndoWindow)
            {
                var mark = undoable[i].Mark;
                undoable.RemoveAt(i);
                if (marks.TryGetValue(mark, out var sources))
                {
                    sources.Remove("log");   // 戻すのは記録した分だけ．同じ分の iPhone の記録（phone）は残す
                    if (sources.Count == 0)
                    {
                        marks.Remove(mark);
                    }
                }
            }
            return;   // 見るのは直前の 1 件だけ
        }
    }

    /// <summary>okita 行のメモの終わりの時刻（行の時刻 t の日付で．t より後になるなら前の日）．メモに無い・時刻として変なら null．</summary>
    private static DateTime? MemoEnd(string memo, DateTime t)
    {
        var m = SpanEnd().Match(memo);
        if (!m.Success)
        {
            return null;
        }
        var hour = int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
        var minute = int.Parse(m.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
        if (hour > 23 || minute > 59)
        {
            return null;
        }
        var end = new DateTime(t.Year, t.Month, t.Day, hour, minute, 0);
        return end <= t ? end : end.AddDays(-1);   // 記録が日をまたいだら前の日
    }
}
