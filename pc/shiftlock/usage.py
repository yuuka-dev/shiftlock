"""連続稼働（Claude Code / PC）の計測と声かけの判定、PC の離席区間。"""
from __future__ import annotations

import math
from datetime import datetime, timedelta

from .store import _read, departures, Store, TICK_MIN

_GAME_IDLE_MINUTES = 180   # ゲーム起動中でも、入力がこれだけ無ければ離席とみなす（既定。usage.game_idle_minutes）


def touch_usage(u: dict, now: datetime, reset: timedelta, can_reset: bool = True) -> dict:
    """can_reset=False（Stop 時）: 長い処理の終わりで連続カウントを切らない。"""
    last = datetime.fromisoformat(u["last"]) if u.get("last") else None
    if not u.get("start") or (can_reset and (last is None or now - last > reset)):
        u["start"] = now.isoformat(timespec="seconds")
        u.pop("last_nag", None)
    u["last"] = now.isoformat(timespec="seconds")
    return u


def due_nag(u: dict, now: datetime, cfg: dict) -> timedelta | None:
    us = cfg.get("usage", {})
    after = timedelta(minutes=us.get("nag_after_minutes", 120))
    every = timedelta(minutes=us.get("nag_every_minutes", 30))
    if not u.get("start"):
        return None
    cont = now - datetime.fromisoformat(u["start"])
    if cont < after:
        return None
    ln = u.get("last_nag")
    if ln and now - datetime.fromisoformat(ln) < every:
        return None
    u["last_nag"] = now.isoformat(timespec="seconds")
    return cont


def recent_long_gap(store: Store, now: datetime, min_hours: float = 2.5, within_hours: float = 4) -> bool | None:
    """PC の記録上、最近まとまって離席（≒睡眠）してたか。記録なしなら None。"""
    u = _read(store.p("usage-pc.json"), {})
    gaps = u.get("gaps")
    if gaps is None:
        return None
    for s, e in gaps:
        s, e = datetime.fromisoformat(s), datetime.fromisoformat(e)
        if e - s >= timedelta(hours=min_hours) and now - e <= timedelta(hours=within_hours):
            return True
    return False


def pc_gaps(store: Store, now: datetime) -> list[tuple[datetime, datetime]] | None:
    """PC を触ってない区間。いま離席中なら『離席開始〜now』も含む。記録なしなら None。"""
    u = _read(store.p("usage-pc.json"), {})
    if "gaps" not in u:
        return None
    out = [(datetime.fromisoformat(a), datetime.fromisoformat(b)) for a, b in u.get("gaps", [])]
    if u.get("gap_start"):
        out.append((datetime.fromisoformat(u["gap_start"]), now))
    return out


def game_idle_limit(cfg: dict) -> timedelta | None:
    """usage.game_idle_minutes。0 以下なら None（無制限＝ゲーム中は常に触っている扱い）。壊れた値（文字列・inf・nan）は既定。"""
    v = cfg.get("usage", {}).get("game_idle_minutes", _GAME_IDLE_MINUTES)
    try:
        n = float(v)
    except (TypeError, ValueError):
        n = _GAME_IDLE_MINUTES
    if math.isnan(n) or math.isinf(n):
        n = _GAME_IDLE_MINUTES
    return None if n <= 0 else timedelta(minutes=n)


def pc_active(idle: timedelta, game: bool, reset: timedelta, game_idle: timedelta | None) -> bool:
    """PC を触っている扱いか。最後の入力から reset 未満なら触っている。
    ゲーム起動中はゲームパッド入力が idle に乗らないので、game_idle（None なら無制限）までは触っている扱い（issue #24）。"""
    if idle < reset:
        return True
    return bool(game) and (game_idle is None or idle < game_idle)


def _in_any(t: datetime, intervals) -> bool:
    return any(s <= t < e for s, e in intervals)


_IDLE_MAX_SECONDS = 60 * 86400   # これを超える idle は壊れた値（Windows の無操作の秒数は約 49.7 日で一周する）


def _idle_seconds(r: dict) -> int:
    """見張りの記録の idle（最後の入力からの秒）。数として読めない・負・inf・nan・大きすぎる値は 0（＝触っている扱い。離席を作らない側に倒す）。"""
    try:
        n = float(r.get("idle", 0))
    except (TypeError, ValueError, OverflowError):
        return 0
    return int(n) if math.isfinite(n) and 0 <= n <= _IDLE_MAX_SECONDS else 0


