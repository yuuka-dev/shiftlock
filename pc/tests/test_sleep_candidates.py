"""睡眠の候補（PC の無操作から「寝てたかもしれない時間」を出し、本人が選んだものだけ睡眠の記録にする）。issue #22。
- candidate_settings: 設定（最短の長さ・さかのぼる日数）の読み方
- shift_states / away_intervals: 乗務の外出区間（レポートと同じ計算）
- _gaps_from_ticks(keep_holes=True): 見張りの記録の穴（電源オフ・スリープ）を無操作として続ける
- sleep_candidates: 候補の一覧（外出・no_sleep・プロンプト・記録済みの睡眠・答え済みを引く）
- accept_candidate / dismiss_candidate / undo_candidate: 答える（書くのは events.log だけ）"""
from __future__ import annotations

import json
import sys
import tempfile
from datetime import datetime, timedelta
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))
import shiftlock as sl
import shiftlock.i18n as M

SRC = ROOT / "shifts.example.json"


def dt(s): return datetime.strptime(s, "%Y-%m-%d %H:%M")


def env(days=None, **over):
    t = Path(tempfile.mkdtemp())
    cfg = json.loads(SRC.read_text(encoding="utf-8")); cfg.update(over)
    cfg.pop("mood_file", None)   # 見本のパスは実在しないので外す
    (t / "shifts.json").write_text(json.dumps(cfg, ensure_ascii=False), encoding="utf-8")
    (t / "days.json").write_text(json.dumps(days or {}, ensure_ascii=False), encoding="utf-8")
    return t / "shifts.json", sl.load_config(t / "shifts.json")


def free_env(**over):
    """乗務なし・no_sleep なし・標準語（見本の設定には火・木の no_sleep があるので必ず空にする）"""
    return env(**{"work_weekdays": [], "no_sleep": [], "lang": "ja", **over})


def _st(cp):
    p = cp.parent / "state.json"
    return json.loads(p.read_text(encoding="utf-8")).get("shifts", {}) if p.exists() else {}


def _events(cp):
    p = cp.parent / "events.log"
    return [ln.split("\t") for ln in p.read_text(encoding="utf-8").splitlines()] if p.exists() else []


def _tick(store, when, idle, game=0):
    sl.log_append(store, "pc", dt(when), {"idle": idle, "game": game})


def _rows(*rows):
    return [{"_t": dt(t), "idle": idle, "game": game} for t, idle, game in rows]


# ---------------------------------------------------------------- 設定

def test_settings_defaults_and_broken_values():
    _, cfg = env()
    assert sl.candidate_settings(cfg) == (timedelta(hours=2), 7)
    for bad in ("長め", 0, -1, float("inf"), float("nan"), None):
        _, c = env(sleep_candidates={"min_hours": bad, "lookback_days": bad})
        assert sl.candidate_settings(c) == (timedelta(hours=2), 7)
    _, c = env(sleep_candidates={"min_hours": 1.5, "lookback_days": 3})
    assert sl.candidate_settings(c) == (timedelta(hours=1.5), 3)


def test_settings_huge_min_hours_is_capped():
    """有限だが大きすぎる min_hours（timedelta にできない値）でも落ちない。上限（366 日ぶん）に丸める＝候補は実質出ない"""
    for huge in (1e308, 10 ** 12, 24 * 366 + 1):
        cp, c = free_env(sleep_candidates={"min_hours": huge})
        assert sl.candidate_settings(c) == (timedelta(hours=24 * 366), 7)
        store = sl.Store(cp)
        _tick(store, "2026-11-30 23:20", 0); _tick(store, "2026-12-01 07:12", 120)
        assert sl.sleep_candidates(c, store, dt("2026-12-01 07:30")) == []
    _, c = free_env(sleep_candidates={"min_hours": 24 * 366})
    assert sl.candidate_settings(c)[0] == timedelta(hours=24 * 366)


