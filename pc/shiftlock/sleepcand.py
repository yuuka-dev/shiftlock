"""睡眠の候補（PC を触っていなかった時間から出す「寝てたかもしれない時間」）。pc-spec §6.6、issue #22。

出すのは候補だけ。睡眠の記録（events.log の neru / okita）になるのは、本人が画面で選んだものだけ。
自動では何も記録しない。通知・hook・Claude への文脈にも出さない（催促しない。issue #20 の決まりは変えない）。
レポートの集計は変えない（レポートが読むのは今までどおり本人の記録だけ）。"""
from __future__ import annotations

import math
from datetime import timedelta

from .config import DEFAULTS


_LOOKBACK_MAX = 31   # さかのぼる日数の上限（見張りの記録を読む量を抑える）


def _positive(v, default: float) -> float:
    """0 より大きい有限の数ならその値、そうでなければ default（文字列・bool・None・0 以下・inf・nan は壊れた値）。"""
    if isinstance(v, bool) or not isinstance(v, (int, float)):
        return default
    try:
        n = float(v)
    except OverflowError:   # float にできないほど桁の多い整数
        return default
    return n if math.isfinite(n) and n > 0 else default


def _days(v, default: int) -> int:
    """1 以上の日数。小数は切り捨て、1 未満・壊れた値は default。"""
    n = _positive(v, default)
    return int(n) if n >= 1 else default


def candidate_settings(cfg: dict) -> tuple[timedelta, int]:
    """(候補にする無操作の最短の長さ, さかのぼる日数)。壊れた値は既定（2 時間・7 日）。
    さかのぼる日数は 31・events.log の保存期間・見張りの記録の保存期間のいちばん小さい値まで
    （消えた記録の期間を「ずっと無操作」と読まないため）。"""
    sc = cfg.get("sleep_candidates")
    sc = sc if isinstance(sc, dict) else {}
    dflt, ret_d = DEFAULTS["sleep_candidates"], DEFAULTS["retention"]
    ret = cfg.get("retention")
    ret = ret if isinstance(ret, dict) else {}
    hours = _positive(sc.get("min_hours"), dflt["min_hours"])
    look = min(_days(sc.get("lookback_days"), dflt["lookback_days"]), _LOOKBACK_MAX,
               _days(ret.get("events_keep_days"), ret_d["events_keep_days"]),
               _days(ret.get("log_keep_days"), ret_d["log_keep_days"]))
    return timedelta(hours=hours), look
