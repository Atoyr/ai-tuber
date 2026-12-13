# AI-Tuber 設計改善・実装修正 TODO

2026-12-13 改訂。対象は .NET 10 の28プロジェクトと `Studio/Live2DWeb`、関連する運用手順。

- システム全体構成・設計評価　[archtecher.md](archtecher.md)
- 詳細設計仕様・契約　[design.md](design.md)
- キャラクター個性の正本サンプル　[personas/default/soul.md](personas/default/soul.md)
- 機能別の既存実装・実機確認一覧　[docs/status.md](docs/status.md)

---

## 着手順と依存関係

指摘の再現箇所と行番号は `b81077a` が基準。A〜E のチェックは現在の作業ツリーで実装とローカル確認を終えた範囲を示す。各項目の問題記述は監査時点のもので、実機や本番データを使う合否は F に分けた。C-7 の負荷と常駐化の判断は実測待ち。

### レビュー指摘への対応（2026-12-12〜13）

| 関連項目 | 実装・確認した内容 | 実機・運用での確認先 |
| --- | --- | --- |
| A-1/2/5/7、C-1、D-4 | 発話前の変換・審査と再生開始に基づく履歴確定。履歴上限後の連続拒否、再生失敗、削除・失効・用途縮小から2ターン後の隔離を確認。無音実況と低遅延配信の専用ループは維持。 | F-1、F-5 で実音声と録画を照合。 |
| A-3/4/11、B-4/5、C-2/3/4 | 埋込み先、CSP、表示前審査、資産パスを制限。旧 URL と汎用表示を併存。人格別 PNG、表情の解除、発話 ID・文番号・連番・時刻での音量破棄を検証。 | F-1 で OBS、実 SDK、遅延を校正。 |
| A-6/8/12、C-5/6/7/8 | ホスト停止と資源解放、設定元・解除、実行人格固定、子プロセスの並行起動、コメント受信のキャンセル・再接続・重複排除を検証。画面取得は一意な候補を選び、ハンドル・プロセス・タイトル・最小化を再検査。 | F-1、F-3 で機材、実接続、長時間の資源使用量を確認。 |
| B-1/2/3/6、D-1/2/3/5/6 | 旧人格は [互換例](docs/examples/character.md) に保管。旧 JSON 2件はローカル内容を保ち追跡解除。読取専用化、期限短縮、1万件超、個別用途、暗号化、鍵交換中断と隔離復旧を検証。 | F-4。過去の Git 履歴には旧 JSON が残る。[更新前に保全](docs/memory-operations.md)。 |
| A-9/10、E-1〜6/8 | 対話認可の state・スコープ、モデル一覧、キャッシュ作成料金、公開結果の記録と再反映、CLI のプレビューと期限、設定解除を検証。手順書を更新。 | F-2、F-3。実 API・実投稿を伴わない。[公開と復旧](design.md#公開と復旧) |
| E-7、F-1 | Windows Release は警告・エラー0、11プロジェクトで932件合格、失敗・スキップ0（監査時849件）。隔離 Chromium は Studio 14項目・記憶管理8項目が合格。ARM64 発行と実行ファイル・SQLite 共有ライブラリの CPU 種別を確認。 | GitHub Actions 自体と ARM64 上の実行は未確認。CI に `--check-sqlite` を追加。 |

### 依存関係

| Phase | 優先度・難易度 | 着手条件と完了の目安 |
| --- | --- | --- |
| A　安全性・継続性 | 最優先・中〜高 | 外部送信、表示、データ変更、停止に関わる事故を防ぐ。回帰試験を先に用意する。 |
| B　人格・資産 | 高・中 | B-2 と D-5 の文脈修正 → B-1 → B-3。B-4 は C-2/3 と連携し、他の人格作業を止めない。 |
| C　セッション・表現 | 高・高 | A-5〜7 の後に共通化。C-6 は実接続前、C-4 の遅延補正と C-7 の常駐化は測定後に判断する。 |
| D　審査・記憶 | 高・高 | A と並行。期限・削除・鍵交換の試験を D-3 より先に置く。D-4 は現行隔離を維持する。 |
| E　公開・設定・CI | 対象別・中〜高 | E-7 の回帰試験は初期から。実投稿には A-10、D-2/5、E-2 と対象の E-1 または E-3 が必要。 |
| F　実機・運用 | 利用前必須・高 | F-1 のローカル確認は早期に可能。本番データに触れる前に F-4 を済ませる。実配信と実投稿は別々に判断する。 |

**A と同時に進める範囲**　B-6 のデータ保護、D-1/2 の審査漏れ、D-5 の公開停止、E-2 のプレビュー隔離と未反映時の公開停止、E-7 の自動回帰試験を先行する。利用する経路ごとに下記の完了条件を満たしてから、その経路を本番で有効にする。

---

## Phase A — 誤公開・情報露出・停止競合・データ破壊の防止

- [x] **A-1. 会話履歴を確定したペア単位で管理する**
  - `Live/LiveMessages.cs:33-39`、`Live/LiveSession.cs:185-200`、`Live/Unified/UnifiedSession.cs:326-348`。12組に user を加えた25件から先頭だけが落ちる。失敗時に先頭 assistant が残ることを再現した。プロバイダの応答は未確認。
  - **完了条件**　15ターンの連続成功と、13回目から連続失敗後の復旧で先頭 user・交互の役割を保つ。未再生なら履歴を変えず、途中失敗では開始済みの文だけを確定する。想起時の隔離は維持する。

- [x] **A-2. 全角記号と連続終端を扱う**
  - **対象**　`Voicevox/SentenceSplitter.cs:14-15, 33-44, 65-76`、`Live/CommentSelector.cs:48`（および `Voicevox.Tests/SentenceSplitterTests.cs:27`、`Live.Tests/CommentSelectorTests.cs:71`）
  - 旧判定の ASCII 重複を直す。`Live/Unified/TopicSelector.cs:369-370` は既に全角対応済み。
  - **完了条件**　同期・非同期とも `！`、`？`、チャンクをまたぐ `！？`、`！！`、`。」` を処理し、記号だけの文を送らない。両方の質問判定に半角・全角の試験がある。

- [x] **A-3. アバターの埋め込み先と Studio の操作境界を保護する**
  - `Studio/wwwroot/overlay.js:127-140` は監査時に URL を無検証で iframe に設定していた。`Studio/Security/StudioRequestGuard.cs:43-65` は cross-site を拒否し、変更操作にトークンを要求する。修正後に Chromium で不正な URL の拒否を確認した。
  - **完了条件**　設定値・クエリの両方で許可オリジン外と不正スキームを拒否する。`Studio/wwwroot/potofu.html:7,34,54` と `Studio/wwwroot/potofu-live2d.html:8,72` のインライン処理を外部化して CSP を適用し、OBS 透過・SDK・`GET /api/session`・SSE 再接続・不正な変更操作の拒否を確認する。

- [x] **A-4. 人格ファイルの読み込み範囲を検証する**
  - `AiTuber.Core/PersonaPackage.cs:118-129,171-182,212-231,280-292`。モード名を渡す現行呼び出しは主に固定値だが、公開メソッドはディレクトリ外への解決を制限しない。
  - **完了条件**　モードは直下の単一 .md 名に限定する。manifest・原本・知識・資産も親を含めリンク、範囲外、過大なファイルを拒否する。既存人格は有効な相対パスで読み込める。

- [x] **A-5. 変換後の発話内容を審査する**
  - **対象**　`Live/LiveSpeech.cs:38-56`、`GameCommentary/CommentaryLoop.cs:127`、`GameCommentary/VoicevoxSpeaker.cs:41-48`（参照: `Live/Unified/UnifiedSession.cs:431-440`）
  - 旧 Live は `死[joy]ね` の文中タグを残すが、`死\n[joy]ね` は先頭タグを取り除いて禁止語が連結される。旧一括経路（`Live/LiveSession.cs:257-263`）ではタグ解析自体がない。
  - **完了条件**　全文審査では変換後の全文と各文を検査し、違反時は最初の合成・字幕・履歴保存もゼロ。タグのみ、未知タグ、文中タグ、改行、分断された電話番号を試す。低遅延は累積内容と確定文を検査し、残りを止めて先行発話の撤回不能を通知する。

- [x] **A-6. 3ホストで停止応答と資源解放を分ける**
  - `GameCommentary/CommentaryLoop.cs:96-104`、`Studio/Commentary/CommentarySessionHost.cs:327-356`、`Studio/Live/LiveSessionHost.cs:348-394`、`Studio/Unified/UnifiedSessionHost.cs:319-370`。統合版もキャプチャの遅延破棄だけでは音声の競合を防げない。
  - **完了条件**　キャンセルを無視する偽キャプチャ・再生先で、タイムアウト後も使用中の資源を破棄しない。旧再生中は発話権を維持して新規開始を拒否し、完了後に一度だけ解放する。終了不能なら復旧手順を表示する。

- [x] **A-7. 供給待ち中の再生例外を正しく伝える**
  - `Voicevox/TtsPipeline.cs:101-143`。供給側が連動キャンセルで例外終了すると再生障害が隠れる。通常終了時には再生例外が伝播する。
  - **完了条件**　合成待ち・キュー満杯時の再生失敗で元の例外を返す。供給側故障と利用者停止を別に試し、`Voicevox.Tests/TtsPipelineTests.cs:135-151,186-197` を維持する。

- [x] **A-8. 話者切替と Setup 保存による上書きを防ぐ**
  - **対象**　`AiTuber.Core/AppConfig.cs:67-80, 163-179, 207-209, 235-257`、`Studio/Live/LiveSessionHost.cs:427`、`Studio/Unified/UnifiedSessionHost.cs:404`、`Setup/Services/SetupStore.cs:80-120, 155-164`
  - `emotionStyles: {}` で既定の音声マップが残る。`Setup/Services/SetupStore.cs:155-164` は一部の入力しかない場合も .env 全体を書き直す。
  - **完了条件**　空マップ・不正な環境変数・起動時上書き・実行時切替・元の話者への復帰をテストする。`Studio/Sessions/SessionDependencies.cs:15-16` の実況も対象。音声スタイルを無効にしても許可された表情は残る。未変更の話者、別キー、コメントを保持し、明示した項目だけを保存・解除する。

- [x] **A-9. Gemini / YouTube の API キーを URL から外す**
  - `MultiLLMClient/GeminiClient.cs:106,146,190`、`Live/YouTubeCommentSource.cs:147,180`。
  - **完了条件**　全要求で認証ヘッダを使い、モデル名をエスケープする。擬似 HTTP の URL・エラー・ログに鍵がない。モデル一覧の修正は E-4 で扱う。

- [x] **A-10. dry-run の不正な設定で実投稿経路を選ばない**
  - `AiTuber.Core/AppConfig.cs:224-226,253-254`、`TwitterBot/Program.cs:91-105`、`BlogBot/Program.cs:96-105`。監査時は誤記で本番経路を選択していた。修正後は `true` も不正値として拒否する。
  - **完了条件**　未設定・空・`1` はプレビュー、`0` のみ本番、その他は起動エラー。実送信処理をプレビューに渡さず、各ケースの送信回数を偽の公開先で検証する。

- [x] **A-11. OBS コメントと診断ログの情報露出を防ぐ**
  - `Live/Unified/UnifiedSession.cs:314-318`、`Studio/Events/SseEvent.cs:102-106`、`Studio/wwwroot/overlay.js:94-111,177-180`。選出時に表示名と本文が配信される。`TwitterBot/TweetGenerator.cs:47-63`、`BlogBot/BlogGenerator.cs:47-72`、`Reflect/InterviewSession.cs:62-67`、`Reflect/ReflectionGenerator.cs:48-52` にも未審査本文のログがある。
  - **完了条件**　表示前に名前と本文を審査する。拒否時は応答の成否にかかわらず配信 SSE・リプレイ・OBS に表示しない。診断は配信用イベントと分離し、拒否本文や未解析出力を端末・ログに残さない。発話への名前の再登場も F-5 で検証する。

- [x] **A-12. 実行中の人格と保存先を固定する**
  - `Studio/Program.cs:113-127,564-572`、`Studio/MemoryEndpoints.cs:12-41`、`Studio/MemoryMaintenanceService.cs:13-14`、`AiTuber.Core/AppConfig.cs:10-16`、`AiTuber.Core/SafeFile.cs:70-72,113-124`、`AiTuber.Core/PublishLog.cs:56-57`。
  - **完了条件**　実行中 A で次回 B を選んでもモデル・想起先は A を維持する。閲覧・削除・保守の対象を明記し、古い画面からの別人格への変更を拒否する。別作業ディレクトリからの起動でも DB・発話ロック・公開ログが同じ場所を指し、既存データを自動移動しない。

---

## Phase B — 人格の互換性と提案・資産の分離

- [x] **B-1. `soul.md` 標準セクション解析（`SoulDocument`）と `Reflect` / 壁打ち見出し整合・検証**
  - `personas/default/reflect_system.md:14,19,26`、`personas/default/interview_system.md:28-35` に旧見出し例が残る。`Reflect/ReflectionMessages.cs:13-17,93-125,163-176`、`.claude/skills/persona/SKILL.md:65,80-86` も対象。
  - **完了条件**　8見出しは推奨とし、自由文や独自 H2 での起動を妨げない。実在する H2 を提示し、コード・コメント内の擬似見出し、重複、存在しない節、置換原文の不一致・複数一致を検出する。対象が曖昧なら観察だけを残す。提案に人格・原本の版・根拠を付け、適用は人間が行う。

- [x] **B-2. 壁打ちモード（`Reflect --interview`）のプロンプト階層分離と `soul.md` 二重送信解消**
  - **対象**　`AiTuber.Core/PersonaPackage.cs:74-80, 336-344`、`Reflect/Program.cs:72, 93-95`、`Reflect/ReflectionMessages.cs:41`、`Reflect/InterviewMessages.cs:31-32`
  - **完了条件**　`AiTuber.Core.Tests/SoulMigrationTests.cs:93-116` を役割別に分ける。通常 Reflect は system に原本を一度、壁打ちは user に編集対象として一度だけ含める。履歴上限でも原本と確認事項を失わない。D-5 と同時に空判定を修正し、創作投稿だけを経験の根拠にしない。配信メモ生成では発話用タグの指示を使わない。

- [x] **B-3. 同梱の旧原本を整理し、外部人格の互換性を守る**
  - `AiTuber.Core/PersonaPackage.cs:171-208`、`AiTuber.Core.Tests/SoulMigrationTests.cs:22-90`。監査時は同梱の2ファイルに共存警告が出ていた。警告の表示は呼び出し元による。
  - **完了条件**　差分と利用箇所を確認して同梱の旧原本を整理する。旧版のみ、両方、両方なし、空・過大・読取不能の試験を維持する。外部リポジトリの移行と削除判断は所有者が個別に行う。

- [x] **B-4. 任意のアバター定義を追加し、既存表示を維持する**
  - **対象**　`AiTuber.Core/PersonaPackage.cs:30-50`、`Studio/Program.cs:113-185`、`Studio/wwwroot/index.html:75-82`、`Studio/wwwroot/app.js:447-456`、`Studio/Live2DWeb/package.json`、`Studio/Live2DWeb/src/main.js`、`Studio/wwwroot/potofu*`、`artifacts/potofu-parts/`
  - Live2D は slug 固定、PNG は選択先の固定ファイル、外部アバターは利用可能。`artifacts/` は既に Git 除外済み。
  - **完了条件**　`avatar` 省略時と複数人格の表示を試験する。旧 URL と OBS 設定を維持して汎用経路を追加する。`blog.repoUrl` は情報用に留め、Git の送信先変更に使わない。

- [x] **B-5. `PersonaPackage` マニフェスト・感情タグ語彙の厳密検証**
  - **対象**　`AiTuber.Core/PersonaPackage.cs:148, 162-169`、`Voicevox/EmotionTag.cs:52-66`
  - **完了条件**　slug の制御文字、感情タグの不正形式・大小文字重複を診断する。長さ・先頭文字の制限強化は既存 v1 の移行診断後に判断する。タグ語彙と音声・表情マップを独立して解決し、モード指示との不一致を警告する。

- [x] **B-6. 実データの追跡範囲と価格表の扱いを整理する**
  - `data/default/memory.json` と `data/potofu/memory.json` は監査時に追跡済み。`.gitignore:486-508`、`AiTuber.Core/MemoryEncryptionStore.cs:273,289` も確認する。
  - **完了条件**　A と並行し、原本と移行用コピーを保全して実データをサンプルから分離する。旧 JSON、人格提案、鍵、退避 DB の誤追加を防ぎ、既存 Git 履歴への残存も確認する。`data/low-cost-pricing.json:4-6` は `scripts/start-low-cost.ps1:7-10,21-26` の明示モデルと一致する。テンプレート化する場合は起動手順と同時に変更し、予算が通知のみであることを明示する。

---

## Phase C — 発話・停止の共通化と段階的な表示移行

- [x] **C-1. モード固有の動作を維持してセッションを段階的に統合する**
  - **対象**　`Live/LiveSession.cs`、`GameCommentary/CommentaryLoop.cs`、`Live/Unified/UnifiedSession.cs`、`Studio/Live/LiveSessionHost.cs`、`Studio/Commentary/CommentarySessionHost.cs`、`Studio/Unified/UnifiedSessionHost.cs`
  - 統合版は画面なしを許すが Live 用人格を要求する。単体実況は再生前に履歴・字幕を出す一方、観測には開始通知がある（`GameCommentary/CommentaryLoop.cs:137-184`）。
  - **完了条件**　変換・審査・再生通知、次いで停止と資源所有を共有する。`Live.Tests/LiveSessionSafetyTests.cs:96-123` の2モード、`GameCommentary/Program.cs:14-21` の無音・知識指定、`Studio/Commentary/CommentarySessionHost.cs:266-267` の待機設定を維持する。画面のみで雑談・要約・追加 API 呼出しが発生しないことを比較し、CLI と既存 REST の互換性を確認した経路から移す。

- [x] **C-2. `UtteranceSpeaker` の `SubtitleStarted.Emotion` 消失バグ修正と Live2D `.exp3.json` 表情連動**
  - **対象**　`Live/Unified/UtteranceSpeaker.cs:107-108`、`Live/Avatar/AvatarSync.cs:155-168`、`Studio/Sessions/SessionDependencies.cs:30-32`、`Studio/Live2DWeb/src/main.js:35-45, 504-506`
  - **完了条件**　`Live/Unified/UnifiedSession.cs:426-428` の音声マップとタグ許可を分離する。既存の `subtitle` と `subtitle-end` を使い、音声マップが空でも許可表情を反映する。`Studio/Live2DWeb/src/main.js:184-221` の表情読込みを再利用し、終了・中断・切断・上限時間で既定表情へ戻す。

- [x] **C-3. 配信画面（`/overlay`・`/potofu.html`・`/potofu-live2d.html`）の統合と Live2D 状態可視化**
  - **対象**　`Studio/wwwroot/overlay.{html,js,css}`、`Studio/wwwroot/potofu.html:91`、`Studio/wwwroot/potofu-live2d.html`、`Studio/Program.cs:144-164, 605-613`
  - 字幕・コメントは `/overlay`、Live2D は `/potofu-live2d.html`、PNG 口パクは `/potofu.html`（内部エラー案内の `/potofu/animation.html` も修正対象）に分断されており、設計書（`docs/live2d-overlay-design.md`）の単一オーバーレイ構成になっていない。また `/api/live2d/core.js` が CWD 相対 `"data/live2d.json"` を ReparsePoint 未検査で読み、Studio 本体に SDK/モデル準備状態も出ない。
  - **完了条件**　`/overlay` と調整画面に汎用経路を追加し、旧 URL・クエリ・SDK 未設定時の字幕と外部表示を維持する。SDK パスは共通ルート基準で検証する。人格と参照先の変更でキャッシュを無効化し、`Studio/Live2D/Live2DAssets.cs:40-47,74-89` の配信時の再検証を残す。

- [x] **C-4. `EventBroker` の制御／一時音量チャネル分離と古い音量値の除外**
  - **対象**　`Studio/Events/EventBroker.cs:21, 44, 86-118`、`Studio/Program.cs:46-47, 625-641`、`Voicevox/AudioPlayer.cs:79, 95-115`、`Voicevox/PlaybackLevel.cs:9-29`、`Studio/wwwroot/potofu-live2d-mouth.mjs`
  - 音量はリプレイ対象外だが購読者の500件キューを共有する。購読上限は既にロック内で再検査するが、応答開始後に失敗し得る。200ms は設定値であり実測値は未確定。
  - **完了条件**　応答前に購読枠を確保し、満杯なら503、切断時に解放する。最新音量を制御キューから分離し、発話 ID・連番・時刻で古い値を破棄する。遅い購読者と再接続で字幕終了・状態を確認し、遅延補正の要否は F-1 の実測で判断する。

- [x] **C-5. COM / WinRT / `HttpClient` / `Process` の解放と再生・破棄の競合を検証する**
  - **対象**　`Voicevox/AudioPlayer.cs:25-46, 70-123`、`StageCheck/LoopbackMeter.cs:24-29, 59-63`、`GameCommentary/WgcWindowCapture.cs:141-143`、`Voicevox/VoicevoxClient.cs:20`、`MultiLLMClient/{Claude,Gemini,OpenAI}Client.cs`、`Studio/Apps/ProcessRunner.cs:26-28, 66`、`AiTuber.Core/MemoryMaintenance.cs:14, 57-62`
  - **完了条件**　選択外の MMDevice、WinRT の所有ポインタ、Process、自己所有の HTTP クライアントと CTS の解放を確認する。外部注入したクライアントを破棄しない。停止・二重 Dispose・途中失敗・長時間反復で資源使用量が増え続けない。

- [x] **C-6. Twitch / YouTube コメントソースの非同期キャンセル・切断復帰・IRC 検証・QuickEdit 凍結対策**
  - **対象**　`Live/TwitchCommentSource.cs:54-75, 102-128, 247-267, 354-384`、`Live/YouTubeCommentSource.cs:135-136, 245-300, 316-320`
  - **問題**　Twitch の同期接続と無通信待ち、YouTube の同期初期化と失効した `pageToken` の再利用、ワーカー終了前の破棄、受信中のコンソール出力が停止・再接続を遅らせ得る。
  - **完了条件**　接続中の停止、アイドル切断、再接続と重複抑止、IRC 入力検証、失効トークンの再取得、制限・終了時のバックオフまたは停止を偽ソースで検証する。診断出力で受信を止めず、ワーカー終了後に破棄する。

- [ ] **C-7. 画面取得の負荷を測り、必要なら WGC セッションを維持する**
  - `GameCommentary/WgcWindowCapture.cs:74-90`、`GameCommentary/WindowFinder.cs:50`。取得ごとの作成・破棄に伴う表示や負荷を実機で測る。
  - **完了条件**　最小化、ウィンドウ再作成、大小文字違い、複数候補で対象を取り違えない。常駐化は A-6 の後に比較し、未完了の同期キャプチャを重ねない。

- [x] **C-8. Studio シャットダウン非同期化・`ManagedApp` 二重起動防止・設定読込み計測・UI ポーリング修正**
  - 停止中の同梱人格で `GET /api/settings` 各25回の平均は3.90 ms と4.34 ms（隔離 Chromium、ローカル HTTP を含む2回の測定）。設定の再読込みを維持し、キャッシュは導入しない。
  - **対象**　`Studio/Program.cs:121-185, 675-680`、`Studio/Apps/ManagedApp.cs:125-159`、`Studio/Live/LiveSessionHost.cs:96-147`、`Studio/wwwroot/app.js:826-830`
  - **完了条件**　非同期停止で A-6 の解放順を維持し、並行開始で子プロセスを二重起動しない。停止中の設定読込みを計測し、必要ならキャッシュする。実況のみの稼働時にも状態表示を更新する。

---

## Phase D — モデレーション精度と記憶ストア Read/Write 分離・想起整合化

- [x] **D-1. 正規化と用途別の審査を改善する**
  - **対象**　`AiTuber.Core/ModerationFilter.cs:47-55, 76-77, 107-162`、`AiTuber.Core/AppConfig.cs:157`
  - `CredentialPattern` に100msの期限はある。メール・電話の検査にも期限を追加する。空白を残すだけでは空白入りの認証情報を見逃し、単純なメンション判定では単価表記まで拒否する。
  - **完了条件**　`AiTuber.Core.Tests/ModerationCheckTests.cs:39-50,67-81` を維持する。URL、記号で分断された禁止語、明示したかなの異表記を検出する。`the bearer of good news`、`1個＠100円`、分離したスコアを許可する。旧 `IsSafe` は利用箇所の移行後に整理する。

- [x] **D-2. ブログと人格提案の出力値を審査する**
  - `BlogBot/BlogGenerator.cs:65-90`、`BlogBot/BlogMessages.cs:151-163`、`BlogBot/BlogPost.cs:17`、`Reflect/ReflectionMessages.cs:114-125,163-176`。slug は形式検証済みでファイル名に使用する。タグと置換原文が審査対象から漏れている。
  - **完了条件**　各タグ、代替後の slug、置換原文だけに禁止内容がある場合も公開・保存を止める。構造不正や空の根拠は B-1 の検査で拒否する。

- [x] **D-3. `SqliteMemoryStore` の Read / Write パス完全分離とクラス責務整理**
  - **対象**　`AiTuber.Core/SqliteMemoryStore.cs:13-102, 180-320, 452`、`AiTuber.Core/MemorySnapshots.cs:89-97`、`AiTuber.Core/SharedMemory.cs:35-98`
  - `PreviewRetention`、バックアップ一覧、意味審査準備には読取専用処理がある。`Recall`、`ReviewList`、`LoadLegacy` は通常の `Open()` で保持処理と保守を伴う。
  - **完了条件**　閲覧だけでは作成・移行・書込み予約・保守が走らない。保持日数短縮直後、1万件超過、期限切れ、別用途、鍵交換、障害時を試す。プールは無効のまま負荷を比較する。書込みと鍵交換を調停し、投稿保持件数の設定を反映する。

- [x] **D-4. 削除後の再流入を防ぐ試験を拡充する（履歴保持の拡張は保留）**
  - `Live/MemoryContext.cs:8-23`、`Live/LiveSession.cs:185-200`、`Live/Unified/UnifiedSession.cs:269-272,326-348`。一般の承認済み記憶でも想起した回答を履歴・要約から除外する。Live 限定と Public は異なる。直接想起したターンだけのフラグでは後続の言い換えが漏れる。
  - **完了条件**　`Live.Tests/LiveSessionSafetyTests.cs:71-94`、`Live.Tests/UnifiedSessionTests.cs:474-496` を維持し、外部削除・期限切れ・用途縮小・2ターン後の言い換えを試す。元記憶と派生発話の依存を検証できるまで履歴保持を有効にしない。

- [x] **D-5. `SharedMemory.ForTopic` × `Reflect` の「記憶がありません」自己矛盾修正とストレージ異常の明示化**
  - **対象**　`AiTuber.Core/MemoryTopicContext.cs:15-26`、`Reflect/ReflectionGenerator.cs:39-44`、`Reflect/ReflectionMessages.cs:50-74`、`Reflect/Program.cs:131-135`、`AiTuber.Core/SqliteMemoryStore.cs:479-480`
  - 想起のために一覧を空にした後に「記憶なし」と判断し、壁打ちでは仮の日付でメモを追加する。公開履歴の取得失敗も空履歴として扱い得る。
  - **完了条件**　想起のみ、履歴のみ、両方、両方なしを通常・壁打ち両方で確認する。履歴と任意検索の失敗を区別し、重複判断不能・ストレージ異常なら実送信ゼロ。配信では警告し、安全に隔離できる場合だけ想起を省いて続ける。

- [x] **D-6. 復旧・検索・鍵保護と記憶ツールを整備する**
  - **対象**　`AiTuber.Core/SqliteMemoryStore.cs:419-460`、`AiTuber.Core/MemorySimilarity.cs:175-220`、`AiTuber.Core/MemoryEncryption.cs:13-45, 135-166`、`MemoryTool/Program.cs:64-88, 174-180, 238-252, 305-309`、`Studio/MemoryEndpoints.cs:12-21`
  - **復旧**　`AiTuber.Core/SqliteMemoryStore.cs:582-588` は削除本文を消去済み。匿名墓標の物理削除は負荷と照合手段の確認まで保留する。復旧先で保留・運用者限定から再開できることを試す。
  - **検索**　全角英字や英日混在の語境界をテストする。検索列追加は既存 DB の移行・バックアップ・鍵交換・削除時の消去を含めて判断する。
  - **鍵**　無保護復旧鍵の出力前に Windows の ACL 設定・検査を実装する。`.next` が残る中断から [鍵の復旧手順](docs/memory-encryption.md) に従って照合できることを確認する。
  - **ツール**　選択人格の禁止語をストアと意味審査に適用し、診断に記憶や鍵を出さない。記憶 API・保守は `live_system.md` がなくても動作し、人格不備は400、保存先障害は503を返す。

---

## Phase E — 公開・設定・CI と運用手順

- [x] **E-1. `Medoz.X` と `TwitterBot` の OAuth 認証・非同期処理の検証**
  - **対象**　`TwitterBot/ITweetPoster.cs:33-60`、`X/XClient.cs:48-138, 151-255, 299-388`、`X/Responses/{XResponse,ErrorResponse,GetMeResponse,PostTweerResponse}.cs`
  - 擬似 HTTP のテストは `TwitterBot.Tests/XResponseTests.cs` に追加した。監査時は `Setup/MainWindow.xaml:187-191` の OAuth 1.0a 案内と、`TwitterBot/Program.cs:91-105` の3値検査・既取得 Bearer 使用が一致しない。対話認可は `PostX/Program.cs:44-49` の経路。ステータスに依存しない成功判定も修正する。
  - **完了条件**　採用方式の設定、権限、署名または更新を揃える。擬似 HTTP で投稿 ID 付き成功、4xx の明示拒否、数値 status、errors 配列、非 JSON、5xx、送信中断、結果不明を区別する。未使用経路を隔離し、残す対話認可は await、state 検証、エラー表示と認可コード保護を試す。GetMe、応答型、スコープ指定も別試験で確認する。

- [x] **E-2. プレビューを隔離し、公開成功後の履歴反映を再開できるようにする**
  - `AiTuber.Core/PublishLog.cs:80-97,171-182,231-245,272-273`、`TwitterBot/TweetPublishService.cs:35-51`、`BlogBot/Program.cs:81-90,121-129`、`AiTuber.Core/MemoryMaintenance.cs:25-38`。
  - **プレビュー**　A-10 に加え、`TwitterBot.Tests/TweetPublishServiceTests.cs` の旧契約を更新した。保守と初回移行を起動せず、読取専用接続で履歴を取得する。プレビュー本文を公開ログに永続化しない。
  - **予約・解決**　未解決時に空本文で再予約しない。予約時に直近の重複・未反映を再確認する。手動解決は送信中、別 kind、解決済みを拒否し、確認と追記を同じロック内で行う。
  - **復旧**　成功直後・DB 更新直後の停止、同時生成、二重解決、DB 障害を試す。公開 ID、ブログのタイトル・日付等を記録し、operationId 単位で未反映履歴のみを再処理する。送信回数は増えず、期限切れ・削除済み履歴は復活しない。`TwitterBot/Program.cs:114-132,166-175` の終了コードで結果を区別する。

- [x] **E-3. `GitBlogPublisher` の事前検査・非対話保護・JSON フェンス安全除去・バッチ CLI タイムアウト**
  - **対象**　`BlogBot/IBlogPublisher.cs:44, 63-64, 196-241`、`BlogBot/Program.cs:104-124`、`BlogBot/BlogMessages.cs:83`、`TwitterBot/TweetMessages.cs:64`、`Reflect/ReflectionMessages.cs:89`、`TwitterBot/Program.cs`、`Reflect/Program.cs`、`Reflect/InterviewSession.cs`
  - **完了条件**　生成前に worktree、送信先・ブランチ、未送信コミットと既存変更を確認し、push 前に再照合する。対話入力を禁止し、タイムアウトでも他人の変更を巻き戻さず、push 中断は Unknown とする。外枠フェンスだけを除去し本文中のコードを保持する。各 CLI の生成・公開に期限を設定し、壁打ちの入力・履歴を制限する。

- [x] **E-4. `MultiLLMClient` インターフェース刷新・キャッシュ料金精度・`AppConfig` 秘密保護**
  - **対象**　`MultiLLMClient/{ILLMClient,IChatClient,ClaudeClient,GeminiClient,OpenAIClient,LlmUsage,LlmBudget,Prompt}.cs`、`AiTuber.Core/AppConfig.cs:31-55`
  - **完了条件**　認証ヘッダを要求単位で設定する。未知ロール、空候補、モデル一覧 API の応答を擬似 HTTP で検査する。キャッシュ作成分を区別し、単価不明は下限として表示する。`AppConfig.ToString()` から鍵を除く。クライアントの寿命とモデル変更を整理し、既存 CLI・Fake の互換確認後に旧インターフェースの廃止を判断する。

- [x] **E-5. `Studio` / `Setup` / `Evaluate` の設定一元化と `StudioRequestGuard` ナビゲーション改善**
  - **対象**　`Studio/Program.cs:28, 494-587`、`Studio/Security/StudioRequestGuard.cs:38-60`、`Setup/MainWindow.xaml`、`Setup/Services/SetupStore.cs:60-121`、`Evaluate/Program.cs:47-50`、`AiTuber.Core/SafeFile.cs:51-88, 118-131`
  - **完了条件**　Studio の項目ごとに設定元を表示し、未設定へ戻せる。Setup の保存を非同期化し、YouTube API キーと SDK パスを設定できる。Evaluate / MemoryTool は選択中の人格と保存先を確認できる。ポート範囲とロック待機の診断を整備する。画面遷移の許可拡張は A-3 と分け、現行の拒否を維持して必要性を判断する。

- [x] **E-6. レガシー CLI（`Chat` / `PostX`）の安全基盤統合または整理**
  - **対象**　`Chat/Program.cs`、`PostX/Program.cs`
  - **完了条件**　Chat は鍵の非表示・審査・排他・音声解放を満たす。PostX は手入力の本文を審査し、既定のプレビューと共通の公開ログ・履歴管理を使う。

- [x] **E-7. CI パイプライン（`Live2DWeb` / Node / Linux ネイティブ SQLite）・プロジェクト設定・検査ツールの修正**
  - **対象**　`.github/workflows/ci.yml:12-51`、`.editorconfig:297`、`AiTuber.sln`、各 `.csproj`、`StageCheck/StageCheckOptions.cs:11, 18-19`、`Evaluate/Program.cs:36-40`、`AiTuber.Core/Evaluation/{EvaluationComparison.cs:78, LogRedactor.cs:22, SessionMetrics.cs:40}`、`scripts/readiness-probe.ps1:63-65, 149-152`
  - **初期から**　Release の回帰試験を継続し、B-4 / C-3 の前に Live2DWeb のビルド差分と Node スモークテストを CI で検査する。実データと外部アカウントは使用しない。
  - **ローカル検証済み**　Node.js 24 で口パク・表情3項目、CLI 安全性試験、模擬サーバーによるプローブ検査、隔離した Debug 版 MemoryTool の通常6項目・暗号化12項目が合格。別ディレクトリで `npm ci` と `npm run build` を実行し、生成物の SHA-256 が作業ツリーの配布 JS と一致した。[設計書](design.md) 7.1 の Windows 検査を CI に追加した。
  - **配布前**　Linux は発行ディレクトリ一式で配布する。その内容だけで対象 CPU 上の起動と SQLite 接続を試す。Windows 専用プロジェクト間の TFM の差を維持し、型パラメータ規則と未使用フィールドを整理する。
  - **実機前**　StageCheck の再生時間と検査窓は F-1 で校正する。Evaluate の引数・Faulted 集計、伏せ字の過剰適用、readiness-probe の不正ポート・認証項目を試す。

- [x] **E-8. 変更した機能ごとに手順・スキルと検証記録を揃える**
  - **対象**　`.clinerules`、`.claude/skills/{blog,persona}/SKILL.md`、`CLAUDE.md`、`README.md`、`state.md`、`docs/{architecture,manual,studio-architecture,studio-usage,blog-architecture,persona-architecture,twitterbot-linux-deployment,evaluation,status}.md`、`Reflect/{IProposalWriter.cs, ReflectionMessages.cs}`
  - **完了条件**　旧 JSON への直接追記、旧 TFM、発話モードの既定、変更要求のトークン、JS のビルド方法を実装と照合する。提案は同一秒でも上書きせず、生成元を区別する。過去の検証結果は当時の条件を残し、変更後の再確認結果と区別する。

---

## Phase F — 段階ごとの検証と本番移行

[実機手順](docs/device-validation.md)、[テストシナリオ](docs/device-test-scenarios.md)、[評価手順](docs/evaluation.md) を使う。番号は参照用とし、隔離環境で F-1 の基準測定から始める。各回で人格・データルート・送信先・課金・配信状態を記録し、実施しなかった項目は未確認とする。

- [ ] **F-1. 隔離した環境で基準を測る（早期着手）**
  - [x] Stage 0 の隔離ビルド・テスト・設定確認を実施した。
  - Stage 1 は配信・通話に音声が届かない状態で `StageCheck --audio` / `--lipsync` を実行し、VOICEVOX、WASAPI / VB-CABLE、映像領域、音量と口の動き、測定間隔を記録する。
  - Stage 2 は F-2 の送信条件を満たしてから手動コメント、再生開始・表情・字幕、二重音声の有無、緊急停止・再開、要約保留を確認する。C の移行前後で同じ条件を使う。

- [ ] **F-4. 本番データを初めて使う前に移行と復旧を確認する**
  - [x] 一時 DB で原本保全・移行・スナップショット・隔離復旧・保持・鍵交換を実行した。
  - 本番の原本、声、保存先を確認し、旧書込みプロセスを停止する。原本保全・暗号化判断・鍵保護を初回 DB 作成前に済ませる。暗号化採用時は復旧鍵を別媒体で保護し、残存する平文を把握する。
  - 隔離復旧、削除履歴・用途の照合、不要分の再削除、必要分の再承認、公開記録との照合と切替先の確認を行う。停止中の保持処理は必要に応じ OS スケジューラで検証する。視聴者別記憶は告知と削除依頼手順が整うまで無効にする。

- [ ] **F-2. 実 LLM・料金・意味審査を検証する**
  - 送信可能なテスト入力と予算を決め、通常・画像・ストリーミング、期限、使用量・請求を照合する。`MemoryTool/Program.cs:238-254` の `semantic-review --use-llm` は適用なしでも候補と関連記憶を外部送信する。先に送信なしの件数確認を行い、検証対象と判定精度を記録する。

- [ ] **F-3. コメント受信と外部公開を分けて検証する**
  - Stage 3a / 3b は C-6 の試験後に Twitch の接続・復帰、YouTube の受信・クォータ、表示審査を確認する。
  - X / ブログへの実公開は独立した任意の検証。対象の認証、送信先、公開権限、重複防止、障害復旧を確認後、明示的に選んだテスト先でプレビューと1件の公開を照合する。未承認の実投稿は行わない。

- [ ] **F-5. 限定配信と評価を行う**
  - Stage 3c の配信開始は運用者が判断する。Stage 4 は30分の通し、停止、配信メモ候補のレビュー・承認、X の dry-run での反映確認まで。実投稿を合格条件に含めない。
  - 録画・発話本文・診断の保存範囲と削除手順を決めてから必要時のみ `SESSION_RECORD=1` を使う。本文なし記録と伏せ字の限界を確認する。`Evaluate -- --report` と録画で遅延、話題、コメント、人格、表現の同期、安全性を時刻付きで確認し、`--check` で記録を検査する。初回の目標を定め、次回は変更を最大3点に絞って `--compare` で比較する。

---

## 付録: 実装済み基盤の履歴（2026-12-08〜12-12 時点の到達点）

過去の到達点は [機能別の状態](docs/status.md)、[監査記録](docs/stages1-5-audit.md)、[追補](docs/stages1-5-continuation.md) を参照する。今回の設計レビュー時は Release の11テストプロジェクトで849件合格。以下のチェックは当時の基盤の実装を示す。上記の新しい完了条件と実機確認は別に判定する。

- [x] **第1段階（安全基盤）**　用途別 `ModerationFilter.Check`、Live の全文審査既定、コメント区切り、Host / Origin と変更操作のトークン検査、発話排他、処理別の期限、コメント・SSE 上限、未解決公開の再送抑止、SQLite への初回移行とオンラインスナップショット。
- [x] **第2段階（`soul.md` 優先読み込みの初期実装）**: `PersonaPackage` での `soul.md` 優先・`character.md` 互換警告・非結合、`ActivityRuntime` / `StudioActivityRuntime` による設定解決の共通化、Reflect 提案の自動非適用。
- [x] **第3段階（統合セッションと音声再生通知・Live2D 試作）**: `UnifiedSession` / `TopicSelector` / `UtteranceSpeaker` / `AvatarSync`、Twitch/YouTube コメント ID・投稿時刻保持、プロバイダエラー分類とトークン使用量・予算アラート計測、Live2D WebGL ランタイムと PCM RMS `audio-level` SSE の試作実装。
- [x] **第4段階（記憶のレビュー・想起・暗号化オプション）**: 保留候補と Studio `/memory.html` レビュー・削除、視聴者 ID の HMAC 化（既定無効）、かな/IDF 類似度検索と否定矛盾候補の保留化、`sqlite3mc` + DPAPI による任意 DB 暗号化と鍵ローテーション、`MemoryTool`（backup/restore/retention/schedule/semantic-review）。
- [x] **第5段階（評価記録・比較ツール）**　`SessionObservation` は選出コメントを件数等に縮約し、発話・診断には `LogRedactor` を適用する。視聴者名等の完全除去は保証しない。`SessionMetricsCalculator`、Evaluate のレポート・検査・目標提案・比較・削除、Studio の運用状態パネル、`scripts/readiness-probe.ps1` がある。