def test_settings_lookback_is_clamped():
    _, c = env(sleep_candidates={"lookback_days": 10000})
    assert sl.candidate_settings(c)[1] == 31
    _, c = env(sleep_candidates={"lookback_days": 20}, retention={"days_keep": 60, "log_keep_days": 10, "events_keep_days": 365})
    assert sl.candidate_settings(c)[1] == 10


# ---------------------------------------------------------------- 乗務の外出区間

def test_away_intervals_use_departure_and_kitaku():
    cp, cfg = env()                       # 既定の曜日（月〜土が乗務）
    store = sl.Store(cp)
    sl.log_append(store, "pc", dt("2026-11-01 00:05"), {"idle": 0, "game": 0})   # 記録開始日
    store.set_shift_status("2026-11-05", "worked", dt("2026-11-05 19:00"), "shuppatsu")
    sl.set_mark(store, "2026-11-05", "kitaku", dt("2026-11-06 08:00"), dt("2026-11-06 08:00"), "claude")
    now = dt("2026-11-06 12:00")
    plans = {p.day: p for p in sl.plans(cfg, now.date(), back=3, fwd=0)}
    states = sl.shift_states(cfg, store, now, plans)
    assert states["2026-11-05"] == "worked"
    assert (dt("2026-11-05 19:00"), dt("2026-11-06 08:00")) in sl.away_intervals(cfg, store, plans, states)


def test_away_intervals_fall_back_to_plan_times():
    """『行ってきます』『ただいま』が無い乗務は 出発目安〜翌朝 shift_end_earliest。休み・これからの乗務は外出にしない"""
    cp, cfg = env()
    store = sl.Store(cp)
    sl.log_append(store, "pc", dt("2026-11-01 00:05"), {"idle": 0, "game": 0})
    store.set_shift_status("2026-11-04", "yasumi", dt("2026-11-04 12:00"), "")
    now = dt("2026-11-06 12:00")                                     # 11/06（金）の乗務はまだ始まっていない
    plans = {p.day: p for p in sl.plans(cfg, now.date(), back=2, fwd=0)}
    states = sl.shift_states(cfg, store, now, plans)
    assert (states["2026-11-04"], states["2026-11-05"], states["2026-11-06"]) == ("yasumi", "unconfirmed", "planned")
    assert sl.away_intervals(cfg, store, plans, states) == [(dt("2026-11-05 18:30"), dt("2026-11-06 07:00"))]


# ---------------------------------------------------------------- 無操作区間（記録の穴を無操作として続ける）

def test_hole_continues_span_when_keep_holes():
    rows = _rows(("2026-11-30 23:15", 0, 0), ("2026-11-30 23:20", 0, 0),      # 23:20 が最後の入力。このあと電源を切る
                 ("2026-12-01 07:12", 120, 0))                                # 07:10 に入力
    assert sl._gaps_from_ticks(rows, keep_holes=True) == [(dt("2026-11-30 23:20"), dt("2026-12-01 07:10"))]
    assert sl._gaps_from_ticks(rows) == []                                    # 今までの動き（穴は区間にしない）


def test_hole_after_idle_ticks_keeps_original_start():
    rows = _rows(("2026-11-30 23:20", 0, 0), ("2026-11-30 23:25", 300, 0), ("2026-11-30 23:30", 600, 0),
                 ("2026-12-01 07:12", 120, 0))
    assert sl._gaps_from_ticks(rows, keep_holes=True) == [(dt("2026-11-30 23:20"), dt("2026-12-01 07:10"))]


def test_input_inside_hole_splits_span():
    # 穴の中（見張りが止まっていた間）の 03:00 に入力があり、そのあとまた無操作
    rows = _rows(("2026-11-30 23:20", 0, 0), ("2026-12-01 05:00", 7200, 0), ("2026-12-01 08:02", 120, 0))
    assert sl._gaps_from_ticks(rows, keep_holes=True) == [
        (dt("2026-11-30 23:20"), dt("2026-12-01 03:00")), (dt("2026-12-01 03:00"), dt("2026-12-01 08:00"))]


