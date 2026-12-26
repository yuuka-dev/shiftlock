# CLAUDE.md（このリポジトリで作業する Claude Code 向け）

## 絶対
- 個人データをコミットしない：`shifts.json`、`log/`、`state.json`、`days.json`、`calendar.json`、`learned.json`、`events.log`、`usage-*.json`、`reports/`、`report.html`、`mood.csv`、`limit.json`、`limit.json.bad`、`limit-games.json`、`claude-busy.json`。設定の例は `pc/shifts.example.json` だけ
- 実行フォルダ `%USERPROFILE%\shift-lock`（WSL からは `/mnt/c/Users/<ユーザー名>/shift-lock`）は本番。直接編集せず、`pc/` を直して `pc/deploy.ps1` で反映する
- hook（UserPromptSubmit）で exit 2 を返すとユーザーのプロンプトが消える。**失敗時に exit 2 にならない**こと（本体が見つからない・設定が壊れてる → exit 0 か 1）。hook を変えたら Git Bash 経由（Windows 版 Claude Code）と WSL 経由の両方で確認する
- `pc/deploy.ps1` は Claude Code の hook を登録しない（#27）．Claude Code から `install-hook` を本物の `~/.claude/settings.json` に向けて実行しない（本人の環境は 2026-12-25 に hook を外してある）．手順と外し方は [docs/pc-spec.md](docs/pc-spec.md) §5.1
- PC を止める処理（ロック／スリープ／シャットダウン）とアプリの減速／一時停止は、**ユーザー本人が `shl enforce on` を対話的に実行し、表示された内容に `y` で同意した乗務にだけ**入れる。既定はオフ。設計は [docs/pc-v11-design.md](docs/pc-v11-design.md) の B
  - 強制を促す通知・質問・Claude への文脈は入れない。出してよいのは「宣言済みの強制の予告」と「実行・解除の報告」だけ
  - Claude Code（hook・会話・Bash）からは強制の宣言・解除・設定変更をしない。`--yes` のような非対話で同意を省く入口も作らない（同意は対話入力のみ）
  - アプリを個別に遅くする・一時停止するのは、本人が宣言した乗務で動作が `throttle`／`suspend` のときだけ。アプリを終了させる処理は入れない。それ以外は声かけだけ

## ファイルの決まり
- `*.ps1` は **UTF-8 BOM 付き・CRLF**（Windows PowerShell 5.1 が日本語を読めるように）
- `*.cmd` は **ASCII のみ・CRLF**（cmd は読み込み時の文字コードが違うので日本語を書かない）
- `*.py` は UTF-8・LF、標準ライブラリのみ（Python 3.8+）
- `pc/shiftlock.py` はエントリだけ。本体は `pc/shiftlock/`（役割ごとのモジュール、依存は基盤 → 判断 → 記録 → 入口の一方向）。ユーザー向け・Claude 向けの文面は `pc/shiftlock/i18n/ja.py` の定数に置き、コードには書かない（入力の語彙・ファイルに書く値・設定の既定値・日付の表記は置かない）。決まりは [docs/superpowers/specs/2026-11-04-pc-refactor-modules-design.md](docs/superpowers/specs/2026-11-04-pc-refactor-modules-design.md)
- PC 版とスマホ版のやりとりは [docs/data-format.md](docs/data-format.md) の形式だけ。形式を変えるならまずそこを直す
- `native/`（C#）の文面は C# に直書きしない。`pc/shiftlock/i18n/` から書き出した JSON（`native/shared/messages.*.json`）で読む。`*.cs`・`*.xaml` は UTF-8・LF。判断は `shiftlock.Core` に置き、画面（`shiftlock.App`）と常駐（`shiftlock.Agent`）には書かない。C# の宣言の入口（enforce on 相当）・再開・強制モードの設定・範囲を広げる操作（app limit add／include）は shl.exe と画面（shiftlock.App）にだけ置く。トレイ・常駐（shiftlock.Agent）・hook には置かない。同意は本人の対話の操作のみ（shl.exe は標準入力がリダイレクトされていたら断る）。画面での同意の確かめ方は設計書で決める。決まるまで画面に宣言・再開・強制モードの設定・範囲を広げる操作を作らない。解除（緊急解除）はトレイに置いてよい。（トレイの解除は 2026-11-17 本人決定。[docs/superpowers/specs/2026-11-17-native-agent-design.md](docs/superpowers/specs/2026-11-17-native-agent-design.md) §4.2。shl.exe と画面の宣言は 2026-11-25 本人決定。[docs/native-gap.md](docs/native-gap.md) §3・§4・§7）

