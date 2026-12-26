# ネイティブ版で任意の言語を読む Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `shifts.json` の `lang` が配らない言語（`inm`）のとき，実行フォルダの `messages.<lang>.json` を読んでネイティブ版の文面を上書きする．

**Architecture:** 読む側は `shiftlock.Core` の `Messages.Load(lang, dir)`．埋め込みの `ja` を土台に，外のファイルのキーのうち形とプレースホルダが合うものだけ上書きする．書き出す側は `pc/tools/export_native.py --optional <lang> --out <フォルダ>`．画面・トレイ・`shl.exe` は `ShiftConfig.Msg` を使っているので，呼び出しは 2 か所（`ShiftConfig.Load`・`ShlCli.Run`）だけ直す．

**Tech Stack:** C#（.NET 10，xUnit，`System.Text.Json`．`shl.exe` は NativeAOT），Python 3.8+（標準ライブラリのみ，pytest）

**Spec:** [docs/superpowers/specs/2026-11-26-native-optional-lang-design.md](../specs/2026-11-26-native-optional-lang-design.md)．issue #21．ブランチ `feature/native-optional-lang`（`dev` から）

## Global Constraints

- 本物の語録をテスト・コミット・報告に書き写さない．テストは合成の文面（言語名 `zz`）で行う．
- 外のファイルが原因の例外を `Messages.Load` の外に出さない（hook・見張り・画面を落とさない）．
- `ja`・`ja_kansai` の動き，`dir` を渡さない呼び方（`Messages.Load(null)` など）の動きは変えない．
- 引数なしの `export_native.py` と `--check` の結果は変えない（`messages.ja.json`・`messages.ja_kansai.json`・テストベクタに差が出ない）．
- 言語名の決まり: `^[a-z][a-z0-9_]*$`，32 文字まで．ファイルは 1 MB（1,048,576 バイト）まで．
- 文面は C# に直書きしない．`*.cs` は UTF-8・LF，`*.py` は UTF-8・LF・標準ライブラリのみ．コメントは日本語．
- 本番の実行フォルダに向けて動かさない・書き出さない（確かめるのは合成のフォルダ）．
- コミットは日本語，`<型>(スコープ): タイトル (#21)`．`Co-Authored-By` などの行は付けない．

## Review Focus

1. BOM 付きの UTF-8 で保存されたファイル（メモ帳・PowerShell 5.1）→ 読めて上書きされる．
2. 書き出しの途中のファイル（JSON が途中で切れている）→ 標準語で出て落ちない．書き出す側は一時ファイル → 置き換えで書く．
3. 表（`APP_PHASE` など）の一部のキーだけ書かれている → 書かれたキーだけ上書きし，残りは標準語（表ごと置き換えない）．
4. `lang` が `../x`・`Inm`・空文字・33 文字以上 → ファイルを探さず標準語．
5. `--config` で別のフォルダの `shifts.json` を指した → そのフォルダの `messages.<lang>.json` を読む（既定のフォルダのものではなく）．

---

### Task 1: 読む側（`Messages.Load(lang, dir)`）

**Files:**
- Modify: `native/shiftlock.Core/Messages.cs`
- Modify: `native/shiftlock.Core/ShiftConfig.cs:222`
- Modify: `native/shiftlock.Core/ShlCli.cs:75`
- Test: `native/shiftlock.Core.Tests/MessagesTests.cs`，`native/shiftlock.Core.Tests/ShlCliTests.cs`，`native/shiftlock.Core.Tests/ConfigTests.cs`

**Interfaces:**
- Produces: `public static Messages Load(string? lang, string? dir = null)`．`Messages.Lang` は `"ja"`・`"ja_kansai"`・外のファイルを読めた言語名．`ResolveLang` は今のまま（埋め込みの言語だけを返す）．

- [ ] **Step 1: 失敗するテストを書く**（`MessagesTests.cs`．一時フォルダは既存のテスト用の型を使う．言語名は `zz`）