def test_open_tail_ends_at_last_tick():
    rows = _rows(("2026-11-30 23:20", 0, 0), ("2026-12-01 07:00", 27600, 0))
    assert sl._gaps_from_ticks(rows, keep_holes=True) == [(dt("2026-11-30 23:20"), dt("2026-12-01 07:00"))]


def test_game_left_running_rolls_back_to_last_input():
    # ゲームを起動したまま 180 分入力なし → 最後の入力まで遡る（issue #24 と同じ）。穴をまたいでも同じ
    rows = _rows(("2026-11-30 23:00", 0, 1), ("2026-11-30 23:05", 300, 1), ("2026-12-01 06:00", 25200, 1),
                 ("2026-12-01 07:02", 120, 1))
    got = sl._gaps_from_ticks(rows, game_idle=timedelta(minutes=180), keep_holes=True)
    assert got == [(dt("2026-11-30 23:00"), dt("2026-12-01 07:02"))]          # 終わりはゲーム中なので行の時刻


def test_ticks_out_of_order_or_bad_idle_do_not_crash():
    rows = _rows(("2026-12-01 07:00", 0, 0), ("2026-12-01 06:00", 0, 0), ("2026-12-01 09:30", -5, 0))
    for s, e in sl._gaps_from_ticks(rows, keep_holes=True):
        assert s <= e
    rows = _rows(("2026-12-01 01:00", "こわれた", 0), ("2026-12-01 01:05", None, 0), ("2026-12-01 05:00", float("nan"), 0),
                 ("2026-12-01 09:00", float("inf"), 0), ("2026-12-01 09:05", 10 ** 400, 0))
    for keep in (False, True):
        for s, e in sl._gaps_from_ticks(rows, keep_holes=keep):
            assert s <= e


def test_keep_holes_false_is_unchanged():
    """keep_holes を付けない呼び方（レポート）は今までどおり: 穴で区間を打ち切り、穴の前後はつながない"""
    rows = _rows(("2026-11-30 22:00", 0, 0), ("2026-11-30 22:05", 300, 0), ("2026-11-30 22:10", 600, 0),
                 ("2026-12-01 07:00", 32400, 0), ("2026-12-01 07:05", 60, 0))
    assert sl._gaps_from_ticks(rows) == [(dt("2026-11-30 22:00"), dt("2026-11-30 22:10")),
                                         (dt("2026-11-30 22:00"), dt("2026-12-01 07:04"))]


# ---------------------------------------------------------------- 候補の一覧

NOW = "2026-12-01 07:30"


def _overnight(store):                       # 23:20 が最後の入力 → 電源を切る → 07:10 に入力
    for hm in ("23:10", "23:15", "23:20"):
        _tick(store, f"2026-11-30 {hm}", 0)
    _tick(store, "2026-12-01 07:12", 120)


def C(s, e, ps=None, pe=None, long=False):
    return {"start": dt(s), "end": dt(e), "piece_start": dt(ps or s), "piece_end": dt(pe or e), "too_long": long}


def test_pc_off_overnight_is_a_candidate():
    cp, cfg = free_env(); store = sl.Store(cp); _overnight(store)
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == [C("2026-11-30 23:20", "2026-12-01 07:10")]
    assert sl.candidate_pieces(cfg, store, dt(NOW)) == [(dt("2026-11-30 23:20"), dt("2026-12-01 07:10"))]
    assert _st(cp) == {}                                           # 乗務の状態（state.json の shifts）は触らない


def test_lone_neru_inside_piece_moves_start():
    cp, cfg = free_env(); store = sl.Store(cp); _overnight(store)
    store.log_event("-", "neru", dt("2026-11-30 23:30"), "free-day")
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == [
        C("2026-11-30 23:30", "2026-12-01 07:10", ps="2026-11-30 23:20")]


def test_lone_okita_inside_piece_moves_end():
    cp, cfg = free_env(); store = sl.Store(cp); _overnight(store)
    store.log_event("-", "okita", dt("2026-12-01 06:40"), "free-day")
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == [
        C("2026-11-30 23:20", "2026-12-01 06:40", pe="2026-12-01 07:10")]


