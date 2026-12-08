# 実機検証の準備 (Stage 0〜4 の前提・コマンド・この PC の現状)

更新日: 2026-12-08。[e2e-test-architecture.md](e2e-test-architecture.md) の「最終テスト計画」を、この Windows PC で実行するための具体的な手順。
実行順・合格条件・結果記録のひな形は [実機動作確認シナリオ](device-test-scenarios.md) を参照。
**この文書の作成時点では実機検証を行っていない** (読み取り専用の準備状況の確認だけ)。配信・投稿・外部メッセージ・
音声出力・画面キャプチャ・アプリ起動・OS タスク登録・実データの変更・LLM API 呼び出しはしていない。

## 0. 準備状況の確認 (読み取り専用)

```
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/readiness-probe.ps1
dotnet run --project Live -- --list-devices
```

`readiness-probe.ps1` は OS/SDK・環境変数の**有無のみ** (値は出さない)・ペルソナのファイル有無・記憶ファイルの有無 (DB は開かない)・
loopback の VOICEVOX `/version` と PuruPuru への GET・サウンドデバイス名・OBS のインストール/起動・Studio のポート・保持期限タスクの登録有無を表示し、
blocker があれば exit 1。外部サービスへは接続しない。
プロセス環境を調べる (アプリと同じ条件)。ユーザー環境変数を変更したら Orca/ターミナルを再起動するか現在の PowerShell の `$env:` にも反映する。
HTTP リダイレクトを追わず、応答本文も表示しない。レポート保存が必要な場合だけ `-OutFile <存在しない .json>` を追加する。
Studio の `data/studio.json` の明示設定は環境変数より優先するので、この probe の結果だけで Studio の実効設定を確認したことにはならない。

### この PC の結果 (2026-12-08、独立監査で再確認)

| 項目 | 状態 | 詳細 / 必要な対応 |
| --- | --- | --- |
| Windows / .NET | ok | build 26200 (WGC 可)、.NET SDK 10 あり |
| LLM | ok (設定のみ) | `LLM_PROVIDER=gemini`、`GEMINI_API_KEY` 設定済み。`ANTHROPIC_API_KEY` 未設定。**疎通は未確認** (API を呼んでいない) |
| 予算 | 未設定 | `LLM_PRICE_*` / `LLM_BUDGET_*` 未設定 = 料金推定・アラートなし。リハーサル前に運用者が単価と上限を決める ([llm-budget.md](llm-budget.md)) |
| 安全設定 | ok | `TWEET_DRY_RUN` / `BLOG_DRY_RUN` は dry-run、低遅延発話は無効 |
| ペルソナ | **要対応** | `PERSONA_DIR` 未設定 → 同梱サンプル。ぽとふは sibling `../ai-tuber-potofu` にあるが **soul.md が無く旧 character.md のみ** (警告付き互換読み込み)。Stage 4 前に運用者が [persona-architecture.md の移行手順](persona-architecture.md) で soul.md を用意し `PERSONA_DIR=../ai-tuber-potofu` を設定 |
| 記憶 | ok | `data/default` と `data/potofu` に `memory.json` のみ (DB 未作成)。最初の起動で JSON から DB を作成する。**暗号化するなら最初の起動前に** `MemoryTool key init` → 復旧用コピー退避 → `MEMORY_DB_ENCRYPTION=1` にすれば平文 DB を作らずに暗号化 DB が作られる (JSON と移行バックアップ `.bak` は平文のまま。[memory-encryption.md](memory-encryption.md)) |
| VOICEVOX | **blocker** | エンジン未起動。`%USERPROFILE%\Downloads\voicevox-windows-directml-0.14.10\VOICEVOX\run.exe` が存在 (0.14.10 は古い版。動作は未確認)。`VOICEVOX_EXE_PATH` 未設定 |
| 音声 | ok | VB-CABLE ドライバあり、NAudio の出力デバイスに `CABLE Input (VB-Audio Virtual Cable)`。別に `Voicevox (Elgato Virtual Audio)` もあるが既定の部分一致 `CABLE Input` とは重ならない |
| PuruPuru | 未起動 | `../../rotejin/PuruPuruPNGTuber/run_local_server.bat` あり、Python 3.14.6 (`py -3`)。`PURUPURU_PATH` 未設定 |
| OBS | ok (未起動) | インストール済み |
| Studio | ok | ポート 5100 空き |
| YouTube / X | 未設定 | `YOUTUBE_API_KEY`・X の認証情報なし → Stage 3b は不可、TwitterBot は dry-run のみ |
| 保持期限タスク | 未登録 (任意) | `MemoryTool schedule` で生成可。登録は運用者の判断 |

