# 睡眠の候補 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 乗務の外出中を除く PC の無操作区間（2 時間以上）を画面の「睡眠」ページに候補として並べ，本人が選んだものだけを睡眠の記録（`events.log` の `neru`／`okita`）にする．

**Architecture:** 判断は Python 版（`pc/shiftlock/sleepcand.py`）に先に書き，テストベクタ（`docs/test-vectors/sleep.json`）で C# の `shiftlock.Core` と同じ結果を確かめる．画面（`shiftlock.App` の `SleepPage`）は Core を呼ぶだけ．書くのは `events.log` だけで，`state.json` は触らない．

**Tech Stack:** Python 3.8+（標準ライブラリのみ，pytest），C# / .NET 10（`shiftlock.Core`・xUnit），WinUI 3（`shiftlock.App`）．

**Spec:** [docs/superpowers/specs/2026-12-01-sleep-candidates-design.md](../specs/2026-12-01-sleep-candidates-design.md)（以下「設計」．§ は設計の節）．issue #22．

## Global Constraints

- PR は 3 本．P1（Task 1〜6）→ P2（Task 7〜10）→ P3（Task 11〜13）．前の PR が `dev` にマージされてから次のブランチを `dev` から切る．P1 のブランチは `feature/sleep-candidates`（設計と本計画のコミット済み）．P2 は `feature/sleep-candidates-core`，P3 は `feature/sleep-candidates-page`．
- push・PR の作成・マージは本人に確かめてから（リポジトリは公開）．
- 計画を書いた時点で issue #21（`feature/native-optional-lang`）は `dev` に入っていない．#21 も `pc/tools/export_native.py` と文面の読み方を触る．P2 を始める前に #21 が `dev` に入っているかを確かめ，入っていなければ順番を本人に聞く．
- コミットメッセージは日本語で `<型>(スコープ): タイトル (#22)`．`Co-Authored-By` 行・生成ツールの署名は付けない．
- `*.py` は UTF-8・LF・標準ライブラリのみ．`*.cs`・`*.xaml` は UTF-8・LF．コメントと docstring は日本語．
- 文面はコードに直書きしない．`pc/shiftlock/i18n/ja.py`（標準語）と `ja_kansai.py`（関西弁）に同じ名前で足す．`inm.py` は触らない．C# は書き出した JSON から読む．
- 依存の向きは 基盤 → 判断 → 記録 → 入口．循環を作らない（`pc/tests/test_package.py` が見る）．
- 自動では何も記録しない．候補のことを通知・トースト・トレイ・hook・Claude 向けの文脈（`*_CTX`）に出さない．`state.json`・強制モードに触らない．
- テスト・文書・コミットに実データの値を書かない．テストの時刻は合成で，`now` は引数で渡す．
- 本番の実行フォルダ（`%USERPROFILE%\shift-lock`）に向けて動かさない．画面は `SHIFTLOCK_DIR` を合成のフォルダに向ける．`native/deploy.ps1`・Agent の `--install` は実行しない．
- Python のテスト（WSL）: `source .venv/bin/activate && cd pc && python3 -m pytest -q tests`．Windows 版の Claude Code からは `wsl.exe -e bash -lc "cd /mnt/c/Dev/repo/public/shiftlock && source .venv/bin/activate && cd pc && python3 -m pytest -q tests"`．
- C# のテスト（Windows）: `dotnet test native`．
- 設計が固定する値: しきい値の既定 2 時間，さかのぼる日数の既定 7（上限 31），記録できる長さの上限 24 時間（`sleeplog.SLEEP_PAIR_MAX_HOURS`），読む範囲は `t0 − 24 時間` から，プロンプトのカットは 1 分．

## Review Focus

設計が言っていないが，使う人が踏みそうな入力．それぞれのテストは担当のタスクに入れてある．

1. 見張りの記録が 1 行も無い・`log/` が無い・`events.log` が無い（入れた直後）→ 候補は空．落ちない．（Task 4）
2. `events.log` の `sleep_cand` の行が壊れている（メモが足りない・時刻が読めない・知らない語）→ その行だけ無視．（Task 4）
3. 二度押し・古い画面からの答え（同じかけらに 2 回「睡眠にする」）→ 2 回目は断り，行を足さない．（Task 5）
4. `sleep_cand` の行があるフォルダで，既存の読み手（レポート・`sleep_marks`・`departures`）の結果が変わらない．（Task 5）
5. 見張りの記録の時刻が前後している（時計の修正）・`idle` が負や文字列 → 区間の開始が終わりより後にならない．落ちない．（Task 3）

---

## P1: Python 版（ブランチ `feature/sleep-candidates`）

### ファイルの割り当て

| ファイル | 役割 |
|---|---|
| `pc/shiftlock/usage.py` | `_gaps_from_ticks`・`_in_any` を `report.py` から移し，`keep_holes` を足す（離席区間は `usage` の役割） |
| `pc/shiftlock/confirm.py` | `shift_states`・`away_intervals`（`build_report` の中から取り出す） |
| `pc/shiftlock/report.py` | 上の 2 つを呼ぶ形に直す．出力は変えない |
| `pc/shiftlock/sleepcand.py`（新規） | 設定の読み方，答え済みの読み方，候補の一覧，睡眠にする・ちがう・取り消す |
| `pc/shiftlock/config.py`・`pc/shifts.example.json` | `sleep_candidates` の既定値 |
| `pc/shiftlock/i18n/ja.py`・`ja_kansai.py` | `SLEEPCAND_*` |
| `pc/shiftlock/__init__.py` | 再輸出 |
| `pc/tests/test_sleep_candidates.py`（新規） | 候補のテスト |
| `docs/data-format.md`・`docs/pc-spec.md`・`pc/README.md` | 形式と仕様 |

### Task 1: 形式・設定

**Files:**
- Modify: `docs/data-format.md`（`shifts.json` の行，`events.log` の行）
- Modify: `pc/shiftlock/config.py`（`DEFAULTS`），`pc/shifts.example.json`
- Create: `pc/shiftlock/sleepcand.py`，`pc/tests/test_sleep_candidates.py`
- Modify: `pc/shiftlock/__init__.py`

**Interfaces:**
- Produces: `sleepcand.candidate_settings(cfg: dict) -> tuple[timedelta, int]`（最短の長さ，さかのぼる日数）