| テスト | 置くファイル（`messages.zz.json`） | 確かめること |
|---|---|---|
| `Load_Optional_OverridesKeysFromFile` | `{"APP_BTN_KITAKU":"ただいま","APP_PHASE":{"free":"ひま"}}` | `Lang == "zz"`．`["APP_BTN_KITAKU"] == "ただいま"`．`Map("APP_PHASE")["free"] == "ひま"`，`Map("APP_PHASE")["hard"]` は `ja` と同じ．書いていないキー（`APP_NO_SHIFT`）は `ja` と同じ |
| `Load_Optional_NoFile_IsJa` | 無し | `Load("zz", dir).Lang == "ja"`．`Load("zz").Lang == "ja"`（`dir` なし） |
| `Load_Optional_BrokenFile_IsJa`（Theory） | `{"APP_BTN_KITAKU":"た`（途中で切れ）／`[1]`／1 MB を超える中身 | `Lang == "ja"`，例外なし，文は `ja` と同じ |
| `Load_Optional_BadKeysFallBackOneByOne` | `{"APP_NEXT_SHIFT":"次 {dya}","APP_BTN_KITAKU":{"a":"b"},"APP_PHASE":"x","NO_SUCH":"y","APP_NO_SHIFT":"{","APP_BTN_NERU":5,"APP_BTN_OKITA":"おは"}` | 知らない名前・形の違い・波かっこの壊れ・数のキーは `ja` と同じ．`m["NO_SUCH"]` は `KeyNotFoundException`．`APP_BTN_OKITA` だけ `"おは"`．`Lang == "zz"` |
| `Load_Optional_PlaceholderSubsetIsAllowed` | `{"APP_NEXT_SHIFT":"次はまだ","CONFIG_NOT_DICT":"{key} は {{}}"}` | 引数を減らした文・`{{` `}}` は通る．`Format("APP_NEXT_SHIFT", ("day","x")) == "次はまだ"` |
| `Load_Optional_BadName_DoesNotLookForFile`（Theory） | `lang` = `"../zz"`・`"Zz"`・`""`・`"z-z"`・33 文字（どれも合うファイルを置いておく） | `Lang == "ja"` |
| `Load_BuiltIn_IgnoresExternalFile` | `messages.ja_kansai.json` に `{"APP_BTN_KITAKU":"x"}` | `Load("ja_kansai", dir)["APP_BTN_KITAKU"]` は埋め込みと同じ |
| `Load_Optional_AcceptsBom` | BOM 付きの `{"APP_BTN_KITAKU":"ただいま"}` | 上書きされる |

表のキーの名前（`APP_BTN_NERU` など）は例．`native/shared/messages.ja.json` に在る，同じ形のキーに読み替える．

`ResolveLang` の Theory（`"inm" → "ja"`）と `Load_ReadsBothLanguages` の `Load("inm").Lang == "ja"` はそのまま残す（`dir` なしは標準語）．

`ConfigTests.cs` に `Load_UsesOptionalMessagesNextToShiftsJson`: 合成のフォルダに `shifts.json`（`"lang":"zz"`）と `messages.zz.json` を置き，`ShiftConfig.Load(...).Msg["APP_BTN_KITAKU"]` が上書きの文，`cfg.Lang == "zz"`．

`ShlCliTests.cs` に `Help_UsesOptionalMessagesFromConfigDir`: `--config <合成のフォルダ>/shifts.json`（`"lang":"zz"`）と，そのフォルダの `messages.zz.json`（`{"CLI_HELP":"へるぷ"}`）で，`help` の標準出力が `"へるぷ\n"`．環境変数 `SHIFTLOCK_DIR` は別の（ファイルの無い）フォルダに向けておく．

- [ ] **Step 2: 落ちることを確かめる**

Run: `dotnet test native --filter "FullyQualifiedName~MessagesTests|FullyQualifiedName~ConfigTests|FullyQualifiedName~ShlCliTests"`
Expected: 足したテストがコンパイルエラー（`Load` に引数 2 つの形が無い）

- [ ] **Step 3: `Messages.Load(string? lang, string? dir = null)` を実装する**

