"""睡眠の候補（PC を触っていなかった時間から出す「寝てたかもしれない時間」）。pc-spec §6.6、issue #22。

出すのは候補だけ。睡眠の記録（events.log の neru / okita）になるのは、本人が画面で選んだものだけ。
自動では何も記録しない。通知・hook・Claude への文脈にも出さない（催促しない。issue #20 の決まりは変えない）。
レポートの集計は変えない（レポートが読むのは今までどおり本人の記録だけ）。"""
from __future__ import annotations

import math
import re
from datetime import datetime, timedelta, date as Date

from .config import DEFAULTS
from .confirm import away_intervals, shift_states
from .plan import no_sleep_intervals, plans
from .sleeplog import SLEEP_PAIR_MAX_HOURS, sleep_marks, sleep_sessions
from .store import first_log_date, log_read, Store
from .timeutil import _subtract
from .usage import game_idle_limit, _gaps_from_ticks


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


_ANSWER_TIME = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}")   # sleep_cand の行のメモの時刻（YYYY-MM-DDTHH:MM だけを読む）


def _answer_time(tok: str) -> datetime | None:
    if not _ANSWER_TIME.fullmatch(tok):
        return None
    try:
        return datetime.strptime(tok, "%Y-%m-%dT%H:%M")
    except ValueError:
        return None


def answered_pieces(store: Store) -> list[tuple[datetime, datetime]]:
    """答え済みのかけら。events.log の sleep_cand の行を上から読み、yes・no で足し、undo で同じかけらを外した残り（足した順）。
    メモは『yes｜no｜undo <開始>/<終わり> <出所>』。形が違う行（語が違う・時刻が読めない・開始が終わり以降）は無視する。"""
    try:
        lines = store.p("events.log").read_text(encoding="utf-8").splitlines()
    except OSError:
        return []
    out: list[tuple[datetime, datetime]] = []
    for line in lines:
        parts = line.split("\t")
        if len(parts) < 4 or parts[2] != "sleep_cand":
            continue
        toks = parts[3].split()
        if len(toks) < 2 or toks[0] not in ("yes", "no", "undo"):
            continue
        ends = toks[1].split("/")
        if len(ends) != 2:
            continue
        s, e = _answer_time(ends[0]), _answer_time(ends[1])
        if s is None or e is None or s >= e:
            continue
        if toks[0] != "undo":
            out.append((s, e))
        elif (s, e) in out:
            out.remove((s, e))
    return out


def _floor(t: datetime) -> datetime:
    return t.replace(second=0, microsecond=0)


def _pieces(cfg: dict, store: Store, now: datetime) -> tuple[list[tuple[datetime, datetime]], list[dict]]:
    """(かけらの列, 睡眠の記録の組)。かけら = 無操作区間から 外出・no_sleep・プロンプト・組になった睡眠・答え済み を引いた残り。"""
    _, look = candidate_settings(cfg)
    t0 = datetime.combine(now.date() - timedelta(days=look), datetime.min.time())
    read_from = t0 - timedelta(hours=SLEEP_PAIR_MAX_HOURS)   # 窓の始まりをまたぐ区間の開始を知るため（記録できる長さの上限ぶん）
    ticks = log_read(store, "pc", read_from, now + timedelta(minutes=1))
    if not ticks:
        return [], []
    since = first_log_date(store)
    # 記録を始める前の日は乗務扱いにしない（レポートと同じ）
    plan_by_day = {p.day: p for p in plans(cfg, now.date(), back=look + 3, fwd=0)
                   if since is not None and Date.fromisoformat(p.day) >= since}
    away = away_intervals(cfg, store, plan_by_day, shift_states(cfg, store, now, plan_by_day))
    sessions = sleep_sessions([m for m in sleep_marks(cfg, store) if m[0] <= now])
    cuts = list(away)
    cuts += no_sleep_intervals(cfg, read_from.date() - timedelta(days=1), now.date())
    cuts += [(r["_t"], r["_t"] + timedelta(minutes=1))                    # Claude にプロンプトを送った＝起きていた
             for r in log_read(store, "claude", read_from, now + timedelta(minutes=1)) if r.get("k") == "p"]
    cuts += [(x["neru"], x["okita"]) for x in sessions if x["neru"] and x["okita"]]
    cuts += answered_pieces(store)
    pieces = []
    for gs, ge in _gaps_from_ticks(ticks, away, game_idle_limit(cfg), keep_holes=True):
        ge = min(ge, now)
        if gs >= ge:
            continue
        for s, e in _subtract((gs, ge), cuts):
            s, e = _floor(s), _floor(e)
            if s < e and e >= t0:
                pieces.append((s, e))
    return sorted(set(pieces)), sessions


def candidate_pieces(cfg: dict, store: Store, now: datetime) -> list[tuple[datetime, datetime]]:
    """今の候補のかけら（引いた後・片方だけの記録に合わせる前。分に切り捨て。終わりが窓の始まり以降。古い順）。
    最短の長さではまだ絞らない（答えるときに「今のかけらと同じか」を確かめる相手）。"""
    return _pieces(cfg, store, now)[0]


def sleep_candidates(cfg: dict, store: Store, now: datetime) -> list[dict]:
    """睡眠の候補の一覧（終わりの新しい順）。項目は start・end（表示する時刻）、piece_start・piece_end（かけらの時刻。
    答えの印と、時刻を直せる範囲）、too_long（24 時間を超える。時刻を直さないと記録できない）。

    かけらの中に片方だけの記録（寝た時刻だけ・起きた時刻だけ）があれば、表示の時刻をそれに合わせる
    （合わせないと、記録した後の睡眠が画面に出した時刻と食い違う）。合わせた後の長さが最短の長さ未満なら出さない。"""
    min_len, _ = candidate_settings(cfg)
    pieces, sessions = _pieces(cfg, store, now)
    lone_neru = [x["neru"] for x in sessions if x["neru"] and not x["okita"]]
    lone_okita = [x["okita"] for x in sessions if x["okita"] and not x["neru"]]
    out = []
    for s, e in pieces:
        start = max([n for n in lone_neru if s <= n < e], default=s)
        end = min([o for o in lone_okita if start < o <= e], default=e)
        if end - start < min_len:
            continue
        out.append({"start": start, "end": end, "piece_start": s, "piece_end": e,
                    "too_long": end - start > timedelta(hours=SLEEP_PAIR_MAX_HOURS)})
    return sorted(out, key=lambda c: (c["end"], c["start"]), reverse=True)