- [ ] **Step 1: `docs/data-format.md` を先に直す**（設計 §6）．`shifts.json` の行に `sleep_candidates` = `{"min_hours": 2, "lookback_days": 7}` を足す．`events.log` の行の種類に `sleep_cand` を足し，「メモは `yes｜no｜undo <開始>/<終わり> <出所>`（時刻は `YYYY-MM-DDTHH:MM`）．乗務日は `-`．行の時刻は答えた時刻．睡眠の候補への答え（pc-spec §6.6）」と書く．

- [ ] **Step 2: 失敗するテストを書く**（`pc/tests/test_sleep_candidates.py`．冒頭の `ROOT`・`dt`・`env` は `test_sleep_reported.py` と同じ形で持つ）

```python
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
```

- [ ] **Step 3: 落ちることを確かめる**．Run: `python3 -m pytest -q tests/test_sleep_candidates.py`．Expected: `AttributeError: ... candidate_settings`．

- [ ] **Step 4: 実装**．`DEFAULTS` に `"sleep_candidates": {"min_hours": 2, "lookback_days": 7}`（コメント: 睡眠の候補．pc-spec §6.6）．`pc/shifts.example.json` に同じキー．`sleepcand.candidate_settings` は，数として読めない・0 以下・inf・nan を既定値にし（`usage.game_idle_limit` と同じ考え方），`lookback_days` は `int` にして `min(値, 31, retention.events_keep_days, retention.log_keep_days)`．`__init__.py` に `from .sleepcand import (candidate_settings)` を足す（以降のタスクで名前を足していく）．

- [ ] **Step 5: 通ることを確かめる**．Run: `python3 -m pytest -q tests`．Expected: 全部 PASS（`test_package.py` の循環・再輸出の検査を含む）．

- [ ] **Step 6: コミット**．`feat(pc): 睡眠の候補の設定と形式を足す (#22)`

### Task 2: 乗務の外出区間を取り出す（動きは変えない）

**Files:**
- Modify: `pc/shiftlock/confirm.py`，`pc/shiftlock/report.py:118-163`，`pc/shiftlock/__init__.py`
- Test: `pc/tests/test_sleep_candidates.py`

**Interfaces:**
- Produces:
  - `confirm.shift_states(cfg: dict, store: Store, now: datetime, plan_by_day: dict[str, Plan]) -> dict[str, str]`（乗務日 → `"yasumi"｜"planned"｜"worked"｜"unconfirmed"`．`build_report` の中の `shift_state` と同じ判定）
  - `confirm.away_intervals(cfg: dict, store: Store, plan_by_day: dict[str, Plan], states: dict[str, str]) -> list[tuple[datetime, datetime]]`（`worked`・`unconfirmed` の乗務の 出発〜帰宅．`build_report` の `away` と同じ計算）

- [ ] **Step 1: 失敗するテストを書く**

```python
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
```

（`set_shift_status`・`set_mark` の引数と `events.log` に書かれるメモは実装を読んで合わせる．狙いは「出発は『行ってきます』の時刻，帰宅は『ただいま』の時刻」が区間になること）

- [ ] **Step 2: 落ちることを確かめる**．Expected: `AttributeError: ... shift_states`．

- [ ] **Step 3: 実装**．`report.build_report` の `shift_state`・`states`・`worked`・`away` を作っている部分（`report.py:136-163` と，その材料の `departures`・`kitaku_hist`・`omw`・`csince`）を `confirm.py` の 2 つの関数に移し，`build_report` はそれを呼ぶ．`yasumi_note` の読み取りなどレポートだけが使う部分は `report.py` に残す．`__init__.py` の `confirm` の再輸出に `shift_states`・`away_intervals` を足す．`shift_states` は今までどおり `confirm_since` を呼ぶ（無ければ `state.json` に `confirm_since` を書く．`shl status` と同じ動き）．

- [ ] **Step 4: 通ることを確かめる**．Run: `python3 -m pytest -q tests`．Expected: 全部 PASS．**レポートの既存のテスト（`test_sleep_reported.py`・`test_game_idle.py`・`test_shiftlock.py`・`test_report_*.py`）が 1 件も変わらず通ること**が「出力を変えていない」証拠．

- [ ] **Step 5: コミット**．`refactor(pc): 乗務の外出区間の計算を report から confirm に取り出す (#22)`

### Task 3: 無操作区間（記録の穴を無操作として続ける）

**Files:**
- Modify: `pc/shiftlock/usage.py`，`pc/shiftlock/report.py:20-49`（移した後は `from .usage import _gaps_from_ticks, _in_any`）
- Test: `pc/tests/test_sleep_candidates.py`

**Interfaces:**
- Produces: `usage._gaps_from_ticks(ticks: list[dict], away=(), game_idle: timedelta | None = None, keep_holes: bool = False) -> list[tuple[datetime, datetime]]`．`keep_holes=False` は今までと同じ結果．

- [ ] **Step 1: 失敗するテストを書く**（`_rows(*(時刻, idle秒, game))` は `{"_t", "idle", "game"}` の列を作るテスト用の関数）

```python
def test_hole_continues_span_when_keep_holes():
    rows = _rows(("2026-11-30 23:15", 0, 0), ("2026-11-30 23:20", 0, 0),      # 23:20 が最後の入力．このあと電源を切る
                 ("2026-12-01 07:12", 120, 0))                                # 07:10 に入力
    assert sl._gaps_from_ticks(rows, keep_holes=True) == [(dt("2026-11-30 23:20"), dt("2026-12-01 07:10"))]
    assert sl._gaps_from_ticks(rows) == []                                    # 今までの動き（穴は区間にしない）


def test_hole_after_idle_ticks_keeps_original_start():
    rows = _rows(("2026-11-30 23:20", 0, 0), ("2026-11-30 23:25", 300, 0), ("2026-11-30 23:30", 600, 0),
                 ("2026-12-01 07:12", 120, 0))
    assert sl._gaps_from_ticks(rows, keep_holes=True) == [(dt("2026-11-30 23:20"), dt("2026-12-01 07:10"))]


def test_input_inside_hole_splits_span():
    # 穴の中（見張りが止まっていた間）の 03:00 に入力があり，そのあとまた無操作
    rows = _rows(("2026-11-30 23:20", 0, 0), ("2026-12-01 05:00", 7200, 0), ("2026-12-01 08:02", 120, 0))
    assert sl._gaps_from_ticks(rows, keep_holes=True) == [
        (dt("2026-11-30 23:20"), dt("2026-12-01 03:00")), (dt("2026-12-01 03:00"), dt("2026-12-01 08:00"))]


def test_open_tail_ends_at_last_tick():
    rows = _rows(("2026-11-30 23:20", 0, 0), ("2026-12-01 07:00", 27600, 0))
    assert sl._gaps_from_ticks(rows, keep_holes=True) == [(dt("2026-11-30 23:20"), dt("2026-12-01 07:00"))]


def test_game_left_running_rolls_back_to_last_input():
    # ゲームを起動したまま 180 分入力なし → 最後の入力まで遡る（issue #24 と同じ）．穴をまたいでも同じ
    rows = _rows(("2026-11-30 23:00", 0, 1), ("2026-11-30 23:05", 300, 1), ("2026-12-01 06:00", 25200, 1),
                 ("2026-12-01 07:02", 120, 1))
    got = sl._gaps_from_ticks(rows, game_idle=timedelta(minutes=180), keep_holes=True)
    assert got == [(dt("2026-11-30 23:00"), dt("2026-12-01 07:02"))]          # 終わりはゲーム中なので行の時刻


def test_ticks_out_of_order_or_bad_idle_do_not_crash():
    rows = _rows(("2026-12-01 07:00", 0, 0), ("2026-12-01 06:00", 0, 0), ("2026-12-01 09:30", -5, 0))
    for s, e in sl._gaps_from_ticks(rows, keep_holes=True):
        assert s <= e
```