- `lang` が埋め込みの言語 → 今までどおり．`dir` は見ない．
- それ以外で，名前が決まりに合い（正規表現は使わず文字を順に見る．`shl.exe` の起動時間のため），`dir` が空でなく，`Path.Combine(dir, $"messages.{lang}.json")` が在り，1 MB 以下 → 埋め込みの `ja` を読んだ上に重ねる．ストリームで `JsonDocument.Parse` する（BOM を飛ばすため）．
- 重ねる条件はキーごと: `ja` に同じキーが同じ形で在る／値が文字列／`Fill` と同じ規則で読めて，`{name}` の名前が `ja` の同じキー（表は同じ中のキー）の名前に含まれる．表で `ja` に無い中のキーは捨てる．
- ファイルを開く所から重ね終わるまでの例外は全部受けて，`ja` だけの `Messages`（`Lang == "ja"`）を返す．途中まで重ねたものは返さない．
- プレースホルダの名前を取り出す処理は `Fill` と規則を共有する（同じ走査を 2 つ書かない）．
- `Lang` と `FallbackLang` の説明のコメントを今の動きに直す．

- [ ] **Step 4: 呼び出しを直す**

- `ShiftConfig.cs:222`: `Messages.Load(JsonX.Str(raw["lang"]), Path.GetDirectoryName(full))`
- `ShlCli.cs:75`: `Messages.Load(ReadLang(configPath), Path.GetDirectoryName(Path.GetFullPath(configPath)))`
- ほかの `Messages.Load(null)`（設定を読む前・読めないときの仮の文面）は変えない．設定が読めているのに `Load(null)` の文面を使っている所を見つけたら，直さずに報告に書く．

- [ ] **Step 5: 通ることを確かめる**

Run: `dotnet test native`
Expected: 全部 PASS（既存のテストも）

- [ ] **Step 6: コミット**

`feat(native): 実行フォルダの messages.<lang>.json で文面を上書きできるようにする (#21)`

---

### Task 2: 書き出す側（`export_native.py --optional`）

**Files:**
- Modify: `pc/tools/export_native.py`
- Modify: `.gitignore`（`messages.inm.json` を足す）
- Test: `pc/tests/test_export_native.py`

**Interfaces:**
- Produces:
  - `build_optional_messages(words: dict) -> tuple[dict, list[str]]`．`words` は言語ファイルが定義している `{キー: 値}`．戻り値は（書き出す `{キー: 文字列 または {キー: 文字列}}`，ネイティブ版で標準語になるキーの警告の行）．
  - `optional_words(lang: str) -> dict`．`lang` が `i18n.OPTIONAL_LANGS` に無い・ファイルが手元に無いときは `ValueError`．
  - `main(["--optional", lang, "--out", dir]) -> int`．

- [ ] **Step 1: 失敗するテストを書く**（`inm.py` が無い環境でも通ること．合成の辞書と `monkeypatch` を使う）

| テスト | 確かめること |
|---|---|
| `test_optional_keeps_only_native_keys` | `build_optional_messages({"APP_BTN_KITAKU":"た","MENU_TITLE":"め","PHASE_FREE_CTX":"c","APP_PHASE":{"free":"ひ"}})` の 1 つ目が `{"APP_BTN_KITAKU":"た","APP_PHASE":{"free":"ひ"}}`（名前順），警告は空 |
| `test_optional_warns_keys_native_will_skip` | `{"APP_NEXT_SHIFT":"次 {dya}","APP_BTN_KITAKU":{"a":"b"},"APP_PHASE":{"nai":"x"}}` → 3 つとも書き出しには入り，警告が 3 行（キーの名前を含む） |
| `test_optional_rejects_bad_template` | `{"APP_NEXT_SHIFT":"次 {x:02d}"}` → `ValueError`（`build_messages` と同じ決まり） |
| `test_optional_words_rejects_unknown_or_missing` | `optional_words("ja")`・`optional_words("xx")` は `ValueError`．`inm` はファイルが無ければ `ValueError`（在る環境では辞書が返る．どちらでも通る書き方にする） |
| `test_main_optional_writes_file` | `optional_words` を合成の辞書に差し替え，`main(["--optional","inm","--out",str(tmp_path)]) == 0`．`tmp_path/"messages.inm.json"` のバイト列が `render(...)` と同じ（LF・インデント 1）．一時ファイルが残っていない |
| `test_main_optional_refuses_repo_and_needs_out` | `--out` がリポジトリの中（`ex.SHARED`）→ 1 で何も書かない．`--optional` だけ・`--out` だけ・`--check` との併用 → 終了コード 2（argparse の誤り） |
| `test_main_optional_missing_file_is_1` | `optional_words` が `ValueError` → `main` は 1，標準エラーに理由 |
| `test_default_outputs_do_not_include_optional` | `outputs()` のパスに `messages.inm.json` が無い |