## 1. 前提 (人が用意するもの)

1. `PERSONA_DIR` を本番ペルソナに向け、soul.md の移行をレビュー済み (上表)。
2. VOICEVOX エンジン: `VOICEVOX_EXE_PATH=<...>\VOICEVOX\run.exe` (または手で起動)。`http://127.0.0.1:50021/version` が応答すること。
3. PuruPuru: `PURUPURU_PATH=<...>\PuruPuruPNGTuber\run_local_server.bat`。操作画面 (`http://127.0.0.1:8223/`) でマイク入力に **CABLE Output** を選び、口パクさせる間は操作画面を開いたままにする。
4. OBS: ブラウザソース `http://127.0.0.1:5100/overlay` (1920x1080)。Stage 3c は別途、人が配信先のテスト設定を確認して開始する。
5. 予算: `LLM_BUDGET_TOKENS` (と単価があれば `LLM_BUDGET_COST`) をリハーサル用に小さく設定。アラートは止めないので、超えたら運用者が停止する。
6. 実機の音が出る段階 (Stage 1 以降) では、**CABLE Input に流れる音が配信・通話に乗らない状態**にしておく (OBS は配信停止中、他アプリのマイクに CABLE Output を選んでいない)。

## 2. 手順と合格条件

| Stage | コマンド | 合格条件 | 外部影響 |
| --- | --- | --- | --- |
| 0 | `dotnet build AiTuber.sln` / `dotnet test AiTuber.sln` / `scripts/readiness-probe.ps1` / `dotnet run --project Live -- --list-devices` | エラー 0・全テスト合格・probe の blocker 0 | なし |
| 0 (LLM) | Stage 2 の manual セッションで短いコメントを 1 件送る | 実効プロバイダ/モデルで応答する。発話・停止時要約・再試行で複数回の課金があり得る | LLM API・ローカル音声・記憶更新 |
| 1 | 下記の完全な StageCheck コマンド | audio / lipsync の report.json が `pass: true`、JPEG で口の形の違いを目視確認。領域と測定値を記録 | VOICEVOX 合成・CABLE Input へ音声・ローカル画像保存 |
| 2 | `dotnet run --project Studio -- --open` → まとめて起動 → 配信開始 (manual) → コメント注入。並行して `StageCheck -- --snapshot "OBS"` | 応答が発話・口パク・字幕表示。停止で配信メモ候補が保留として保存 | LLM API・ローカル音声 |
| 3a | `dotnet run --project Live -- --twitch <自分のチャンネル>` | 匿名 Twitch 入力を取得し応答する。Studio の音声セッションを先に停止 | Twitch 読み取り・LLM API・音声・記憶更新 |
| 3b | `dotnet run --project Live -- --youtube <videoId>` | 接続後のコメントのみ取得、クォータ消費を記録。対象で live chat が利用可能なことが前提 (限定公開だけでは保証しない) | YouTube API・LLM API・音声・記憶更新 |
| 3c | OBS で帯域テスト / 限定公開へ実際に配信 | 視聴側で映像・音声・口パク・字幕を確認 | **実配信 (人が開始)** |
| 4 | 告知なし短時間枠で通し → 停止 → 配信メモ候補をレビュー・承認 → `$env:TWEET_DRY_RUN='1'` → `dotnet run --project TwitterBot -- --once` | 30 分完走、dry-run のツイートに承認済みメモが反映 | **実配信**・LLM API (dry-run でも生成は課金) |

記録: `$env:SESSION_RECORD='1'` (CLI は `--record` も可) で `data/<slug>/sessions/` に観測記録、`dotnet run --project Evaluate -- --report "data/<slug>/sessions/<record>.jsonl"` で評価記録の下書き ([evaluation.md](evaluation.md))。
LLM の使用量・推定料金は Studio の各パネルと CLI の終了時表示で確認する。

### この PC で人が実行する順序 (Stage 1〜2)