- [ ] **Step 2: 落ちることを確かめる**．Expected: `TypeError: ... unexpected keyword argument 'keep_holes'`（か `AttributeError`）．

- [ ] **Step 3: 実装**．`_gaps_from_ticks`・`_in_any` を `usage.py` に移す（`report.py` からは import する．`report._gaps_from_ticks` の名前は残る）．`__init__.py` の再輸出に `_gaps_from_ticks` を足す．`keep_holes=True` のときの違いは次の 3 つだけ:

```python
# ループの中．
# prev_act   = 直前の「触っている」行の時刻（game なら行の時刻 t，そうでなければ t − idle．区間の終わりと同じ式）
# last_input = 入力で「触っている」（idle < reset）と分かった最後の入力時刻
if prev is not None and t - prev > hole:
    if not keep_holes:
        ...                        # 今までどおり打ち切る
    elif cur is None and prev_act is not None:
        cur = prev_act             # 穴の直前が「触っている」行 → そこから無操作
if pc_active(idle, game, reset, game_idle):
    ...                            # 今までどおり閉じる（end = t if game else t − idle，max(cur, end)）
    prev_act = t if game else t - idle
    if idle < reset:
        last_input = t - idle
elif cur is None:
    cur = t - idle
elif keep_holes and t - idle > cur:
    gaps.append((cur, t - idle))   # 穴の中に入力があった → そこで区切る
    cur = t - idle
elif keep_holes and t - idle < cur:
    # ゲームだけで「触っている」扱いだった行から始めた区間を，最後の入力まで遡る（issue #24）．
    # 入力で触っていたと分かっている時刻より前には戻さない（idle の値がおかしいときの守り）
    cur = t - idle if last_input is None else max(t - idle, last_input)
```

`idle` が数として読めない・負のときは 0 として扱う（今の `int(r.get("idle", 0))` が落ちる入力を落とさない）．

- [ ] **Step 4: 通ることを確かめる**．Run: `python3 -m pytest -q tests`．Expected: 全部 PASS（`test_game_idle.py` のレポートの離席区間が変わらない）．

- [ ] **Step 5: コミット**．`feat(pc): 離席区間の計算に，記録の穴を無操作として続ける読み方を足す (#22)`

### Task 4: 候補の一覧

**Files:**
- Modify: `pc/shiftlock/sleepcand.py`，`pc/shiftlock/__init__.py`
- Test: `pc/tests/test_sleep_candidates.py`

**Interfaces:**
- Consumes: `candidate_settings`（Task 1），`shift_states`・`away_intervals`（Task 2），`_gaps_from_ticks(..., keep_holes=True)`（Task 3），`sleeplog.sleep_marks`・`sleep_sessions`，`plan.no_sleep_intervals`・`plans`，`store.log_read`・`first_log_date`，`timeutil._subtract`，`usage.game_idle_limit`
- Produces:
  - `sleepcand.answered_pieces(store: Store) -> list[tuple[datetime, datetime]]`（`sleep_cand` の行を上から読み，`yes`・`no` で足し `undo` で外した残り）
  - `sleepcand.candidate_pieces(cfg: dict, store: Store, now: datetime) -> list[tuple[datetime, datetime]]`（設計 §5.3 で引いた後・§5.4 で合わせる前のかけら．分に切り捨て．終わりが `t0` 以降のものだけ）
  - `sleepcand.sleep_candidates(cfg: dict, store: Store, now: datetime) -> list[dict]`（`{"start", "end", "piece_start", "piece_end", "too_long"}`．値は `datetime` と `bool`．終わりの新しい順）

計算の順（設計 §5.2〜§5.5）:

1. `t0` =（`now.date() − lookback_days`）の 0:00．`log_read(store, "pc", t0 − 24h, now + 1 分)`．
2. `plan_by_day` = `plans(cfg, now.date(), back=lookback_days + 3, fwd=0)` のうち記録開始日（`first_log_date`）以降．そこから `states`・`away`．
3. 無操作区間 = `_gaps_from_ticks(ticks, away, game_idle_limit(cfg), keep_holes=True)`．
4. カット = `away` ＋ `no_sleep_intervals(cfg, (t0 − 24h).date() − 1 日, now.date())` ＋ プロンプト（`log/claude-*.jsonl` の `k == "p"`．`(t, t + 1 分)`）＋ 組になった睡眠（`sleep_sessions` の `neru`・`okita` が両方あるもの．`now` より後の記録は除く）＋ `answered_pieces`．
5. `_subtract` の残りを分に切り捨て（開始・終わりとも）．長さ 0 以下は捨てる．終わりが `t0` より前のものは捨てる → かけら．
6. 合わせる: かけら `[s, e]` の中の「寝た時刻だけ」の記録 `n`（`s <= n < e`）のいちばん遅いものを開始に．その開始より後で `e` 以下の「起きた時刻だけ」の記録のいちばん早いものを終わりに．
7. 合わせた後の長さが最短の長さ未満なら捨てる．`too_long` = 長さ > `SLEEP_PAIR_MAX_HOURS` 時間．

