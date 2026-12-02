using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Shiftlock.Core;

namespace Shiftlock.App;

/// <summary>
/// 「睡眠」のページ: PC を触っていなかった時間（寝てたかもしれない時間）を並べ，本人が選んだものだけを睡眠の記録にする．
/// 1 件ごとに「睡眠にする」「時刻を直す」「ちがう」．押し間違いは返事の横の「取り消す」で戻す．
/// Core の処理（SleepCandidates の List・Accept・Dismiss・Undo）を呼ぶだけで，判断は持たない．
/// 自動では何も記録しない．通知も出さない（出すのはこのページと，メニューの件数だけ）．
/// </summary>
public sealed partial class SleepPage : UserControl
{
    /// <summary>ボタンを押してから次に押せるようになるまでの最短の時間（二度押しで同じ答えを 2 回書かないため）．</summary>
    private static readonly TimeSpan PressHold = TimeSpan.FromMilliseconds(700);

    /// <summary>直前に成功した答え（「取り消す」の相手）．Added は「睡眠にする」が足した記録（「ちがう」なら空）．</summary>
    private sealed record UndoMemo((DateTime S, DateTime E) Piece, IReadOnlyList<(DateTime T, string Kind)> Added);

    private Messages _m = Messages.Load(null);
    private Store? _store;

    /// <summary>答え・取り消しの処理中か．</summary>
    private bool _busy;

    /// <summary>「時刻を直す」の小窓が開いているか（開いている間は行を作り直さない．選びかけの時刻が消えるため）．</summary>
    private bool _editing;

    /// <summary>小窓が開いている間に来た読み直し（閉じたら反映する）．</summary>
    private (ShiftConfig Cfg, Store Store, DateTime Now)? _pending;

    /// <summary>候補の計算中か（計算は裏で行う．見張りの記録を読むのに数十 ms かかるため）．</summary>
    private bool _loading;

    /// <summary>計算中に来た読み直し（終わったら，いちばん新しいものでもう一度計算する）．</summary>
    private (ShiftConfig Cfg, Store Store, DateTime Now)? _next;

    /// <summary>いま並べている候補と，そのときの言語（同じなら行を作り直さない．フォーカスが飛ぶため）．</summary>
    private List<SleepCandidate>? _shown;
    private string? _shownLang;

    /// <summary>行のボタン（処理中は全部押せなくする）．</summary>
    private readonly List<Button> _buttons = [];

    private UndoMemo? _undo;

    public SleepPage()
    {
        InitializeComponent();
    }

    /// <summary>shifts.json の場所．押したときに読み直す（開いたままの古い設定で判断しない）．</summary>
    public string ShiftsJson { get; set; } = "";

    /// <summary>答えを書いたあと（ウィンドウに全体の読み直しを頼む）．</summary>
    public event Action? Changed;

    /// <summary>候補の件数が分かったとき（メニューの印に使う）．読めなかったときは呼ばない（前のまま）．</summary>
    public event Action<int>? CountChanged;

    /// <summary>設定を読めたときの表示．候補は裏で計算し，終わったら行と件数を出す．</summary>
    public void Show(ShiftConfig cfg, Store store, DateTime now)
    {
        if (_editing)
        {
            _pending = (cfg, store, now);
            return;
        }
        _m = cfg.Msg;
        _store = store;
        Body.Visibility = Visibility.Visible;
        ListTitle.Text = _m["APP_SLEEP_TITLE"];
        ListHint.Text = _m["APP_SLEEP_HINT"];
        UndoButton.Content = _m["APP_BTN_UNDO"];
        ShowButtons();
        Load(cfg, store, now);
    }