- [ ] **Step 2: 落ちることを確かめる**

Run（WSL）: `source .venv/bin/activate && cd pc && python3 -m pytest -q tests/test_export_native.py`
Expected: 足したテストが `AttributeError`（`build_optional_messages` が無い）

- [ ] **Step 3: 実装する**

- `build_messages` の「絞る → 形を確かめる → 名前順」を関数に取り出し，`build_optional_messages` と共有する．
- 警告にするのは C# が重ねないキー: `ja` の書き出し（`build_messages("ja")`）に無い／形が違う／`{name}` に `ja` の同じキーに無い名前がある／表の中のキーが `ja` に無い．
- `main`: `--optional` と `--out` は組で必須，`--check` とは併用不可．`--out` を絶対パスにして，リポジトリの中なら断る（1）．書くのは一時ファイル（同じフォルダ）→ `os.replace`．書いたパスを標準出力に，警告を標準エラーに出す．
- 冒頭の説明（docstring）に使い方を足す．`LANGS` の横のコメントを直す．

- [ ] **Step 4: 通ることを確かめる**

Run（WSL）: `source .venv/bin/activate && cd pc && python3 -m pytest -q tests`，続けてリポジトリ直下で `python3 pc/tools/export_native.py --check`
Expected: 全部 PASS．`--check` は終了コード 0（生成物に差なし）

- [ ] **Step 5: コミット**

`feat(pc): export_native.py に任意の言語の書き出し（--optional）を足す (#21)`

---

### Task 3: 通しの確認と文書

**Files:**
- Modify: `docs/native-gap.md`（§6 の `inm.py` の行）
- Modify: `native/README.md`（置き方．入れ替えたら画面とトレイを起動し直す）
- Modify: `CLAUDE.md`（「文体」に 1 行）

- [ ] **Step 1: `shl.exe` を発行する**

Run: `dotnet publish native/shl -c Release`
Expected: 警告なし

- [ ] **Step 2: 合成のフォルダで通す**（scratchpad に作る．本番の `shiftlock.exe`・Agent が動いていないことを先に見る）

- `shifts.json`（`"lang":"zz"`）と `messages.zz.json`（`CLI_HELP` と `STATUS_` のどれか 1 つを合成の文に）を置く．
- `SHIFTLOCK_DIR` を向けて `shl.exe help`・`shl.exe status` → 上書きの文が出る．`messages.zz.json` を消す → 標準語で出る．壊れた中身にする → 標準語で出て終了コード 0．
- 画面（Debug のビルド）を同じフォルダに向けて起動し，上書きしたボタンの文が出ることを写しで見る．

- [ ] **Step 3: 起動時間を測る**

`shl.exe help` を 30 回，`lang: zz`（外のファイルあり）と `lang: ja` で測り，中央値を比べる（S1 の測り方と同じ）．結果を `docs/native-gap.md` §6 に 1 行で書く．

- [ ] **Step 4: 文書を直す**

設計書 §8 の 3 つ．`docs/native-gap.md` §6 は【未決】を外し，設計書への参照と Step 3 の結果を書く．

- [ ] **Step 5: 全部のテストを通してコミット**

Run: `dotnet test native` と（WSL）`python3 -m pytest -q tests`
`docs(native): 任意の言語の置き方と確かめた結果を書く (#21)`

- [ ] **Step 6: レビューと PR**

code-reviewer を 1 回（ブランチ全体）．CRITICAL・HIGH を直してから `dev` への PR を作る（push と PR は本人に確かめてから）．