def test_lone_marks_outside_piece_are_ignored():
    cp, cfg = free_env(); store = sl.Store(cp); _overnight(store)
    store.log_event("-", "neru", dt("2026-11-30 23:00"), "free-day")    # かけらより前
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == [C("2026-11-30 23:20", "2026-12-01 07:10")]
    cp, cfg = free_env(); store = sl.Store(cp); _overnight(store)
    store.log_event("-", "okita", dt("2026-12-01 07:20"), "free-day")   # かけらより後
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == [C("2026-11-30 23:20", "2026-12-01 07:10")]
    # 両方あれば 23:00〜07:20 の睡眠として組になり、候補はその中に入るので出ない
    store.log_event("-", "neru", dt("2026-11-30 23:00"), "free-day")
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == []


def test_paired_sleep_is_subtracted():
    cp, cfg = free_env(); store = sl.Store(cp); _overnight(store)
    store.log_event("-", "neru", dt("2026-11-30 23:30"), "free-day")
    store.log_event("-", "okita", dt("2026-12-01 07:00"), "free-day")
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == []          # 残りは 10 分と 10 分


def test_prompt_cuts_the_span():
    cp, cfg = free_env(); store = sl.Store(cp)
    _tick(store, "2026-11-30 13:00", 0); _tick(store, "2026-11-30 18:32", 120)
    sl.log_append(store, "claude", dt("2026-11-30 15:30"), {"k": "p"})
    assert sl.sleep_candidates(cfg, store, dt("2026-11-30 19:00")) == [
        C("2026-11-30 15:31", "2026-11-30 18:30"), C("2026-11-30 13:00", "2026-11-30 15:30")]
    # 14:00 のプロンプトなら 13:00〜14:00 は 2 時間未満で出ない
    cp, cfg = free_env(); store = sl.Store(cp)
    _tick(store, "2026-11-30 13:00", 0); _tick(store, "2026-11-30 18:32", 120)
    sl.log_append(store, "claude", dt("2026-11-30 14:00"), {"k": "p"})
    assert sl.sleep_candidates(cfg, store, dt("2026-11-30 19:00")) == [C("2026-11-30 14:01", "2026-11-30 18:30")]


def test_shift_outing_is_not_a_candidate():
    cp, cfg = env(no_sleep=[], work_weekdays=["thu"]); store = sl.Store(cp)   # 2026-11-05（木）は乗務
    for hm in ("18:40", "18:45", "18:50"):                         # 記録開始日は 11/05（これより前の行を置くと、そこからの穴が候補になる）
        _tick(store, f"2026-11-05 {hm}", 0)
    _tick(store, "2026-11-06 08:07", 120)
    store.set_shift_status("2026-11-05", "worked", dt("2026-11-05 19:00"), "shuppatsu")
    sl.set_mark(store, "2026-11-05", "kitaku", dt("2026-11-06 08:00"), dt("2026-11-06 08:00"), "claude")
    assert sl.sleep_candidates(cfg, store, dt("2026-11-06 09:00")) == []


def test_no_sleep_window_cuts_the_span():
    cp, cfg = free_env(no_sleep=[{"date": "2026-11-30", "from": "10:00", "to": "11:00", "label": "訪問"}])
    store = sl.Store(cp)
    _tick(store, "2026-11-30 07:00", 0); _tick(store, "2026-11-30 15:02", 120)
    assert sl.sleep_candidates(cfg, store, dt("2026-11-30 16:00")) == [
        C("2026-11-30 11:00", "2026-11-30 15:00"), C("2026-11-30 07:00", "2026-11-30 10:00")]


def test_three_days_off_is_too_long():
    cp, cfg = free_env(); store = sl.Store(cp)
    _tick(store, "2026-11-27 22:00", 0); _tick(store, "2026-11-30 22:02", 120)
    assert sl.sleep_candidates(cfg, store, dt("2026-11-30 23:00")) == [
        C("2026-11-27 22:00", "2026-11-30 22:00", long=True)]