- [ ] **Step 1: 失敗するテストを書く**．共通の準備: `free_env(**over)` = `env(**{"work_weekdays": [], "no_sleep": [], "lang": "ja", **over})`（乗務なし．見本の設定 `shifts.example.json` には火・木の `no_sleep` があるので必ず空にする）と，`_tick(store, "時刻", idle, game=0)`（`sl.log_append(store, "pc", ...)`）．

```python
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
    for hm in ("18:40", "18:45", "18:50"):                         # 記録開始日は 11/05（これより前の行を置くと，そこからの穴が候補になる）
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


def test_answered_pieces_and_broken_lines():
    cp, cfg = free_env(); store = sl.Store(cp); _overnight(store)
    P = "2026-11-30T23:20/2026-12-01T07:10"
    for memo in ("yes", "no こわれた app", "maybe " + P + " app", "no 2026-13-40T99:99/2026-12-01T07:10 app"):
        store.log_event("-", "sleep_cand", dt(NOW), memo)          # 壊れた行は無視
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
```

- [ ] **Step 2: 落ちることを確かめる**．Expected: `AttributeError: ... sleep_candidates`．

- [ ] **Step 3: 実装**（上の「計算の順」のとおり）．`__init__.py` の再輸出に `answered_pieces`・`candidate_pieces`・`sleep_candidates` を足す．

- [ ] **Step 4: 通ることを確かめる**．Run: `python3 -m pytest -q tests`．Expected: 全部 PASS．

- [ ] **Step 5: コミット**．`feat(pc): PC の無操作から睡眠の候補を出す (#22)`

### Task 5: 答える（睡眠にする・ちがう・取り消す）

**Files:**
- Modify: `pc/shiftlock/sleepcand.py`，`pc/shiftlock/i18n/ja.py`，`pc/shiftlock/i18n/ja_kansai.py`，`pc/shiftlock/__init__.py`
- Test: `pc/tests/test_sleep_candidates.py`

**Interfaces:**
- Consumes: `candidate_pieces`・`answered_pieces`（Task 4），`sleeplog._append`・`sleep_marks`・`sleep_sessions`，`Store.log_event`，`timeutil.fmt`・`fmt_d`・`fmt_dur`
- Produces（`piece` は `(piece_start, piece_end)`，`added` は `[(時刻, "neru"｜"okita")]`）:
  - `accept_candidate(cfg, store, now, piece, start, end, via="app") -> tuple[bool, str, list[tuple[datetime, str]]]`
  - `dismiss_candidate(cfg, store, now, piece, via="app") -> tuple[bool, str]`
  - `undo_candidate(cfg, store, now, piece, added, via="app") -> tuple[bool, str]`

文面（`ja.py`．`ja_kansai.py` は右）．先頭の `[shiftlock] ` は付けない（画面だけが使う）．`{start}` は `fmt_d`，`{end}` は `fmt`，`{dur}` は `fmt_dur`．

| キー | 標準語 | 関西弁 |
|---|---|---|
| `SLEEPCAND_RECORDED` | `{start}〜{end}（{dur}）を睡眠として記録したよ。` | `{start}〜{end}（{dur}）を睡眠として記録したで。` |
| `SLEEPCAND_RECORDED_SINGLE` | `{start} に寝た、{end} に起きた、で記録したよ。前後の記録と重なって、ひと続きの睡眠にはならなかった。` | `{start} に寝た、{end} に起きた、で記録したで。前後の記録と重なって、ひと続きの睡眠にはならへんかった。` |
| `SLEEPCAND_BAD_RANGE` | `時刻は {start}〜{end} の中で、寝た時刻を起きた時刻より前にしてね。` | `時刻は {start}〜{end} の中で、寝た時刻を起きた時刻より前にしてな。` |
| `SLEEPCAND_TOO_LONG` | `{hours} 時間を超える睡眠は記録できないよ。時刻を直してね。` | `{hours} 時間を超える睡眠は記録でけへんで。時刻を直してな。` |
| `SLEEPCAND_FUTURE` | `まだ来ていない時刻は記録できないよ。` | `まだ来てへん時刻は記録でけへんで。` |
| `SLEEPCAND_STALE` | `候補が変わったよ。一覧を見直してね。` | `候補が変わったで。一覧を見直してな。` |
| `SLEEPCAND_DISMISSED` | `{start}〜{end} は睡眠にしない、で覚えたよ。` | `{start}〜{end} は睡眠にせえへん、で覚えたで。` |
| `SLEEPCAND_UNDONE` | `{start}〜{end} の答えを取り消したよ。` | `{start}〜{end} の答えを取り消したで。` |
| `SLEEPCAND_UNDO_NONE` | `取り消す答えが無いよ。` | `取り消す答えが無いで。` |

`accept_candidate` の確かめる順（だめなら `(False, 文, [])` で何も書かない）:

1. `piece` が `candidate_pieces(cfg, store, now)` に無い → `SLEEPCAND_STALE`
2. `piece_start <= start < end <= piece_end` でない → `SLEEPCAND_BAD_RANGE`（`{start}`・`{end}` はかけらの時刻）
3. `end > now` → `SLEEPCAND_FUTURE`
4. `end − start` > `SLEEP_PAIR_MAX_HOURS` 時間 → `SLEEPCAND_TOO_LONG`

書く順: `neru`（`start`．メモ `late <via>`）→ `okita`（`end`．メモ `late <via>`）→ `sleep_cand`（行の時刻 `now`，乗務日 `-`，メモ `yes <piece_start>/<piece_end> <via>`．時刻は `isoformat(timespec="minutes")`）．同じ時刻・同じ種類が `sleep_marks` に既にあれば，その行は足さず `added` にも入れない．返事は，書いた後の `sleep_sessions` で `neru == start` の組が両方そろっていれば `SLEEPCAND_RECORDED`（その組の時刻），そうでなければ `SLEEPCAND_RECORDED_SINGLE`．

`dismiss_candidate`: `piece` が今のかけらに無ければ `(False, SLEEPCAND_STALE)`．あれば `sleep_cand` の `no ...` を書いて `(True, SLEEPCAND_DISMISSED)`．

`undo_candidate`: `piece` が `answered_pieces` に無ければ `(False, SLEEPCAND_UNDO_NONE)`．あれば `added` の各記録を `clear <via>` の行で消し，`sleep_cand` の `undo ...` を書いて `(True, SLEEPCAND_UNDONE)`．

- [ ] **Step 1: 失敗するテストを書く**

