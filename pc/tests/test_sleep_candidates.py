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
                 "no 2026-12-01T07:10/2026-11-30T23:20 app", "no 2026-11-30/2026-12-01 app", ""):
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