以下は実音声・画面取得・LLM 呼び出し・記憶更新を伴うリハーサル用。今回の監査では実行していない。リポジトリルートの PowerShell で実行する。

1. 本番ペルソナの soul.md をレビューしてから `$env:PERSONA_DIR='../ai-tuber-potofu'` を設定する。暗号化するかは**記憶を初めて使う前に**決める (上表)。未移行の本番 DB があれば、ここで自動移行を試さず [暗号化手順](memory-encryption.md) を先に完了する。
2. 配信・通話に音が乗らない状態で次を設定し、VOICEVOX / PuruPuru を手で起動する。StageCheck の話者は既定 3 (人格の声を検証するときは `--speaker <ID>` を明示)。

```powershell
$env:TWEET_DRY_RUN='1'
$env:BLOG_DRY_RUN='1'
$env:LIVE_LOW_LATENCY_SPEECH='0'
$env:VOICEVOX_EXE_PATH=Join-Path $env:USERPROFILE 'Downloads\voicevox-windows-directml-0.14.10\VOICEVOX\run.exe'
$env:PURUPURU_PATH=(Resolve-Path '../../rotejin/PuruPuruPNGTuber/run_local_server.bat').Path
$env:VOICEVOX_URL='http://127.0.0.1:50021'
```

3. PuruPuru の操作画面を開いたまま、入力を **CABLE Output** にする。下記で可視ウィンドウ名を確認して `"PuruPuru"` を実際に一致するタイトル片へ置き換える。十分長いテスト文で指定枚数が揃うか確認する。

```powershell
dotnet run --project StageCheck -- --list-windows
dotnet run --project StageCheck -- --audio --device "CABLE Input"
dotnet run --project StageCheck -- --lipsync "PuruPuru" --device "CABLE Input" --frames 6 --interval-ms 150 --text "これは口の動きと音声経路を確認するためのローカルテストです。配信は開始していません。ゆっくり口を動かして確認します。"
```

口の周囲に絞る場合は最後のコマンドに `--region x,y,w,h` を追加する。値は**キャプチャ画像に対する 0〜1 の割合** (画面ピクセルではない)。保存 JPEG は領域指定しても全体が写る。
`artifacts/stagecheck/<日時>-<ID>/report.json` の `pass` と画像を確認する。exit 0=合格、1=不合格、2=引数/環境エラー。
口以外の動き・他アプリの音も検出し得る。既定閾値は口パク比率 >3・差分 ≥1、音声比率 >4・RMS ≥0.005 (無音基準 0 は絶対値で判定) で、**閾値変更用 CLI は無い**。実機校正は領域・枚数・間隔・測定値を記録し、閾値を変えるならコード変更と再検証が必要。

4. StageCheck の音声検査終了後に `dotnet run --project Studio -- --open` を実行する。設定画面で人格、プロバイダ/モデル、出力 `CABLE Input` を確認し、配信パネルの入力を `manual`、フリートークを無効にして開始する。短いテストコメントを送ってから停止し、候補が保留で保存されたことを確認する。`manual` の開始は OBS の配信開始操作ではない。停止時の要約でも API が呼ばれ得る。
5. OBS を手で起動し overlay をブラウザソースに追加する。Studio セッション中に、別ターミナルで `dotnet run --project StageCheck -- --snapshot "OBS"` を実行して表示を確認する (画像を保存する)。**Studio の音声セッション中に `--audio` / `--lipsync` は実行しない** (音声ロックで拒否)。

Stage 3〜4 の実配信は別途人が開始する。`Live --twitch/--youtube` は受信側へ投稿しないが、実行全体は LLM 呼び出し・発話・記憶の移行/期限処理/保存を伴う。読み取り専用の準備確認には使わない。

## 3. 実機でしか確認できず、今回も未確認のこと

- LLM (Gemini) の実応答・画像入力・ストリーミング・使用量の実値、レート制限。
- VOICEVOX 0.14.10 での合成、CABLE Input への実出力 (`--audio`)、PuruPuru の口パク (`--lipsync`) と閾値・領域の妥当性。
- Studio からの実起動/停止、発話の非重複、字幕と音声のずれ、OBS ブラウザソースでの表示。
- Twitch/YouTube の実接続・再接続、実配信、記録・評価の実データ。
- 暗号化 DB・保持期限タスク・意味レベルの審査を実データで使うこと (いずれも一時データでのみ検証)。