```python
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
    ok, _, _ = sl.accept_candidate(cfg, store, dt(NOW), PIECE, dt("2026-12-01 02:00"), dt("2026-12-01 07:00"))
    assert ok and sl.sleep_candidates(cfg, store, dt(NOW)) == []   # 23:20〜02:00 の残りを再び出さない


def test_accept_refusals_write_nothing():
    cp, cfg, store = _setup()
    cases = [((PIECE[0], PIECE[1] + timedelta(minutes=1)), PIECE[0], PIECE[1], M.SLEEPCAND_STALE),
             (PIECE, PIECE[0] - timedelta(minutes=1), PIECE[1], None),      # 範囲の外
             (PIECE, PIECE[1], PIECE[0], None)]                             # 開始が終わりより後
    for piece, s, e, want in cases:
        ok, text, added = sl.accept_candidate(cfg, store, dt(NOW), piece, s, e)
        assert not ok and added == [] and (want is None or text == want)
    assert _events(cp) == []


def test_accept_too_long_needs_edit():
    cp, cfg = free_env(); store = sl.Store(cp)
    _tick(store, "2026-11-27 22:00", 0); _tick(store, "2026-11-30 22:02", 120)
    piece = (dt("2026-11-27 22:00"), dt("2026-11-30 22:00")); now = dt("2026-11-30 23:00")
    ok, text, _ = sl.accept_candidate(cfg, store, now, piece, *piece)
    assert not ok and text == M.SLEEPCAND_TOO_LONG.format(hours=24) and _events(cp) == []
    ok, _, _ = sl.accept_candidate(cfg, store, now, piece, dt("2026-11-29 23:00"), dt("2026-11-30 07:00"))
    assert ok


def test_double_accept_is_refused():
    cp, cfg, store = _setup()
    assert sl.accept_candidate(cfg, store, dt(NOW), PIECE, *PIECE)[0]
    n = len(_events(cp))
    ok, text, added = sl.accept_candidate(cfg, store, dt(NOW), PIECE, *PIECE)
    assert not ok and text == M.SLEEPCAND_STALE and added == [] and len(_events(cp)) == n


def test_dismiss_then_undo_brings_it_back():
    cp, cfg, store = _setup()
    assert sl.dismiss_candidate(cfg, store, dt(NOW), PIECE)[0]
    assert sl.sleep_candidates(cfg, store, dt(NOW)) == []
    assert not sl.dismiss_candidate(cfg, store, dt(NOW), PIECE)[0]          # もう候補に無い
    assert sl.undo_candidate(cfg, store, dt(NOW), PIECE, [])[0]
    assert len(sl.sleep_candidates(cfg, store, dt(NOW))) == 1
    assert sl.undo_candidate(cfg, store, dt(NOW), PIECE, []) == (False, M.SLEEPCAND_UNDO_NONE)


def test_undo_accept_clears_only_what_it_added():
    cp, cfg, store = _setup()
    store.log_event("-", "neru", dt("2026-11-30 23:30"), "free-day")
    _, _, added = sl.accept_candidate(cfg, store, dt(NOW), PIECE, dt("2026-11-30 23:30"), PIECE[1])
    assert sl.undo_candidate(cfg, store, dt(NOW), PIECE, added)[0]
    assert sl.sleep_marks(cfg, store) == [(dt("2026-11-30 23:30"), "neru")]  # 前からあった記録は残る


def test_existing_readers_ignore_sleep_cand_lines():
    cp, cfg, store = _setup()
    before = (sl.sleep_marks(cfg, store), sl.departures(store), sl.build_report(cfg, store, dt(NOW), days=7))
    sl.dismiss_candidate(cfg, store, dt(NOW), PIECE)
    sl.undo_candidate(cfg, store, dt(NOW), PIECE, [])
    assert (sl.sleep_marks(cfg, store), sl.departures(store), sl.build_report(cfg, store, dt(NOW), days=7)) == before
```

- [ ] **Step 2: 落ちることを確かめる**．Expected: `AttributeError: ... accept_candidate`．
- [ ] **Step 3: 実装**（文面を 2 つの言語ファイルに足し，3 つの関数を書く．`__init__.py` に再輸出）．
- [ ] **Step 4: 通ることを確かめる**．Run: `python3 -m pytest -q tests`．Expected: 全部 PASS（`test_i18n_lang.py` の言語間のキー・差し込みの検査，`test_export_native.py` の `--check` を含む．`SLEEPCAND_` はまだ書き出しの対象に入れないので，`native/shared/` は変わらない）．
- [ ] **Step 5: コミット**．`feat(pc): 睡眠の候補に答える処理（睡眠にする・ちがう・取り消す）を足す (#22)`

### Task 6: 文書と P1 の締め

**Files:**
- Modify: `docs/pc-spec.md`（§6.5 の後に「6.6 睡眠の候補」，§12 の設定の表，テストの一覧），`pc/README.md`，`pc/shiftlock/sleeplog.py:1-7`（冒頭の説明に 1 行）

- [ ] **Step 1:** `docs/pc-spec.md` に §6.6 を書く．中身は設計 §5（無操作区間の決まり，引くもの，片方だけの記録に合わせる，一覧の項目，答え方，`events.log` の行）と §11（限界）．「レポートの集計は変えない」「自動では書かない」「通知しない」を明記する．§12 の表に `sleep_candidates.min_hours`／`lookback_days`（2／7）．テストの一覧に `pc/tests/test_sleep_candidates.py` と件数．
- [ ] **Step 2:** `pc/README.md` の設定の説明に `sleep_candidates` を足す．`sleeplog.py` の冒頭に「PC の無操作から出すのは候補だけ（`sleepcand.py`）．記録になるのは本人が選んだものだけ」の 1 行．
- [ ] **Step 3:** 全体のテスト．Run: `python3 -m pytest -q tests`．Expected: 全部 PASS．
- [ ] **Step 4:** コミット．`docs(pc): 睡眠の候補の仕様を書く (#22)`
- [ ] **Step 5:** 本人に確かめてから push と PR（`dev` 向け．本文に設計・テストの件数・やっていないこと）．ロジックの変更なので Copilot レビューを 1 回依頼する．マージ後，issue #22 の P1 にチェックとコメント（PR 番号）．

---

## P2: C# Core（ブランチ `feature/sleep-candidates-core`．P1 のマージ後）

### ファイルの割り当て