    /// <summary>設定が無い・読めないとき（知らせはウィンドウが出す）．</summary>
    public void Clear()
    {
        _pending = null;
        _next = null;
        _store = null;
        _shown = null;
        _undo = null;
        _buttons.Clear();
        Rows.Children.Clear();
        Body.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 候補を裏で計算して出す．計算中に次の読み直しが来たら，終わってからいちばん新しいものでやり直す（計算を重ねて走らせない）．
    /// 記録のファイルをいま読めなかったら，前の行のままにして次の読み直しでやり直す．
    /// </summary>
    private async void Load(ShiftConfig cfg, Store store, DateTime now)
    {
        if (_loading)
        {
            _next = (cfg, store, now);
            return;
        }
        _loading = true;
        try
        {
            while (true)
            {
                var undo = _undo;
                (IReadOnlyList<SleepCandidate> List, bool Answered)? got = null;
                try
                {
                    var (c, s, t) = (cfg, store, now);
                    got = await Task.Run(() => (SleepCandidates.List(c, s, t),
                        undo is null || SleepCandidates.Answered(s).Contains(undo.Piece)));
                }
                catch (Exception)
                {
                    // 記録のファイルをいま読めなかった
                }
                if (_next is { } newer)
                {
                    _next = null;
                    (cfg, store, now) = newer;
                    continue;
                }
                if (got is { } g)
                {
                    Apply(cfg, store, now, g.List, undo, g.Answered);
                }
                return;
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private void Apply(ShiftConfig cfg, Store store, DateTime now, IReadOnlyList<SleepCandidate> list, UndoMemo? checkedUndo, bool answered)
    {
        if (!ReferenceEquals(_store, store))
        {
            return;   // 計算している間に設定が読めなくなった（Clear 済み）
        }
        if (_editing)
        {
            _pending = (cfg, store, now);
            return;
        }
        if (!answered && ReferenceEquals(_undo, checkedUndo))
        {
            _undo = null;   // 覚えていた答えが，ほかの書き手にもう取り消されている
        }
        if (_shown is null || _shownLang != _m.Lang || !_shown.SequenceEqual(list))
        {
            _shown = [.. list];
            _shownLang = _m.Lang;
            _buttons.Clear();
            Rows.Children.Clear();
            foreach (var c in list)
            {
                Rows.Children.Add(Row(c));
            }
            if (list.Count == 0)
            {
                Rows.Children.Add(new TextBlock
                {
                    Text = _m["APP_SLEEP_NONE"],
                    Foreground = Resource<Brush>("TextFillColorSecondaryBrush"),
                });
            }
        }
        ShowButtons();
        CountChanged?.Invoke(list.Count);
    }

    /// <summary>"12/09(水) 23:20"．</summary>
    private static string When(DateTime t) => $"{Snapshot.DateLabel(DateOnly.FromDateTime(t))} {TimeUtil.Fmt(t)}";

    /// <summary>
    /// 1 件ぶん: 上に時刻と長さ，下に 睡眠にする・時刻を直す・ちがう（3 つとも同じ見た目）．
    /// 24 時間を超える候補は「睡眠にする」を出さず，時刻を直すよう一言添える．
    /// </summary>
    private StackPanel Row(SleepCandidate c)
    {
        var piece = (c.PieceStart, c.PieceEnd);
        var label = _m.Format("APP_SLEEP_ROW",
            ("start", When(c.Start)),
            ("end", c.End.Date == c.Start.Date ? TimeUtil.Fmt(c.End) : When(c.End)),
            ("dur", TimeUtil.FmtDur(c.End - c.Start, _m)));
        var row = new StackPanel { Spacing = 6 };
        row.Children.Add(new TextBlock
        {
            Text = label,
            Style = Resource<Style>("BodyStrongTextBlockStyle"),
            TextWrapping = TextWrapping.Wrap,
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (!c.TooLong)
        {
            Add("APP_BTN_SLEEP_YES").Click += (_, _) => Run(piece, isUndo: false, (cfg, store, now) =>
                SleepCandidates.Accept(cfg, store, cfg.Msg, now, piece, c.Start, c.End, Records.Via));
        }
        Add("APP_BTN_SLEEP_EDIT").Flyout = EditFlyout(c);
        Add("APP_BTN_SLEEP_NO").Click += (_, _) => Run(piece, isUndo: false, (cfg, store, now) =>
            SleepCandidates.Dismiss(cfg, store, cfg.Msg, now, piece, Records.Via));
        row.Children.Add(buttons);
        if (c.TooLong)
        {
            row.Children.Add(new TextBlock
            {
                Text = _m.Format("APP_SLEEP_TOO_LONG", ("hours", SleepLog.PairMaxHours)),
                Style = Resource<Style>("CaptionTextBlockStyle"),
                Foreground = Resource<Brush>("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        return row;

        Button Add(string key)
        {
            var b = new Button { Content = _m[key], IsEnabled = !_busy };
            AutomationProperties.SetName(b, label + " " + _m[key]);
            buttons.Children.Add(b);
            _buttons.Add(b);
            return b;
        }
    }

    /// <summary>「時刻を直す」の小窓．開いている間は行を作り直さず，閉じたときに溜まっていた読み直しを反映する．</summary>
    private Flyout EditFlyout(SleepCandidate c)
    {
        var flyout = new Flyout();
        flyout.Opening += (_, _) =>
        {
            _editing = true;
            flyout.Content = Editor(c, flyout);
        };
        flyout.Closed += (_, _) =>
        {
            _editing = false;
            if (_pending is { } p)
            {
                _pending = null;
                Show(p.Cfg, p.Store, p.Now);
            }
        };
        return flyout;
    }

    /// <summary>
    /// 小窓の中身: 選べる範囲，寝た・起きた のそれぞれに日付（かけらに含まれる日）と時刻（24 時間表示・1 分刻み），「睡眠にする」．
    /// 記録できない組み合わせ（範囲の外・逆・24 時間を超える）の間は「睡眠にする」を押せない．
    /// 押せるかは Core（SleepCandidates.CanRecord）に聞く．最後の判断は押したときに Core の Accept がする．
    /// </summary>
    private StackPanel Editor(SleepCandidate c, Flyout flyout)
    {
        var piece = (c.PieceStart, c.PieceEnd);
        var days = new List<DateOnly>();
        for (var d = DateOnly.FromDateTime(c.PieceStart); d <= DateOnly.FromDateTime(c.PieceEnd); d = d.AddDays(1))
        {
            days.Add(d);
        }
        var labels = days.Select(Snapshot.DateLabel).ToList();

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = _m.Format("APP_SLEEP_EDIT_RANGE", ("start", When(c.PieceStart)), ("end", When(c.PieceEnd))),
            Style = Resource<Style>("CaptionTextBlockStyle"),
            Foreground = Resource<Brush>("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        var ok = new Button { Content = _m["APP_BTN_SLEEP_YES"] };
        // Check が 4 つとも見るので，先に宣言しておく（選び直しのたびに Check を呼ぶ）
        ComboBox? startDay = null, endDay = null;
        TimePicker? startTime = null, endTime = null;
        (startDay, startTime) = Pick("APP_SLEEP_EDIT_START", c.Start);
        (endDay, endTime) = Pick("APP_SLEEP_EDIT_END", c.End);
        panel.Children.Add(ok);
        ok.Click += (_, _) =>
        {
            if (Value(startDay, startTime) is { } s && Value(endDay, endTime) is { } e)
            {
                flyout.Hide();
                Run(piece, isUndo: false, (cfg, store, now) =>
                    SleepCandidates.Accept(cfg, store, cfg.Msg, now, piece, s, e, Records.Via));
            }
        };
        Check();
        return panel;

        (ComboBox Day, TimePicker Time) Pick(string key, DateTime initial)
        {
            var day = new ComboBox
            {
                Header = _m[key],
                ItemsSource = labels,
                SelectedIndex = days.IndexOf(DateOnly.FromDateTime(initial)),
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            var time = new TimePicker
            {
                ClockIdentifier = "24HourClock",
                MinuteIncrement = 1,
                SelectedTime = initial.TimeOfDay,
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            AutomationProperties.SetName(time, _m[key]);
            day.SelectionChanged += (_, _) => Check();
            time.SelectedTimeChanged += (_, _) => Check();
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(day);
            line.Children.Add(time);
            panel.Children.Add(line);
            return (day, time);
        }

        DateTime? Value(ComboBox? day, TimePicker? time) =>
            day is { SelectedIndex: >= 0 } && time?.SelectedTime is { } t
                ? days[day.SelectedIndex].ToDateTime(new TimeOnly(t.Hours, t.Minutes))
                : null;

        void Check() =>
            ok.IsEnabled = Value(startDay, startTime) is { } s && Value(endDay, endTime) is { } e
                && SleepCandidates.CanRecord(c, s, e);
    }

    // ---- ボタン ----

    private void OnUndo(object sender, RoutedEventArgs e)
    {
        if (_undo is { } memo)
        {
            // 覚えている答えだけを戻す（消すのは，その答えが足した記録だけ）
            Run(memo.Piece, isUndo: true, (cfg, store, now) =>
                SleepCandidates.Undo(cfg, store, cfg.Msg, now, memo.Piece, memo.Added, Records.Via));
        }
    }

    /// <summary>
    /// 答え・取り消しを 1 つ実行する．終わるまで（少なくとも PressHold の間）ボタンを全部押せなくし，
    /// 返事を結果の行に出して読み直しを頼む．「取り消す」は，直前の答えが成功したときにだけ付ける．
    /// </summary>
    private async void Run((DateTime S, DateTime E) piece, bool isUndo, Func<ShiftConfig, Store, DateTime, SleepAnswer> work)
    {
        if (_busy || _store is not { } store)
        {
            return;
        }
        _busy = true;
        ShowButtons();
        var hold = Task.Delay(PressHold);
        var m = _m;
        var path = ShiftsJson;
        try
        {
            try
            {
                var r = await Task.Run(() => work(ShiftConfig.Load(path), store, DateTime.Now));
                ResultText.Text = r.Text;
                _undo = r.Ok && !isUndo ? new UndoMemo(piece, r.Added) : null;
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or ConfigException)
            {
                // 押した瞬間に設定が消えた・壊れた．読み直しがその状態を出す
            }
            catch (Exception)
            {
                // 黙って何も起きなかったように見せない．取り消しが書けなかっただけなら，もう一度押せるように覚えたままにする
                ResultText.Text = m["APP_STATE_BUSY"];
                if (!isUndo)
                {
                    _undo = null;
                }
            }
            Changed?.Invoke();
            await hold;
        }
        finally
        {
            _busy = false;
            ShowButtons();
        }
    }

    /// <summary>押せるか・出すかを今の状態に合わせる．</summary>
    private void ShowButtons()
    {
        var enabled = !_busy && _store is not null;
        UndoButton.IsEnabled = enabled;
        foreach (var b in _buttons)
        {
            b.IsEnabled = enabled;
        }
        UndoButton.Visibility = _undo is null ? Visibility.Collapsed : Visibility.Visible;
        ResultRow.Visibility = ResultText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static T Resource<T>(string key) => (T)Application.Current.Resources[key];
}