def test_threshold_and_lookback():
    cp, cfg = free_env(sleep_candidates={"min_hours": 8}); store = sl.Store(cp); _overnight(store)
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == []          # 7 時間 50 分 < 8 時間
    cp, cfg = free_env(); store = sl.Store(cp); _overnight(store)
    assert sl.sleep_candidates(cfg, store, dt("2026-12-09 12:00")) == []   # 終わりが窓（12/02 0:00〜）より前


def test_times_are_floored_to_minutes_and_open_tail_is_listed():
    cp, cfg = free_env(); store = sl.Store(cp)
    sl.log_append(store, "pc", datetime(2026, 11, 30, 23, 20, 40), {"idle": 5, "game": 0})      # 最後の入力は 23:20:35
    sl.log_append(store, "pc", datetime(2026, 12, 1, 7, 10, 50), {"idle": 28200, "game": 0})    # まだ触っていない（起きてすぐ画面を開いた）
    assert sl.sleep_candidates(cfg, store, datetime(2026, 12, 1, 7, 11, 30)) == [C("2026-11-30 23:20", "2026-12-01 07:10")]


def test_answered_pieces_and_broken_lines():
    cp, cfg = free_env(); store = sl.Store(cp); _overnight(store)
    P = "2026-11-30T23:20/2026-12-01T07:10"
    for memo in ("yes", "no こわれた app", "maybe " + P + " app", "no 2026-13-40T99:99/2026-12-01T07:10 app",
                 "no 2026-12-01T07:10/2026-11-30T23:20 app", "no 2026-11-30/2026-12-01 app", "",
                 "no " + P, "yes " + P):                           # 出所が無い行も形が違う（data-format.md の形は 3 語）
        store.log_event("-", "sleep_cand", dt(NOW), memo)          # 壊れた行は無視
    assert sl.answered_pieces(store) == []
    assert len(sl.sleep_candidates(cfg, store, dt(NOW))) == 1
    store.log_event("-", "sleep_cand", dt(NOW), f"no {P} app")
    assert sl.answered_pieces(store) == [(dt("2026-11-30 23:20"), dt("2026-12-01 07:10"))]
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == []
    store.log_event("-", "sleep_cand", dt(NOW), f"undo {P} app")
    assert sl.answered_pieces(store) == []
    assert len(sl.sleep_candidates(cfg, store, dt(NOW))) == 1


def test_empty_folder_has_no_candidates():
    cp, cfg = free_env(); store = sl.Store(cp)          # log/ も events.log も無い
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == []
    assert sl.answered_pieces(store) == []
    assert not (cp.parent / "state.json").exists() and not (cp.parent / "events.log").exists()


# ---------------------------------------------------------------- 答える（睡眠にする・ちがう・取り消す）

PIECE = (dt("2026-11-30 23:20"), dt("2026-12-01 07:10"))


def _setup():
    cp, cfg = free_env(); store = sl.Store(cp); _overnight(store)
    return cp, cfg, store


def test_accept_writes_neru_okita_and_answer():
    cp, cfg, store = _setup()
    ok, text, added = sl.accept_candidate(cfg, store, dt(NOW), PIECE, *PIECE)
    assert ok and added == [(PIECE[0], "neru"), (PIECE[1], "okita")]
    assert text == M.SLEEPCAND_RECORDED.format(start="11/30 23:20", end="07:10", dur=sl.fmt_dur(timedelta(hours=7, minutes=50)))
    assert _events(cp) == [["2026-11-30T23:20", "-", "neru", "late app"], ["2026-12-01T07:10", "-", "okita", "late app"],
                           ["2026-12-01T07:30", "-", "sleep_cand", "yes 2026-11-30T23:20/2026-12-01T07:10 app"]]
    assert sl.sleep_sessions(sl.sleep_marks(cfg, store)) == [{"neru": PIECE[0], "okita": PIECE[1]}]
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == []
    assert _st(cp) == {}                                           # 乗務の状態（state.json の shifts）は触らない