| ファイル | 役割 |
|---|---|
| `pc/tools/export_native.py` | `SLEEPCAND_` を書き出す．`docs/test-vectors/sleep.json` を足す |
| `native/shiftlock.Core/Phone.cs` | iPhone の記録を読むだけの `ReadMarks` を取り出す |
| `native/shiftlock.Core/SleepLog.cs`（新規） | `sleep_marks`・`sleep_sessions` |
| `native/shiftlock.Core/Store.cs`・`Confirm.cs`・`Usage.cs`・`ShiftConfig.cs` | `Departures`，`ShiftStates`・`AwayIntervals`，`GapsFromTicks`，設定 |
| `native/shiftlock.Core/SleepCandidates.cs`（新規） | 一覧・睡眠にする・ちがう・取り消す |
| `native/shiftlock.Core.Tests/SleepLogTests.cs`・`SleepCandidatesTests.cs`（新規） | ベクタのテスト |

### Task 7: テストベクタと文面の書き出し

**Files:**
- Modify: `pc/tools/export_native.py`，`pc/tests/test_export_native.py`（ファイルの一覧を持っていれば）
- Create（生成物）: `docs/test-vectors/sleep.json`．更新: `native/shared/messages.ja.json`・`messages.ja_kansai.json`

**Interfaces:**
- Produces: `sleep.json` の 4 つの組．時刻は `_iso`（既存の書き方）．

| 組 | input | expect |
|---|---|---|
| `marks` | `{}` | `{"marks": [[時刻, 種類], ...], "sessions": [{"neru": 時刻｜null, "okita": 時刻｜null}, ...]}` |
| `spans` | `{"keep_holes": bool, "game_idle_minutes": 数｜null, "away": [[開始, 終わり], ...], "rows": [[時刻, idle, game], ...]}` | `{"gaps": [[開始, 終わり], ...]}` |
| `candidates` | `{"now"}` | `{"candidates": [{"start", "end", "piece_start", "piece_end", "too_long"}, ...]}` |
| `answers` | `{"steps": [{"op": "accept"｜"dismiss"｜"undo", "now", "piece": [開始, 終わり], "start"?, "end"?}, ...]}`（`undo` の `added` は，同じ場面で直前に成功した `accept` の `added`．無ければ空） | `{"results": [{"ok", "text", "added"?}, ...], "events": [行, ...], "candidates": [...最後の now での一覧]}` |

- [ ] **Step 1:** `PREFIXES` に `"SLEEPCAND_"` を足す．`build_vectors` に `"sleep.json"` を足し，場面の行（`_sleep_marks_rows`・`_sleep_spans_rows`・`_sleep_candidate_rows`・`_sleep_answer_rows`）を書く．場面は P1 のテスト（Task 3〜5）と同じ状況を全部入れ，加えて `marks` には `sleeplog.sleep_marks` の分岐（`sleep_at` のメモの時刻，乗務日つきの `okita` のメモ `neru HH:MM-HH:MM`／`phone ...`／`auto ...`，`undo`，`clear`，`clear` の後の `phone`，`mood.csv`，壊れた行）を `test_sleep_reported.py` の場面から移す．関西弁の場面を `answers` に 1 つ．
- [ ] **Step 2:** 書き出す．Run（WSL）: `python3 pc/tools/export_native.py`．Expected: `docs/test-vectors/sleep.json` ができ，`native/shared/messages.*.json` に `SLEEPCAND_*` が入る．
- [ ] **Step 3:** Run: `python3 -m pytest -q tests`．Expected: 全部 PASS（`--check` が通る）．
- [ ] **Step 4:** コミット．`test(native): 睡眠の記録と候補のテストベクタを書き出す (#22)`

### Task 8: 睡眠の記録を読む側（C#）

**Files:**
- Modify: `native/shiftlock.Core/Phone.cs`
- Create: `native/shiftlock.Core/SleepLog.cs`，`native/shiftlock.Core.Tests/SleepLogTests.cs`

**Interfaces:**
- Produces:
  - `Phone.ReadMarks(ShiftConfig cfg) -> IReadOnlyList<(DateTime T, string Kind, string? Arg)>`（`phone.read_phone_marks` と同じ並び・同じ捨て方．`ImportMarks` はこれを使う形に直す）
  - `public sealed record SleepSession(DateTime? Neru, DateTime? Okita);`
  - `SleepLog.Marks(ShiftConfig cfg, Store store) -> IReadOnlyList<(DateTime T, string Kind)>`（`sleeplog.sleep_marks`）
  - `SleepLog.Sessions(IEnumerable<(DateTime T, string Kind)> marks) -> IReadOnlyList<SleepSession>`（`sleeplog.sleep_sessions`）
  - `SleepLog.PairMaxHours = 24`，`SleepLog.RedoHours = 2`

- [ ] **Step 1:** 失敗するテスト．`SleepLogTests` に `[Theory] [MemberData]` で `Vectors.Cases("sleep.json", "marks")` を回し，`Vectors.Materialize(files)` のフォルダで `SleepLog.Marks` と `SleepLog.Sessions(marks)` を呼び，`expect.marks`・`expect.sessions` と比べる（`RecordsTests.cs` と同じ作り）．
- [ ] **Step 2:** Run: `dotnet test native --filter SleepLogTests`．Expected: コンパイルエラー（`SleepLog` が無い）．
- [ ] **Step 3:** 実装．`pc/shiftlock/sleeplog.py:35-147` を 1 行ずつ対応させて移す（`_UNDO_WINDOW` 80 分，`_SPAN_END` の正規表現は `[GeneratedRegex]`）．
- [ ] **Step 4:** Run: `dotnet test native`．Expected: 全部 PASS（`PhoneTests`・`TickVectorTests` の `phone` が変わらず通る）．
- [ ] **Step 5:** コミット．`feat(native): 睡眠の記録を読む処理（sleep_marks・sleep_sessions）を Core に移す (#22)`

### Task 9: 候補の材料（C#）

**Files:**
- Modify: `native/shiftlock.Core/Store.cs`，`Confirm.cs`，`Usage.cs`，`ShiftConfig.cs`
- Test: `native/shiftlock.Core.Tests/SleepCandidatesTests.cs`（`spans` の組），`ConfigTests.cs`

**Interfaces:**
- Produces:
  - `Store.Departures() -> (HashSet<(string Day, string At)> Shuppatsu, HashSet<string> Kitaku)`（`store.departures`）
  - `Confirm.ShiftStates(ShiftConfig cfg, Store store, DateTime now, IReadOnlyDictionary<string, Plan> planByDay) -> Dictionary<string, string>`
  - `Confirm.AwayIntervals(ShiftConfig cfg, Store store, IReadOnlyDictionary<string, Plan> planByDay, IReadOnlyDictionary<string, string> states) -> List<(DateTime Start, DateTime End)>`
  - `Usage.GapsFromTicks(IReadOnlyList<(DateTime T, JsonObject Rec)> ticks, IReadOnlyList<(DateTime Start, DateTime End)> away, TimeSpan? gameIdle, bool keepHoles = false) -> List<(DateTime S, DateTime E)>`
  - `ShiftConfig.SleepCandidateMin`（`TimeSpan`），`ShiftConfig.SleepCandidateLookbackDays`（`int`）．丸め方は `candidate_settings` と同じ

