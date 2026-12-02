"""睡眠の候補（PC を触っていなかった時間から出す「寝てたかもしれない時間」）。pc-spec §6.6、issue #22。

出すのは候補だけ。睡眠の記録（events.log の neru / okita）になるのは、本人が画面で選んだものだけ。
自動では何も記録しない。通知・hook・Claude への文脈にも出さない（催促しない。issue #20 の決まりは変えない）。
レポートの集計は変えない（レポートが読むのは今までどおり本人の記録だけ）。"""
from __future__ import annotations

import math
import re
from datetime import datetime, timedelta, date as Date

from . import i18n as M
from .config import DEFAULTS
from .confirm import away_intervals, shift_states
from .plan import no_sleep_intervals, plans
from .sleeplog import _append, SLEEP_PAIR_MAX_HOURS, sleep_marks, sleep_sessions
from .store import first_log_date, log_read, Store
from .timeutil import fmt, fmt_d, fmt_dur, _subtract
from .usage import game_idle_limit, _gaps_from_ticks


_LOOKBACK_MAX = 31   # さかのぼる日数の上限（見張りの記録を読む量を抑える）


_MIN_HOURS_MAX = 24 * 366   # 最短の長さの上限（時間）。これより大きい設定はここに丸める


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
    # 有限でも大きすぎる値（1e308 など）は timedelta にできないので上限に丸める（候補は実質出なくなる＝本人が大きくした意図どおり）
    hours = min(_positive(sc.get("min_hours"), dflt["min_hours"]), _MIN_HOURS_MAX)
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
    メモは『yes｜no｜undo <開始>/<終わり> <出所>』。形が違う行（語が違う・出所が無い・時刻が読めない・開始が終わり以降）は無視する。"""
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
        if len(toks) < 3 or toks[0] not in ("yes", "no", "undo"):   # 語・範囲・出所の 3 語（data-format.md）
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


def _stamp(t: datetime) -> str:
    return t.isoformat(timespec="minutes")


def _answer(store: Store, now: datetime, word: str, piece: tuple[datetime, datetime], via: str) -> None:
    """答えの行（events.log の sleep_cand）。行の時刻は答えた時刻、乗務日は -、メモは『語 <開始>/<終わり> <出所>』"""
    store.log_event("-", "sleep_cand", now, f"{word} {_stamp(piece[0])}/{_stamp(piece[1])} {via}")


def _span(s: datetime, e: datetime) -> tuple[str, str]:
    """返事に出す範囲の (開始, 終わり)。終わりは時刻だけ（24 時間以上あるときは日付も付ける。同じ時刻が並ぶと区別が付かない）"""
    return fmt_d(s), (fmt(e) if e - s < timedelta(hours=24) else fmt_d(e))


def accept_candidate(cfg: dict, store: Store, now: datetime, piece: tuple[datetime, datetime],
                     start: datetime, end: datetime, via: str = "app") -> tuple[bool, str, list[tuple[datetime, str]]]:
    """睡眠にする。piece = 一覧が返したかけら（piece_start, piece_end）、start・end = 記録する時刻（かけらの中で直せる）。
    返り値 (成否, 返事の文, 足した記録の列 [(時刻, 'neru'｜'okita')]。既にあって足さなかった分は入れない＝取り消しの相手)。

    断るとき（何も書かない）: かけらが今の候補に無い（二度押し・古い画面）／時刻がかけらの外・逆／まだ来ていない／24 時間を超える。
    書くのは events.log だけ: neru・okita の `late <出所>`（record_sleep と同じ形）と、答えの印 sleep_cand の `yes`。
    乗務の状態・ロック・強制モードには触らない。"""
    start, end = _floor(start), _floor(end)
    if piece not in candidate_pieces(cfg, store, now):
        return False, M.SLEEPCAND_STALE, []
    if not (piece[0] <= start < end <= piece[1]):
        a, b = _span(*piece)
        return False, M.SLEEPCAND_BAD_RANGE.format(start=a, end=b), []
    if end > now:
        return False, M.SLEEPCAND_FUTURE, []
    if end - start > timedelta(hours=SLEEP_PAIR_MAX_HOURS):
        return False, M.SLEEPCAND_TOO_LONG.format(hours=SLEEP_PAIR_MAX_HOURS), []
    have = set(sleep_marks(cfg, store))
    added = [(t, k) for t, k in ((start, "neru"), (end, "okita")) if (t, k) not in have]
    for t, k in added:
        _append(store, t, k, f"late {via}")
    _answer(store, now, "yes", piece, via)
    pair = next((x for x in sleep_sessions(sleep_marks(cfg, store)) if x["neru"] == start and x["okita"]), None)
    if pair is None:   # 前後の記録（言い直し・重複の決まり）で、足した時刻どおりの組にならなかった
        return True, M.SLEEPCAND_RECORDED_SINGLE.format(start=fmt_d(start), end=fmt(end)), added
    a, b = _span(pair["neru"], pair["okita"])
    return True, M.SLEEPCAND_RECORDED.format(start=a, end=b, dur=fmt_dur(pair["okita"] - pair["neru"])), added


def dismiss_candidate(cfg: dict, store: Store, now: datetime, piece: tuple[datetime, datetime],
                      via: str = "app") -> tuple[bool, str]:
    """ちがう（睡眠にしない）。答えの印 sleep_cand の `no` だけ書く。かけらが今の候補に無ければ断る。"""
    if piece not in candidate_pieces(cfg, store, now):
        return False, M.SLEEPCAND_STALE
    _answer(store, now, "no", piece, via)
    a, b = _span(*piece)
    return True, M.SLEEPCAND_DISMISSED.format(start=a, end=b)


def undo_candidate(cfg: dict, store: Store, now: datetime, piece: tuple[datetime, datetime],
                   added: list[tuple[datetime, str]], via: str = "app") -> tuple[bool, str]:
    """答えの取り消し（押し間違い用）。added = accept_candidate が返した「足した記録」（「ちがう」の取り消しなら空）。
    added の記録だけを `clear <出所>` の行で消し（前からあった記録は消さない。かけらの外の時刻・neru / okita 以外は無視する）、
    答えの印 sleep_cand の `undo` を書く。
    かけらが答え済みでなければ断る（何も書かない）。"""
    if piece not in answered_pieces(store):
        return False, M.SLEEPCAND_UNDO_NONE
    have = set(sleep_marks(cfg, store))
    for t, k in added:
        # 消すのはかけらの中の neru / okita だけ（呼ぶ側が古い「足した記録」を渡しても、別の夜の記録を消さない）
        if k in ("neru", "okita") and piece[0] <= t <= piece[1] and (t, k) in have:
            _append(store, t, k, f"clear {via}")
    _answer(store, now, "undo", piece, via)
    a, b = _span(*piece)
    return True, M.SLEEPCAND_UNDONE.format(start=a, end=b)
