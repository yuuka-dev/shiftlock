# shiftlock

> A sleep-before-shift guard for night-shift workers: a Claude Code hook and a Windows watcher that nudge you to bed and refuse new prompts once you're past your cutoff. Docs and messages are in Japanese.

乗務（タクシー夜勤）の前にちゃんと寝て、ちゃんと出るための見張り役。
開発・ゲーム・配信をやりつつ、乗務予定日は寝てから出る、をシステムで支える。PC は止めへん。声かけと、最低ラインを切ったときの Claude Code の新規プロンプト拒否だけ。

| フォルダ | 中身 | 状態 |
|---|---|---|
| [`pc/`](pc/) | Windows ＋ WSL 版（Claude Code hook、5 分おきの見張り、訪看さん向けレポート、iPhone ショートカット連携） | 運用中 |
| [`native/`](native/) | Windows のネイティブ版（C# / .NET 10、WinUI 3）。Python も WSL も要らない。いまは状態と記録の画面と、トレイ常駐の見張り（5 分おきの見張り・通知・緊急解除。切り替えは [native/README.md](native/README.md)）と、アプリごとの稼働計測（開発・Adobe・ゲームの時間をレポートの帯と列に出す。登録は `shl app`）と、本人が宣言した乗務だけでの対象アプリの減速・一時停止（`shl enforce on throttle|suspend`。アプリは終了させない）まで。設定・レポート・Claude Code hook は `pc/` のまま | 開発中 |
| [`app/`](app/) | Android 版（KMP ＋ Compose Multiplatform）。iOS は Mac が来てから | 計画中 |
| [`docs/`](docs/) | [PC 版の仕様とロジック](docs/pc-spec.md)、[v11 の設計書](docs/pc-v11-design.md)、[v11 の作業記録](docs/pc-v11-worklog.md)、[ネイティブ化の計画](docs/native-app-plan.md)、[データ形式の決まり](docs/data-format.md)、[Android 版の計画](docs/android-plan.md) | |

## PC 版の使い方
詳しくは [pc/README.md](pc/README.md)。リポジトリから実行フォルダ（`%USERPROFILE%\shift-lock`）への反映は:

```powershell
cd <このリポジトリを置いた場所>\pc
powershell -ExecutionPolicy Bypass -File .\deploy.ps1          # コードを反映する（Claude Code の hook は登録しない）
powershell -ExecutionPolicy Bypass -File .\deploy.ps1 -Full    # タスクとプロファイルも登録し直す
```

## テスト
WSL 側で仮想環境を作って実行する（システムの python3 には入れない）。
```bash
python3 -m venv .venv && .venv/bin/pip install pytest   # 初回だけ
source .venv/bin/activate && cd pc && python3 -m pytest -q tests
```

## 個人データについて
記録（ログ・状態・気分・レポート）と個人設定（`shifts.json`：カレンダーの秘密のアドレス入り）は実行フォルダにだけ置き、リポジトリには入れない。`.gitignore` でも弾いてある。

## このリポジトリについて
開発は非公開のリポジトリでやっていて、ここにはその中身を区切りごとにまとめて出している（履歴は 1 回分が 1 コミット）。文書やコードのコメントに出てくる `#20` のような番号は開発側の issue・PR の番号で、ここからは開けない。

## ライセンス
Copyright (C) 2026 Proletariat Yuuka

[GNU General Public License v3.0](LICENSE)（GPL-3.0-only）。使う・直す・配るのは自由。ただし直したものを配るときは、同じ GPL-3.0 でソースも公開すること。無保証。