- [ ] **Step 1:** 失敗するテスト．`spans` の組を `Usage.GapsFromTicks` に通して `expect.gaps` と比べる．`ConfigTests` に既定値（2 時間・7）・壊れた値・上限 31・保存期間での丸めの 4 件．
- [ ] **Step 2:** Run: `dotnet test native --filter "SleepCandidatesTests|ConfigTests"`．Expected: コンパイルエラー．
- [ ] **Step 3:** 実装（Python 版の Task 1〜3 と同じ判定．`Usage.ShiftAway` が `events.log` を読んでいる部分は `Store.Departures` を使う形に寄せてよい．寄せるなら `UsageTests`・`TickVectorTests` が変わらず通ること）．
- [ ] **Step 4:** Run: `dotnet test native`．Expected: 全部 PASS．
- [ ] **Step 5:** コミット．`feat(native): 睡眠の候補の材料（外出区間・無操作区間・設定）を Core に足す (#22)`

### Task 10: 候補（C#）と P2 の締め

**Files:**
- Create: `native/shiftlock.Core/SleepCandidates.cs`
- Modify: `native/shiftlock.Core.Tests/SleepCandidatesTests.cs`，`docs/native-gap.md`（§5.4）

**Interfaces:**
- Consumes: Task 8・9 の全部，`Store.LogRead`，`Store.AppendEvent`，`Planner.Plans`・`NoSleepIntervals`，`TimeUtil.Subtract`・`Fmt`・`FmtD`・`FmtDur`
- Produces（P3 が使う）:

```csharp
public sealed record SleepCandidate(DateTime Start, DateTime End, DateTime PieceStart, DateTime PieceEnd, bool TooLong);
public sealed record SleepAnswer(bool Ok, string Text, IReadOnlyList<(DateTime T, string Kind)> Added);

public static class SleepCandidates
{
    public static IReadOnlyList<(DateTime S, DateTime E)> Answered(Store store);
    public static IReadOnlyList<(DateTime S, DateTime E)> Pieces(ShiftConfig cfg, Store store, DateTime now);
    public static IReadOnlyList<SleepCandidate> List(ShiftConfig cfg, Store store, DateTime now);
    public static SleepAnswer Accept(ShiftConfig cfg, Store store, Messages m, DateTime now,
        (DateTime S, DateTime E) piece, DateTime start, DateTime end, string via = "app");
    public static SleepAnswer Dismiss(ShiftConfig cfg, Store store, Messages m, DateTime now,
        (DateTime S, DateTime E) piece, string via = "app");
    public static SleepAnswer Undo(ShiftConfig cfg, Store store, Messages m, DateTime now,
        (DateTime S, DateTime E) piece, IReadOnlyList<(DateTime T, string Kind)> added, string via = "app");
}
```

- [ ] **Step 1:** 失敗するテスト．`candidates` の組（`List` の結果）と `answers` の組（各ステップの `ok`・`text`・`added`，終わった後の `events.log` の行，最後の一覧）を比べる．`events.log` の行はバイト単位で同じ（タブ区切り・LF）．
- [ ] **Step 2:** Run: `dotnet test native --filter SleepCandidatesTests`．Expected: コンパイルエラー．
- [ ] **Step 3:** 実装（`pc/shiftlock/sleepcand.py` と同じ順）．`neru`／`okita` の行は `時刻\t-\t種類\tlate app`（行の時刻が記録の時刻）なので，`Store.AppendEvent(at, "-", kind, note)` の `at` に記録の時刻を渡す．
- [ ] **Step 4:** Run: `dotnet test native`．Expected: 全部 PASS．
- [ ] **Step 5:** NativeAOT が壊れていないこと．Run: `dotnet publish native/shl -c Release`．Expected: 警告なし．
- [ ] **Step 6:** `docs/native-gap.md` §5.4 の表に行を足す（S4 は「読む側は済み（#22）．書く側（`record_sleep`・`shl neru/okita <時刻>`）は残り」）．§5.2 の U2 に「『睡眠』ページ（#22）に足す」．
- [ ] **Step 7:** コミット．`feat(native): 睡眠の候補（一覧・睡眠にする・ちがう・取り消す）を Core に移す (#22)`
- [ ] **Step 8:** 本人に確かめてから push と PR（`dev` 向け）．ロジックの変更なので Copilot レビューを 1 回依頼する．マージ後，issue #22 の P2 にチェックとコメント．

---

## P3: 画面（ブランチ `feature/sleep-candidates-page`．P2 のマージ後）

### Task 11: 画面の文面

**Files:**
- Modify: `pc/shiftlock/i18n/ja.py`，`ja_kansai.py`．生成物: `native/shared/messages.*.json`

| キー | 標準語 | 関西弁 |
|---|---|---|
| `APP_NAV_SLEEP` | `睡眠` | `睡眠` |
| `APP_SLEEP_TITLE` | `寝てたかもしれない時間` | `寝てたかもしれへん時間` |
| `APP_SLEEP_HINT` | `PC を触っていなかった時間だよ。選んだものだけ睡眠の記録にする。` | `PC を触ってへんかった時間やで。選んだもんだけ睡眠の記録にする。` |
| `APP_SLEEP_NONE` | `候補は無いよ。` | `候補は無いで。` |
| `APP_SLEEP_ROW` | `{start} – {end}（{dur}）` | 同じ |
| `APP_SLEEP_TOO_LONG` | `{hours} 時間を超えているよ。時刻を直すと記録できる。` | `{hours} 時間を超えてるで。時刻を直したら記録できる。` |
| `APP_BTN_SLEEP_YES` | `睡眠にする` | 同じ |
| `APP_BTN_SLEEP_EDIT` | `時刻を直す` | 同じ |
| `APP_BTN_SLEEP_NO` | `ちがう` | `ちゃう` |
| `APP_SLEEP_EDIT_START` | `寝た` | 同じ |
| `APP_SLEEP_EDIT_END` | `起きた` | 同じ |
| `APP_SLEEP_EDIT_RANGE` | `{start}〜{end} の中で選んでね。` | `{start}〜{end} の中で選んでな。` |

