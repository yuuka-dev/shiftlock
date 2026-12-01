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