def test_accept_with_existing_lone_neru_adds_only_okita():
    cp, cfg, store = _setup()
    store.log_event("-", "neru", dt("2026-11-30 23:30"), "free-day")
    ok, _, added = sl.accept_candidate(cfg, store, dt(NOW), PIECE, dt("2026-11-30 23:30"), PIECE[1])
    assert ok and added == [(PIECE[1], "okita")]


def test_accept_edited_times_leave_no_remnant():
    cp, cfg, store = _setup()
    ok, text, _ = sl.accept_candidate(cfg, store, dt(NOW), PIECE, dt("2026-12-01 02:00"), dt("2026-12-01 07:00"))
    assert ok and text == M.SLEEPCAND_RECORDED.format(start="12/01 02:00", end="07:00", dur=sl.fmt_dur(timedelta(hours=5)))
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == []          # 23:20〜02:00 の残りを再び出さない


def test_accept_reports_when_marks_do_not_pair_as_shown():
    """後ろに『ねる』の記録（2 時間以内）があると、言い直しの決まりで後のほうが採られ、足した寝た時刻は組にならない
    → 組にならなかったと正直に返す"""
    cp, cfg, store = _setup()
    store.log_event("-", "neru", dt("2026-12-01 00:30"), "free-day")        # かけらの中の「寝た時刻だけ」
    ok, text, added = sl.accept_candidate(cfg, store, dt(NOW), PIECE, PIECE[0], PIECE[1])   # 画面の既定（00:30〜）を 23:20 に直した
    assert ok and added == [(PIECE[0], "neru"), (PIECE[1], "okita")]
    assert text == M.SLEEPCAND_RECORDED_SINGLE.format(start="11/30 23:20", end="07:10")


def test_accept_refusals_write_nothing():
    cp, cfg, store = _setup()
    rng = M.SLEEPCAND_BAD_RANGE.format(start="11/30 23:20", end="07:10")
    cases = [((PIECE[0], PIECE[1] + timedelta(minutes=1)), PIECE[0], PIECE[1], M.SLEEPCAND_STALE),
             (PIECE, PIECE[0] - timedelta(minutes=1), PIECE[1], rng),       # 範囲の外
             (PIECE, PIECE[0], PIECE[1] + timedelta(minutes=1), rng),
             (PIECE, PIECE[1], PIECE[0], rng),                              # 開始が終わりより後
             (PIECE, PIECE[0], PIECE[0], rng)]                              # 長さ 0
    for piece, s, e, want in cases:
        assert sl.accept_candidate(cfg, store, dt(NOW), piece, s, e) == (False, want, [])
    assert _events(cp) == []


def test_accept_too_long_needs_edit():
    cp, cfg = free_env(); store = sl.Store(cp)
    _tick(store, "2026-11-27 22:00", 0); _tick(store, "2026-11-30 22:02", 120)
    piece = (dt("2026-11-27 22:00"), dt("2026-11-30 22:00")); now = dt("2026-11-30 23:00")
    ok, text, _ = sl.accept_candidate(cfg, store, now, piece, *piece)
    assert not ok and text == M.SLEEPCAND_TOO_LONG.format(hours=24) and _events(cp) == []
    ok, _, _ = sl.accept_candidate(cfg, store, now, piece, dt("2026-11-29 23:00"), dt("2026-11-30 07:00"))
    assert ok
    assert sl.accept_candidate(cfg, store, now, piece, piece[0], piece[0] + timedelta(hours=24))[1] == M.SLEEPCAND_STALE


def test_accept_exactly_max_hours_is_allowed():
    cp, cfg = free_env(); store = sl.Store(cp)
    _tick(store, "2026-11-27 22:00", 0); _tick(store, "2026-11-30 22:02", 120)
    piece = (dt("2026-11-27 22:00"), dt("2026-11-30 22:00"))
    assert sl.accept_candidate(cfg, store, dt("2026-11-30 23:00"), piece, piece[0], piece[0] + timedelta(hours=24))[0]