## テスト
- WSL で `source .venv/bin/activate && cd pc && python3 -m pytest -q tests`（全部通してからコミット）。`.venv` はリポジトリ直下に WSL 側で作った仮想環境（`python3 -m venv .venv && .venv/bin/pip install pytest`）。システムの python3 には入れない
- 時刻は全部ローカル時刻（JST）、テストでは `now` を引数で渡す
- C#（`native/`）は Windows 側で `dotnet test native`。Python 版と同じ結果になることを `docs/test-vectors/*.json` で確かめている
- Python 版の判断や、ネイティブ版が使う文面（`pc/tools/export_native.py` の対象のキー）を変えたら `python3 pc/tools/export_native.py` と `python3 pc/tools/make_test_vectors.py`（逆算・フェーズのシナリオ `plan-scenarios.json`）で文面とテストベクタを書き出し直し、一緒にコミットする（ずれは pytest が落ちて知らせる）
- ネイティブ版の画面や Agent を動かして確かめるときは、環境変数 `SHIFTLOCK_DIR` を合成データか本番のコピーのフォルダに向ける。本番の実行フォルダに向けて動かさない。Agent は `SHIFTLOCK_GUARD_TASK` も試験用の名前（`shiftlock-guard-test`）にして、本番のタスクを見に行かせない
- Agent への切り替え（`native/deploy.ps1`・`shiftlock-agent.exe --install`／`--uninstall`）は本人が行う。Claude Code からは実行しない（本番のタスクと自動起動を書き換える）。手順は [native/README.md](native/README.md)
- Python 版との突き合わせは、本番フォルダのコピーに `pc/tools/tick_once.py` と `shiftlock-agent.exe --tick-once` を同じ入力で通す（どちらも本番のフォルダは断る）。実データの値は文書・テスト・コミット・報告に書き写さない

## 文体
- ユーザー向け・Claude 向けの文面は `pc/shiftlock/i18n/` の言語ファイルに置く（コードに直書きしない）。既定は関西弁 `ja_kansai.py`、土台は標準語 `ja.py`。文を足すときは `ja.py`（標準語）と `ja_kansai.py`（関西弁。既存のメッセージに合わせる）の両方に同じ名前で足す。`inm.py`（淫夢語録）は Gemini が足すので触らなくてよい（無いキーは標準語で出る）。`inm.py` はリポジトリで配らない任意の言語（`.gitignore` で除外。コミットしない）。無い環境でも動く・テストが通ること
- ネイティブ版は配らない言語を埋め込まない。`python3 pc/tools/export_native.py --optional inm --out <実行フォルダ>` で書き出した `messages.inm.json` を `shifts.json` と同じフォルダに置くと、標準語に重ねて読む（設計は [docs/superpowers/specs/2026-11-26-native-optional-lang-design.md](docs/superpowers/specs/2026-11-26-native-optional-lang-design.md)）。`messages.inm.json` はコミットしない。テストは合成の言語名（`zz`）と合成の文で書き、本物の語録を書き写さない

## ドキュメント
- PC 版の仕様・ロジック（時刻の逆算、フェーズ、hook の入出力と処理順、tick、レポート）は [docs/pc-spec.md](docs/pc-spec.md)。動作を変えたらここも直す
- v11 で足す機能（事後報告・強制モード・通知音・カレンダー複数・shl ヘルプ）の設計は [docs/pc-v11-design.md](docs/pc-v11-design.md)。上の「絶対」項目は 2026-11-03 に改訂済み
- アプリの減速・一時停止（動作 `throttle`／`suspend`、issue #9）の設計は [docs/superpowers/specs/2026-11-23-native-app-limit-design.md](docs/superpowers/specs/2026-11-23-native-app-limit-design.md)。
- ネイティブアプリ化の言語・構成は [docs/native-app-plan.md](docs/native-app-plan.md)。区切り 2（トレイ常駐の Agent）で決めたこと・レビューで送ったもの・まだ確かめていないことは [docs/native-agent-worklog.md](docs/native-agent-worklog.md)

## 公開
- 開発はこのリポジトリ（非公開）。公開リポジトリには `tools/publish-public.sh` で中身を 1 コミットとして積む（`inm.py` を外し、個人データの名前と `.publish-deny` の語を確かめる）。スクリプトは push しない。push はユーザーに確認してから