- [ ] **Step 1:** 2 つの言語ファイルに足す（`APP_NAV_REPORT` の近く）．
- [ ] **Step 2:** Run（WSL）: `python3 pc/tools/export_native.py && python3 -m pytest -q tests`．Expected: 全部 PASS．
- [ ] **Step 3:** コミット．`feat(pc): 「睡眠」ページの文面を足す (#22)`

### Task 12: 「睡眠」ページ

**Files:**
- Create: `native/shiftlock.App/SleepPage.xaml`，`SleepPage.xaml.cs`
- Modify: `native/shiftlock.App/MainWindow.xaml`（`NavSleep`，`<local:SleepPage x:Name="SleepPage" Grid.Row="1" Visibility="Collapsed" />`），`MainWindow.xaml.cs`（`ShiftsJson`・`Changed`・`Show`・`Clear`・`InfoBadge`・表示の切り替え・`NavSleep.Content`）

**Interfaces:**
- Consumes: Task 10 の `SleepCandidates`・`SleepCandidate`・`SleepAnswer`
- Produces: `SleepPage.Show(ShiftConfig cfg, Store store, DateTime now) -> int?`（候補の件数．読めなかったら `null`），`SleepPage.Clear()`，`SleepPage.ShiftsJson`，`event Action? Changed`（`ReportPage` と同じ形）

作り（設計 §7.3．`ReportPage.xaml.cs` を手本にする）:

- 行: 左に `APP_SLEEP_ROW`（`{start}` は `Snapshot.DateLabel(日付) + " " + HH:mm`．`{end}` は日付が開始と違うときだけ日付つき），右に「睡眠にする」「時刻を直す」「ちがう」．3 つとも同じ見た目の `Button`（`AccentButtonStyle` を使わない）．`TooLong` の行は「睡眠にする」を出さず，下に `APP_SLEEP_TOO_LONG`．
- 一覧が前と同じ（かけらの列が同じ）なら行を作り直さない．
- 「時刻を直す」は `Flyout`（`SchedulePage.xaml.cs:140-163` と同じ作り）．寝た・起きたのそれぞれに日付（かけらに含まれる日の `ComboBox`）と `TimePicker`（24 時間表示・1 分刻み）．下に `APP_SLEEP_EDIT_RANGE` と「睡眠にする」．選んだ時刻が `PieceStart <= 寝た < 起きた <= PieceEnd` かつ 24 時間以内でなければ「睡眠にする」を押せなくする（最後の判断は Core の `Accept` がする．画面は先に同じ条件を見るだけ）．`Flyout` が開いている間は行を作り直さない．
- 答え: `ReportPage.Run` と同じ（処理中と `PressHold` の間は全部のボタンを押せなくする．押したときに `ShiftConfig.Load` し直す．失敗は `APP_STATE_BUSY`）．返事（`SleepAnswer.Text`）を結果の行に出す．
- 「取り消す」（`APP_BTN_UNDO`）: 直前の答えが成功したときだけ出す．覚えるのは `(piece, added)`．押したら `SleepCandidates.Undo`．次の答え・取り消しの成功・`Clear` で忘れる．
- 候補が無いときは `APP_SLEEP_NONE` の 1 行．
- `MainWindow`: `NavSleep.InfoBadge = n > 0 ? new InfoBadge { Value = n } : null`．アイコンは `Icon="Clock"`．

- [ ] **Step 1:** `SleepPage` と `MainWindow` の変更を書く．
- [ ] **Step 2:** ビルド．Run: `dotnet build native/shiftlock.App -c Debug -p:Platform=x64`（今までのビルドと同じ引数．`native/README.md` を見る）．Expected: 警告・エラーなし．
- [ ] **Step 3:** 候補の計算の重さを測る．合成のフォルダに 38 日ぶん（1 日 288 行）の `log/pc-*.jsonl` を作り，`SleepCandidates.List` の時間を `Stopwatch` で 10 回測る（一時的なテストか `dotnet run` の小さなプログラム．コミットしない）．中央値が 50 ms を超えるなら，`Show` の計算を `Task.Run` に移し結果を `DispatcherQueue` で反映する．超えなければ `ReportPage` と同じく同期のまま．測った値を `docs/native-gap.md` の「確かめたこと」に書く．
- [ ] **Step 4:** コミット．`feat(native): 画面に「睡眠」のページ（寝てたかもしれない時間を選んで記録する）を足す (#22)`

### Task 13: 通しの確認と締め

**Files:**
- Modify: `docs/native-gap.md`（§5.4 に「睡眠ページの結果」），`native/README.md`（ページの説明があれば）

- [ ] **Step 1:** 合成のフォルダを作る（`shifts.json`: `work_weekdays` 空・`lang: ja`，`log/pc-*.jsonl`: 前夜 23:20 が最後の入力・今朝 07:10 に入力・3 日前から 2 日前まで無操作の 2 件ぶん）．`SHIFTLOCK_DIR` をそこに向けて Debug のビルドを起動する．本番のフォルダに向けない．
- [ ] **Step 2:** UI Automation で押して，画面の写しと `events.log` を見る．見ること: メニューの件数が 2／「睡眠にする」→ 返事と `neru`・`okita`・`sleep_cand yes` の 3 行，件数が 1／「取り消す」→ `clear` 2 行と `sleep_cand undo`，件数が 2／「ちがう」→ `sleep_cand no`／24 時間超の行に「睡眠にする」が無く，「時刻を直す」で範囲内の 8 時間を選ぶと記録できる／範囲の外を選ぶと押せない／`state.json` ができていない．
- [ ] **Step 3:** 確かめた結果と，確かめていないこと（明るい配色，拡大率 100% 以外，キーボードだけの操作，発行したビルド）を `docs/native-gap.md` §5.4 に書く．
- [ ] **Step 4:** Run: `dotnet test native` と（WSL）`python3 -m pytest -q tests`．Expected: 全部 PASS．
- [ ] **Step 5:** コミット．`docs(native): 「睡眠」ページで確かめた結果を書く (#22)`
- [ ] **Step 6:** 本人に確かめてから push と PR（`dev` 向け）．画面だけの変更なので Copilot レビューは依頼しない（迷えば本人に聞く）．マージ後，issue #22 の P3 にチェックを入れ，PR 番号・残っていること（S4 の残り・U2・本番への反映は本人）をコメントして閉じる．