def test_double_accept_is_refused():
    cp, cfg, store = _setup()
    assert sl.accept_candidate(cfg, store, dt(NOW), PIECE, *PIECE)[0]
    n = len(_events(cp))
    ok, text, added = sl.accept_candidate(cfg, store, dt(NOW), PIECE, *PIECE)
    assert not ok and text == M.SLEEPCAND_STALE and added == [] and len(_events(cp)) == n


def test_dismiss_then_undo_brings_it_back():
    cp, cfg, store = _setup()
    assert sl.dismiss_candidate(cfg, store, dt(NOW), PIECE) == (True, M.SLEEPCAND_DISMISSED.format(start="11/30 23:20", end="07:10"))
    assert _events(cp) == [["2026-12-01T07:30", "-", "sleep_cand", "no 2026-11-30T23:20/2026-12-01T07:10 app"]]
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == []
    assert sl.dismiss_candidate(cfg, store, dt(NOW), PIECE) == (False, M.SLEEPCAND_STALE)    # もう候補に無い
    assert sl.undo_candidate(cfg, store, dt(NOW), PIECE, []) == (True, M.SLEEPCAND_UNDONE.format(start="11/30 23:20", end="07:10"))
    assert _events(cp)[-1] == ["2026-12-01T07:30", "-", "sleep_cand", "undo 2026-11-30T23:20/2026-12-01T07:10 app"]
    assert len(sl.sleep_candidates(cfg, store, dt(NOW))) == 1
    n = len(_events(cp))
    assert sl.undo_candidate(cfg, store, dt(NOW), PIECE, []) == (False, M.SLEEPCAND_UNDO_NONE)
    assert len(_events(cp)) == n


def test_undo_accept_clears_what_it_added():
    cp, cfg, store = _setup()
    _, _, added = sl.accept_candidate(cfg, store, dt(NOW), PIECE, *PIECE)
    assert sl.undo_candidate(cfg, store, dt(NOW), PIECE, added)[0]
    assert _events(cp)[3:] == [["2026-11-30T23:20", "-", "neru", "clear app"], ["2026-12-01T07:10", "-", "okita", "clear app"],
                               ["2026-12-01T07:30", "-", "sleep_cand", "undo 2026-11-30T23:20/2026-12-01T07:10 app"]]
    assert sl.sleep_marks(cfg, store) == []
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == [C("2026-11-30 23:20", "2026-12-01 07:10")]
    assert sl.accept_candidate(cfg, store, dt(NOW), PIECE, *PIECE)[0]       # 取り消した後はもう一度答えられる


def test_undo_accept_clears_only_what_it_added():
    cp, cfg, store = _setup()
    store.log_event("-", "neru", dt("2026-11-30 23:30"), "free-day")
    _, _, added = sl.accept_candidate(cfg, store, dt(NOW), PIECE, dt("2026-11-30 23:30"), PIECE[1])
    assert sl.undo_candidate(cfg, store, dt(NOW), PIECE, added)[0]
    assert sl.sleep_marks(cfg, store) == [(dt("2026-11-30 23:30"), "neru")]  # 前からあった記録は残る


def test_long_piece_shows_date_on_both_ends():
    """24 時間以上のかけらは、終わりにも日付を付けて返事に出す（開始と同じ時刻だけが並ぶと区別が付かない）"""
    cp, cfg = free_env(); store = sl.Store(cp)
    _tick(store, "2026-11-27 22:00", 0); _tick(store, "2026-11-30 22:02", 120)
    piece = (dt("2026-11-27 22:00"), dt("2026-11-30 22:00"))
    assert sl.dismiss_candidate(cfg, store, dt("2026-11-30 23:00"), piece) == (
        True, M.SLEEPCAND_DISMISSED.format(start="11/27 22:00", end="11/30 22:00"))


def test_kansai_wording():
    cp, cfg = free_env(lang="ja_kansai"); store = sl.Store(cp); _overnight(store)
    assert sl.dismiss_candidate(cfg, store, dt(NOW), PIECE)[1] == "11/30 23:20〜07:10 は睡眠にせえへん、で覚えたで。"


