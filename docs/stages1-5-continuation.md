# 第1〜5段階 監査後の継続実装 (2026-12-08)

[stages1-5-audit.md](stages1-5-audit.md) の「残る実装差分」のうち、コードだけで実装できるものを実装した記録。
**ローカル実装と自動検証 (fake HTTP・fake 発話・一時 DB・隔離 Studio) の完了であり、実 API・実機・実配信での確認ではない。**
コミット・外部公開・実アカウント・外部送信・実配信・本番データ操作・`soul.md` の変更は行っていない。

以下の初回継続記録の後に、[残る実装差分への追補](#追補-残る実装差分の対応-2026-12-08) を追加した。現在の実装範囲と最終検証は追補を優先する。

## 実装したもの

### 1. トークン使用量 (第3段階「プロバイダ契約」の残り)

| 項目 | 内容 |
| --- | --- |
| 契約 | `ILlmUsageReporter.UsageReported` (`MultiLLMClient/LlmUsage.cs`)。`IChatClient` は変更しない。`LlmProviderContracts` の `ReportsUsage` を3社とも true に変更 |
| 値 | **プロバイダが応答で報告した値だけ**。文字数からの推定・料金換算はしない。入力はキャッシュ分を含む合計、出力は推論トークンを含む合計に正規化し、キャッシュ・推論は内訳として別に持つ |
| Claude | 非ストリーミング/画像/旧 API は `usage`。ストリーミングは `message_start` の入力 + `message_delta` の累計出力。`input_tokens + cache_creation_input_tokens + cache_read_input_tokens` を入力とする |
| Gemini | `usageMetadata` (`promptTokenCount`、`candidatesTokenCount + thoughtsTokenCount`、`cachedContentTokenCount`)。ストリーミングは最後のチャンクの累計値。安全性ブロック等で本文を返さない応答も、失敗にする前に使用量を通知する。200 内の `error` は使用量にしない |
| OpenAI | 実 SDK 2.1.0 の `ChatCompletion.Usage` / ストリーミング最終チャンクの `Usage`。SDK が `stream_options.include_usage: true` を送ることを fake HTTP の要求本文で確認 |
| 途中終了 | 使用量を受け取った後にストリームが失敗・中断・呼び出し側が読むのをやめた場合も、受け取った分を `Completed=false` で 1 回通知する。HTTP エラーなど使用量を受け取れない失敗は通知しない |
| 集計 | `LlmUsageMeter` (スレッドセーフ)。使用量を通知しないクライアント (fake 等) は `supported=false` (0 トークンとは表示しない)。`usage` の無い応答は「使用量なし応答」として数える |
| 表示 | Studio `/api/status` の `live.llmUsage` / `commentary.llmUsage` / `unified.llmUsage` と各パネル。直近セッションの値を停止後も表示し、次の開始で 0 から。Live / GameCommentary の CLI は終了時に1行表示 |

### 2. 実況専用モードの再生開始観測 (第5段階「運用状態の可視化」の制約)

- `IPlaybackAwareSpeaker` (`GameCommentary/ISpeaker.cs`): 出力デバイスの再生開始を通知できる発話先。`VoicevoxSpeaker` は `AudioPlayer.PlayWavAsync(wav, onStarted)` で実装。
- `ICommentaryObserver` を `CommentaryLoop` に任意で注入。キャプチャ開始・再生開始・再生終了・結果 (`spoken` / `partial` / `unobserved` / `rejected` / `failed` / `timeout` / `empty`) を通知する。観測側の例外は実況を止めない。
- 再生開始を通知しない発話先 (`--no-voice` の `NullSpeaker` 等) のターンは **`unobserved`** として記録し、「話した」と断定せず遅延も作らない。Studio は開始時に警告を出す。
- Studio `CommentarySessionHost` は `CommentaryObservationAdapter` で統合セッションと同じ `SessionObservation` 形式 (mode `commentary`) に変換する。遅延の基準は統合と同じ「話題選択 (= キャプチャ開始) → 再生開始」。`/api/status` の `observability.commentary`、`/api/observability` の `commentary`、運用状態パネルの「実況」行に出す。ファイル保存は従来どおり `SESSION_RECORD=1` のときだけ。記録ファイルの検証 (`SessionRecordFile`) は mode `commentary` を受け付ける。
- GameCommentary の **CLI は観測・記録の対象外のまま** (Live を参照しないため)。

### 3. 記憶の言い換え・矛盾検出と想起の精度 (第4段階の残り)

`AiTuber.Core/MemorySimilarity.cs`。LLM・外部辞書を使わない決定的で上限付き (比較 600 文字まで) の文字列処理で、**意味理解ではない**。

| 項目 | 内容 |
| --- | --- |
| 正規化 | NFKC・小文字化・カタカナ→ひらがな・空白/記号の除去 |
| 言い換え候補 | 文字 2-gram の Dice ≥ 0.72 (または表記ゆれだけの差) → 新しい候補に `possible-paraphrase` と相手 ID を付ける。既存の承認済み記憶は変えない |
| 矛盾候補 | 否定表現 (ない/ではない/ません/not/never …) と反対語 (好き/嫌い、得意/苦手、勝った/負けた、like/dislike …) を除いた「核」の Dice ≥ 0.8 で極性だけが違う → `possible-contradiction`。**事実キーの矛盾と同じく相手の承認済み記憶も保留へ戻し、両方を想起しない** (fail-closed。誤検出は運用者の再承認で戻す) |
| 判定不能 | 判定中の例外は `similarity-unchecked` を残して候補を保留のまま保存する (候補は従来どおり自動承認されない) |
| 想起 | 検索語にひらがな/カタカナの両表記と漢字の連なり (猫・歌・元気) を加え、本文を正規化して IDF 重み付きで順位付け。**強い一致 (英数字の語、汎用でない漢字語) が無く、弱い一致 (かなを含む 2 文字組・配信/今日/話 等の汎用語) が 2 未満なら想起しない** (無関係な記憶より記憶なしを選ぶ)。上限・用途・人物・期限・失敗時の記憶なしは従来どおり |
| 精度評価 | `MemorySimilarityTests.固定データでの想起の精度評価`: 8 件の記憶 × 9 問い合わせ (無関係 2 件を含む) で precision / recall を計測し、各 0.85 以上・無関係な問い合わせで 0 件を回帰基準にする。小さな合成データでの基準であり、実配信の精度を示すものではない |
| 表示 | Studio `/memory.html` が関係を日本語で表示 (矛盾の可能性・言い換えの可能性・判定できず・確認済み) |

未実装のまま: 生成要約からの事実キー自動抽出、同義語・略語 (マイクラ/マインクラフト) や言い回しの大きく違う矛盾の検出、数値の矛盾 (誤検出が多いため採用せず)、X/Blog/Reflect の話題検索への全面置換、DB 暗号化、停止中の保持期限タイマー。

### 4. StageCheck (Phase L)

設計 ([e2e-test-architecture.md](e2e-test-architecture.md)) と依存 (GameCommentary の WindowCapture/WGC、Voicevox の VoicevoxClient/AudioPlayer、NAudio 2.3 の WASAPI ループバック) がそろっているため実装した。`StageCheck/` (console、`net10.0-windows10.0.19041.0`、`Medoz.StageCheck`) と `StageCheck.Tests/`、ソリューションに追加済み。

| コマンド | 実装 |
| --- | --- |
| `--list-windows` | `WindowCapture.GetVisibleWindowTitles()` を表示 |
| `--snapshot "<タイトル片>" [...]` | 既定 WGC (`--capture-method` / `CAPTURE_METHOD`) で1枚ずつ JPEG 保存。ファイル名にタイトルを含めない |
| `--screen` | 仮想デスクトップ全体を `CopyFromScreen` で JPEG 保存 (手前のウィンドウ・通知も写る) |
| `--lipsync "<タイトル片>" [--text]` | 先に VOICEVOX で合成 → 無音 N フレーム → 出力デバイスの再生開始通知後に発話中 N フレーム → 幅64のグレースケールで連続差分を比較 (`MotionMetrics.Judge`: 発話時 > 無音時×3 かつ ≥1.0)。フレーム不足は不合格 |
| `--audio [--device]` | WASAPI ループバックで無音時 RMS (1秒) → 再生開始以降の RMS を比較 (`JudgeAudio`: > ノイズ×4 かつ ≥0.005)。録音データは保存しない |

出力は `artifacts/stagecheck/<日時>/` (`artifacts/` は .gitignore 済み) の JPEG と `report.json`。exit code は 0=成功/合格、1=不合格、2=引数・環境の不備 (VOICEVOX 未起動・デバイス/ウィンドウ未発見)。外部投稿・配信開始はしない。

**実機では一度も実行していない** (VOICEVOX・VB-CABLE・PuruPuru・OBS を使う検証、閾値の妥当性、WGC での PuruPuru の撮影可否は未確認)。この作業で実行したのは `--help` (exit 0)、到達不能な VOICEVOX_URL での `--audio` (接続拒否で exit 2、出力ディレクトリを作らない)、不正引数 (exit 2) のみ。`--list-windows` / `--snapshot` / `--screen` は利用者の画面内容を読むため実行していない。

## 検証結果

- `dotnet build AiTuber.sln --no-incremental --nologo -v minimal`: **エラー0・警告2** (未変更 `X/XClient.cs` の CS0169 のみ)。ログ `%USERPROFILE%\AppData\Local\Temp\aituber-continue-1796667873\build.log`。
- `dotnet test AiTuber.sln --no-build --nologo --logger trx`: **11 テストプロジェクト・695 件合格、失敗0/スキップ0** (監査時 641 件から 54 件追加)。Core 190 / Live 123 / Studio 108 / MultiLLMClient 54 / GameCommentary 49 / TwitterBot 46 / BlogBot 39 / Voicevox 33 / Reflect 32 / StageCheck 12 / Setup 9。ログ `...\aituber-continue-1796667873\test.log`、TRX は同ディレクトリの `trx\`。
  - 追加: `UsageReportingTests` 14、`CommentaryObservationTests` 7、`MemorySimilarityTests` 19、`StageCheckTests` 12、Studio 2 (`UnifiedSessionHostTests` のトークン使用量、`SessionHostLifecycleTests` の実況観測)。`ProviderContractTests` は `ReportsUsage` の期待値を true に更新。
- Chrome ヘッドレス (隔離 Studio・キー無し): `node Studio.Tests/browser-smoke.cjs` **11 項目合格** (`%USERPROFILE%\AppData\Local\Temp\aituber-browser-smoke-oCyRps\report.json`)、`node Studio.Tests/memory-browser-smoke.cjs` **7 項目合格** (`...\aituber-memory-browser-xixNZa\report.json`)。新しい使用量表示・実況観測行・関係ラベル専用のブラウザ項目は追加していない (既存項目の回帰のみ)。
- `node --check` (`Studio/wwwroot/app.js` / `memory.js`) 成功。

## 残り (実装しても実機・運用者が必要なもの、未実装のもの)

- 実 API でのトークン使用量の確認 (各社の実応答・キャッシュ・推論トークンの扱い)。モデルごとの単価・料金換算・使用量の上限アラートは未実装。
- StageCheck の実機実行 (Stage 1 の `--audio` / `--lipsync` pass)、閾値の調整、OBS の撮影 (obs-websocket は未対応)。
- 実況専用モードの CLI での観測・記録、実機の再生開始遅延の測定。
- 記憶: 事実キー自動抽出、意味レベルの矛盾・言い換え、実データでの検索精度評価、X/Blog/Reflect の話題検索、DB 暗号化、停止中の保持期限タイマー。
- 第1〜5段階の実機・実配信・運用者の項目 (TODO.md 追加監査の未チェック項目) は変わらず未実施。

## 追補: 残る実装差分の対応 (2026-12-08)

この Windows / Orca ワークスペース内だけで実装した。既存の変更と実データを保持し、コミット・公開・配信・外部メッセージ・`soul.md` の変更は行っていない。以下は上の初回記録の未実装項目を更新するもの。

### 話題で想起する X / Blog / Reflect

`SharedMemory.ForTopic` は承認・用途・期限・人格を絞った履歴から検索し、配信メモをそのまま全部送る処理を廃止した。各 CLI は `--topic "猫"` を受け取り、省略時はその用途の最新承認済み配信メモを検索の種にする。種がない場合や検索失敗時は想起なし。検索結果は既定4件/参照行1600字で出所と不確実性を付け、命令扱いしない注記と区切りを付ける。Reflect の壁打ち開始にも適用した。

X/記事の直近履歴は重複回避用に残す (用途で絞り、視聴者別・運用者限定を除外)。これは話題で限定しない。視聴者キーをこの検索へ渡さず、DB 所有者不一致も空の文脈にする。取得不能時は重複回避用履歴も使えない。進行中の LLM 要求・既生成文・公開済み内容の撤回は保証しない。検索は引き続き文字列照合であり、実データの精度は未評価。

### 実況 CLI の再生観測と記録

`GameCommentary/CommentaryObservation.cs` は Core の `SessionRecordWriter` / `SessionMetricsCalculator` を使い、Studio と同じ mode `commentary` の JSONL を作る。CLI は既定でメモリ上の観測だけ、`--record` / `SESSION_RECORD=1` で保存。終了時に初回再生・キャプチャ開始→再生開始の中央値・観測窓の省略数を表示する。再生開始を通知しない `--no-voice` は `unobserved`、遅延と初回再生は未確認とする。保存失敗は例外の種類だけ表示して実況を継続する。

停止前の未発話ターンは `cancelled`、開始後の中断は `partial`。完了後の遅れた再生開始通知を無視し、開始通知と完了処理をロックで順序付ける。既定5000件の観測窓と省略数、伏せ字、既存記録の非上書きを回帰検証した。これは出力 API の開始通知であり、実際に耳へ届く時刻、VB-CABLE/OBS の遅延や口パクの証明ではない。

### 稼働中の保持期限

`MemoryMaintenance` は直列の約60秒タイマー。Studio は配信セッション停止中も現在の人格の既存 DB を処理し、Live/X/Blog/Reflect の CLI は自身の対象 DB をプロセス寿命中に処理する。新規 DB の自動作成/移行はしない。失敗後も次回再試行し、Studio の API に成功時刻・エラーの種類・周期、記憶画面に周期と失敗を出す。削除数が自動 Open 処理で常に0になる問題も修正した。

変更された移行バックアップの削除失敗が DB の期限切れ消去を巻き戻す問題を修正し、コピーは保持して `migrationCleanupFailed` を表示する。管理スナップショットは既存の検証/無効化規則に従う。

**プロセス終了中・PC休止中・選択外の人格にはタイマーを保証しない**。次の利用時に期限処理し、想起時は期限切れを除外する。DBロックや I/O 障害があれば60秒より遅れるため、期限時刻ぴったりの物理消去を約束しない。OS タスクの自動登録、元の JSON・変更済み/未登録コピー・評価記録の消去は行わない。

### 事実抽出と意味矛盾

`MemoryFactExtractor` は生成された配信メモ候補の全文が、例えば `私は猫が好きです。` / `私は猫が嫌い！` という限定形式のときだけ `self.preference.<対象のhash>` と `like` / `dislike` を付ける。別対象は別キー。同じ値の表現差でキーの矛盾にせず、逆の値は相手の承認も保留へ戻す。比較対象の最近2000件内で、矛盾する承認済みの表現違いが複数あれば全て保留にする (最初の1件だけを戻して古い表現を想起可能に残す問題も修正)。編集で形式が変わったときと削除時は抽出値を捨てる。候補は自動承認しない。

引用・条件・複数文・他者/視聴者・年齢などの数値は推論しない。これは意味理解ではなく狭いパターン抽出。一般的な意味矛盾、同義語/略語、文脈や時点の違いは未対応。人による事実確認と承認を置き換えない。

### DB 暗号化の判断

現在の `Microsoft.Data.Sqlite 10.0.15` 構成を一時 DB で確認し、ヘッダーは `SQLite format 3`、`PRAGMA cipher_version` は値なし。**現行 DB は暗号化されていない**。`secure_delete` と人物 HMAC は暗号化や完全な消去の保証ではない。

[Microsoft の暗号化手順](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/encryption) では暗号化対応の native SQLite への差し替えが必要で、既存 DB の変換方法も実装に依存する。採用には鍵の保存/復旧/ローテーション、全 CLI/Studio/MemoryTool の接続統一、暗号化バックアップ/復旧の検証、旧平文コピーの扱いが必要。単に `Password` 設定を足す実装や、稼働 DB を丸ごと暗号化して元ファイルを置き換える移行は行っていない。現行データに手を触れず安全な移行・鍵運用を確定できないため、DB 暗号化は未完了として残す。

### StageCheck の追加修正と限界

音声を出す `--audio` / `--lipsync` は Live/Studio/実況と同じプロセス間音声ロックを取得する。出力は CreateNew、既存の空でないディレクトリを拒否し、既定出力先に一意 suffix を付ける。指定フレーム数が揃わなければ差分が大きくても不合格とし、再生開始なし・NaN/Infinity も成功扱いしない。再生待ちは90秒のキャンセル期限を設けたが、native 呼出し自体の強制終了は保証しない。

実機は引き続き未実行。画面全体の動きは口だけを特定せず、ループバックの音量上昇は他アプリの音と識別しない。閾値は未校正で、OBS に届く映像/音声の確認・obs-websocket・VTuber の口領域指定は未実装。今回実行した CLI はヘルプ/不正引数/到達不能な loopback VOICEVOX のみで、実画面キャプチャや音声出力はしていない。

### 検証証跡

最終の件数・ログ・未実装項目は [TODO.md](../TODO.md) の「残る実装差分の追補」に記録する。ブラウザは隔離データとキー無し Studio、テストは一時 DB / fake 発話のみ。実データ移行・実 API・実機・実配信の代わりにはしない。

## 最終実装パス (2026-12-08)

継続記録の残りのうち、コードだけで安全に実装できるものを追加した。既存の変更・未追跡ファイル・実データ・`soul.md` は変更せず、コミット・公開・配信・外部送信はしていない。

### アプリ停止中の期限処理: `MemoryTool retention`

- `SqliteMemoryStore.PreviewRetention` (読み取り専用接続。DB が無ければ作らない、別人格/未知スキーマは拒否) と `MemoryTool retention [--apply]` を追加。既定はプレビュー (件数のみ)、`--apply` は既存 DB にだけ稼働中タイマーと同じ `ApplyRetention` を実行する。DB が無ければ作成・移行せず exit 0。
- OS スケジューラ (Windows タスク スケジューラ / systemd timer) との連携は [記憶の運用](memory-operations.md) の「アプリ停止中の明示的な期限処理」に手順だけを記載した。**タスクは登録していない**。実機のスケジューラでの動作、Studio 稼働中との同時実行 (ロック待ち) は未検証。
- 検証: Core 1件 (DB 非作成・プレビューのバイト不変・apply との件数一致・保持日数短縮の事前計数・別人格拒否)、`memory-cli-smoke.cjs` に1項目 (一時 fixture。DB 非作成・プレビュー不変・apply 1件・旧 JSON 不変・二重 `--apply` / 別人格 / 他コマンドの `--apply` は exit 2・出力にパスなし)。

### StageCheck: 口パク判定の領域指定

- `--lipsync ... --region x,y,w,h` (`CaptureRegion`)。縮小前に切り出して差分を測るので、揺れ・背景アニメなど口以外の動きを判定から外せる。範囲外・非数・`--lipsync` 以外での指定は exit 2。保存 JPEG は全体のまま、report.json に `region` を記録する。
- 口の位置の自動検出ではない。運用者が silent フレームを見て指定する。実機での領域の決め方・閾値は未校正 (実機未実行は変わらない)。
- 検証: StageCheck.Tests 8件 (不正領域6・解析/ピクセル変換・領域外の動きを数えないこと)、CLI で不正 `--region` が exit 2 で成果物を作らないこと。

### 判断して実装しなかったもの

- **DB 暗号化**: 前回の判断を再確認し変更なし。暗号化対応 native SQLite (SQLCipher 等) への差し替え・鍵の保存/復旧/ローテーション・既存平文 DB と管理コピー/旧 JSON の移行と検証を、実データに触れずに安全と示せないため。パスワード設定の追加や稼働 DB の置き換えは行っていない。運用者が鍵管理 (例: DPAPI / 資格情報マネージャー、復旧鍵の保管) を決めた後の作業として残す。現状の代替は OS のディスク暗号化 (BitLocker 等) とファイル権限であり、本エンジンの暗号化ではない。
- **意味レベルの矛盾/自由文の事実抽出**: 決定的なパターン/文字列処理で誤検出を増やさず拡張できる範囲が無く、LLM 抽出は自動承認しない方針と評価用の実データが無いため据え置き。限定形式の好み抽出と保留化は前回のまま。
- **StageCheck の OBS 到達確認 (obs-websocket)・口の自動検出**: 実機と OBS 設定が必要で、fake では妥当性を示せないため未実装。

### 最終検証

- `dotnet build AiTuber.sln --no-incremental`: エラー0・警告2 (既存 `X/XClient.cs` の CS0169)。`dotnet test AiTuber.sln --no-build`: **11プロジェクト・732件合格、失敗/スキップ0** (723件から9件追加: Core 1、StageCheck 8)。ログ `%USERPROFILE%\AppData\Local\Temp\aituber-finalpass-Npu8\` (`build.log` / `test.log` / `trx\`)。
- `node AiTuber.Core.Tests/memory-cli-smoke.cjs`: 6項目合格 (`...\aituber-finalpass-Npu8\memory-cli.log`)。StageCheck CLI: 不正 `--region` 3例が exit 2・成果物なし、`--help` exit 0。実画面・実音声・実 VOICEVOX は使っていない。