def _gaps_from_ticks(ticks: list[dict], away=(), game_idle: timedelta | None = None,
                     keep_holes: bool = False) -> list[tuple[datetime, datetime]]:
    """PC を触ってない区間（離席）。
    away（乗務の外出区間）の中はゲームが起動していても idle だけで見る。
    game_idle: ゲーム中でも入力がこれだけ無ければ離席（None なら無制限）。tick と同じ判定（pc_active）。issue #24
    reset は tick 間隔（この 5 分枠に入力があったか）。tick の idle_reset_minutes は連続稼働の起点を切る閾値で役割が違い、
    区間の端は t − idle（最後の入力時刻）で遡るので、ここを 20 分にしても離席区間は変わらない。

    keep_holes=False（レポート）: データ欠損（tick が来てない）で区間は打ち切る。
    keep_holes=True（睡眠の候補。pc-spec §6.6）: 記録の穴（電源オフ・スリープで見張りが止まっていた間）も無操作として続ける。
      - 穴の直前が「触っている」行なら、その行の入力時刻（ゲーム中は行の時刻）から無操作が始まったとみなす
      - 無操作の行の最後の入力（t − idle）が区間の開始より後なら、その間に入力があった → そこで区切る
        （穴の中の入力。穴が無くても、行が遅れて 5 分枠で拾えなかった入力は同じ時刻で区切る＝拾えたときと同じ結果）
      - ゲームだけで「触っている」扱いだった行から始めた区間は、最後の入力まで遡る（入力で触っていたと分かっている時刻より前には戻さない）"""
    hole = timedelta(minutes=TICK_MIN * 3)
    reset = timedelta(seconds=TICK_MIN * 60)
    gaps, cur, prev = [], None, None
    prev_act = None     # 直前の「触っている」行の時刻（区間の終わりと同じ式: ゲーム中は行の時刻、そうでなければ t − idle）
    last_input = None   # 入力で触っている（idle < reset）と分かった最後の入力時刻
    for r in ticks:
        t, idle = r["_t"], timedelta(seconds=_idle_seconds(r))
        game = bool(r.get("game")) and not _in_any(t, away)
        if prev is not None and t - prev > hole:
            if not keep_holes:
                if cur is not None:
                    gaps.append((cur, max(cur, prev)))
                    cur = None
            elif cur is None and prev_act is not None:
                cur = prev_act
        if pc_active(idle, game, reset, game_idle):
            end = t if game else t - idle
            if cur is not None:
                gaps.append((cur, max(cur, end)))
                cur = None
            prev_act = end
            if idle < reset:
                last_input = t - idle
        elif cur is None:
            cur = t - idle
        elif keep_holes and t - idle > cur:
            gaps.append((cur, t - idle))
            cur = t - idle
        elif keep_holes and t - idle < cur:
            cur = t - idle if last_input is None else max(t - idle, last_input)
        prev = t
    if cur is not None and prev is not None:
        gaps.append((cur, max(cur, prev)))
    return gaps


def _dt(s) -> datetime | None:
    try:
        return datetime.fromisoformat(s)
    except (TypeError, ValueError):
        return None


def shift_away(store: Store, now: datetime, horizon: timedelta = timedelta(hours=24)) -> bool:
    """乗務で外出中か。『行ってきます』（state の worked の at が events.log の shuppatsu 行と一致）から horizon 以内で、
    その後の『ただいま』（乗務日に紐づかない free-day の記録も含む）がまだ無ければ True。
    事後報告の『出た』は出発時刻が分からないので対象外。壊れた時刻は無視する（tick の本線を止めない）。"""
    shuppatsu, kitaku = departures(store)
    status = store.shift_status()
    homes = [h for h in (_dt(k) for k in kitaku | {v["kitaku"] for v in status.values() if v.get("kitaku")}) if h]
    for day, v in status.items():
        if v.get("status") != "worked" or (day, v.get("at")) not in shuppatsu:
            continue
        dep = _dt(v["at"])
        if dep is None or not (dep <= now < dep + horizon):
            continue
        if any(dep < h <= now for h in homes):
            continue
        return True
    return False