def test_existing_readers_ignore_sleep_cand_lines():
    cp, cfg, store = _setup()
    before = (sl.sleep_marks(cfg, store), sl.departures(store), sl.build_report(cfg, store, dt(NOW), days=7))
    sl.dismiss_candidate(cfg, store, dt(NOW), PIECE)
    sl.undo_candidate(cfg, store, dt(NOW), PIECE, [])
    assert len(_events(cp)) == 2
    assert (sl.sleep_marks(cfg, store), sl.departures(store), sl.build_report(cfg, store, dt(NOW), days=7)) == before


# ---------------------------------------------------------------- レビューで足した確かめ

def test_input_between_ticks_splits_span_the_same_with_or_without_delay():
    """夜中の 03:02 に一度だけ入力があった夜。5 分枠で拾えたとき（次の行が「触っている」）も、行が遅れて拾えなかったとき
    （次の行の idle が 5 分以上）も、同じ時刻で区切る（穴のあとの行に限らない）"""
    want = [(dt("2026-11-30 23:20"), dt("2026-12-01 03:02")), (dt("2026-12-01 03:02"), dt("2026-12-01 07:10"))]
    head = (("2026-11-30 23:20", 0, 0), ("2026-12-01 03:00", 13200, 0))
    on_time = _rows(*head, ("2026-12-01 03:05", 180, 0), ("2026-12-01 03:10", 480, 0), ("2026-12-01 07:12", 120, 0))
    delayed = _rows(*head, ("2026-12-01 03:08", 360, 0), ("2026-12-01 03:13", 660, 0), ("2026-12-01 07:12", 120, 0))
    assert sl._gaps_from_ticks(on_time, keep_holes=True) == want
    assert sl._gaps_from_ticks(delayed, keep_holes=True) == want


def test_undo_clears_nothing_outside_the_piece():
    """取り消しが消すのは、かけらの中の neru / okita だけ（画面が古い「足した記録」を渡しても、別の夜の記録を消さない）"""
    cp, cfg, store = _setup()
    store.log_event("-", "neru", dt("2026-11-29 22:00"), "free-day")           # 別の夜の記録
    store.log_event("-", "okita", dt("2026-12-01 07:20"), "free-day")          # かけらの 10 分後
    assert sl.dismiss_candidate(cfg, store, dt(NOW), PIECE)[0]
    n = len(_events(cp))
    stale = [(dt("2026-11-29 22:00"), "neru"), (dt("2026-12-01 07:20"), "okita"), (PIECE[0], "kitaku")]
    assert sl.undo_candidate(cfg, store, dt(NOW), PIECE, stale)[0]
    assert _events(cp)[n:] == [["2026-12-01T07:30", "-", "sleep_cand", "undo 2026-11-30T23:20/2026-12-01T07:10 app"]]
    assert sl.sleep_marks(cfg, store) == [(dt("2026-11-29 22:00"), "neru"), (dt("2026-12-01 07:20"), "okita")]


def test_readers_after_accept_match_a_folder_without_sleep_cand_lines():
    """「睡眠にする」の後のフォルダと、そこから sleep_cand の行だけを抜いたフォルダで、既存の読み手の結果が同じ
    （sleep_cand の行は睡眠の記録・帰宅の履歴・レポートのどれにも数えられない）"""
    cp, cfg, store = _setup()
    assert sl.accept_candidate(cfg, store, dt(NOW), PIECE, *PIECE)[0]
    cp2, cfg2, store2 = _setup()
    lines = (cp.parent / "events.log").read_text(encoding="utf-8").splitlines()
    kept = [ln for ln in lines if ln.split("\t")[2] != "sleep_cand"]
    assert len(lines) == 3 and len(kept) == 2
    (cp2.parent / "events.log").write_text("\n".join(kept) + "\n", encoding="utf-8")
    read = lambda c, s: (sl.sleep_marks(c, s), sl.departures(s), sl.build_report(c, s, dt(NOW), days=7))
    assert read(cfg, store) == read(cfg2, store2)
    assert read(cfg, store)[0] == [(PIECE[0], "neru"), (PIECE[1], "okita")]
