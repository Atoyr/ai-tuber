# 設計改善 TODO

更新日: 2026-12-08。未チェックは未実装または未検証。詳細は [archtecher.md](archtecher.md) と [design.md](design.md)。原則として第1段階から進め、各段階で安全性と実機動作を確認する。

## 実装難易度と依存関係

難易度は低・中・高・非常に高いの4段階で、作業量と既存機能への影響の見積もり。外部機器や実配信の準備状況によって変わる。

| 対象 | 難易度 | 主な理由・依存 |
| --- | --- | --- |
| 入出力審査・入力制限 | 高 | 全出力経路とストリーミングの既存挙動に影響 |
| Studio の操作保護・排他・停止 | 高 | ブラウザと並行操作、プロセス間資源の検証が必要 |
| 設定とパスの検証 | 中 | 既存設定との互換性を維持 |
| 公開処理と安全な保存 | 非常に高い | 外部副作用の不確実性、データ移行・競合の対処 |
| 実機疎通 | 高 | 外部機器・サービス・認証情報に依存 |
| soul.md と周辺機能の移行 | 中 | 外部ペルソナとの互換性、各モードの整合性 |
| CLI・Studio 構成の統一 | 高 | 多数の入口と設定優先順位に影響 |
| 統合セッションと話題選択 | 非常に高い | 並行入力の調停、応答遅延、既存動作の維持 |
| アバター・字幕の同期 | 高 | 外部アプリの機能調査と再生状態との同期 |
| プロバイダ契約・再接続 | 高 | サービスごとの機能差・失敗・重複に依存 |
| 記憶の保存・人物識別・想起 | 非常に高い | 移行と検索、個人情報、誤認と削除の検証 |
| 配信評価・観測・資料 | 中〜高 | 観測実装に加え、実配信と運用者による判断が必要 |

第3段階以降は第1段階の安全な停止・審査を前提とし、記憶の想起は安全な保存と人格移行に依存する。実配信の評価は実際の配信・運用者の確認が必要であり、実装や fake テストだけでは完了にしない。

## 第1段階 — 安全に止められる配信基盤

- [x] **出力審査の統一**: Live・実況・X・ブログ・要約・Reflect で用途別に検査し、審査不能を含む拒否時に発話・公開されないことをテストする。
  - 実装 (2026-12-08): `ModerationFilter.Check(text, ModerationPurpose)`。正規化 (NFKC・小文字・空白/ゼロ幅除去) 後の禁止ワード、用途別の長さ上限、メール/電話番号らしき文字列、空出力を拒否し、判定中の例外も拒否 (fail closed)。Live 応答・実況・ツイート・ブログ (タイトル/説明/本文)・配信メモ要約・Reflect/壁打ち提案に適用。
  - テスト: `ModerationCheckTests`、`LiveSessionSafetyTests` (要約を保存しない)、`CommentaryLoopSafetyTests`、`TweetPublishServiceTests` (審査に通らない本文は投稿しない)。
  - 制約: 語リストと正規表現による検査で、意味的な有害性や文脈は判定できない (運用者の停止操作と併用)。
- [x] **ストリーミングの安全性**: 全文審査後に発話するモードを既定とする。低遅延モードの既出音声は撤回できないことを表示し、文をまたぐ違反・途中失敗をテストする。
  - 実装: `LiveSession` は既定で応答全体を取得・審査してから文単位・感情タグ付きで合成/再生。低遅延は `LIVE_LOW_LATENCY_SPEECH=1` / `--low-latency` で明示的に有効化し、開始時と途中中止時に「撤回できない」通知 (CLI 表示・Studio ログ)、Studio の配信パネルに発話モードを表示。
  - テスト: 2文目の違反で1文目も合成しない (安全モード)、低遅延では違反前の文が流れ通知される、生成の途中失敗で何も発話せずループ継続。
- [x] **外部入力の境界**: コメント・画像・知識・記憶を参照データとして区切り、権限変更や外部操作の指示として扱わない。長さ制限と脱獄入力の回帰テストを追加する。
  - 実装: システムプロンプト先頭にエンジン共通ルール (`PersonaPackage.EngineRules`)。コメントは `<comments>` で区切り、改行・制御文字の除去、`<` `>` の全角化、本文200字/名前40字に制限。実況依頼に「画面内の文字は参照データ」、知識は「参照知識」見出し付き、ツイート/ブログ/Reflect の記憶にも参照データの注記。LLM 出力からの外部操作 (投稿・ファイル変更) はアプリ側の固定フローのみで、モデルの文章では実行されない。
  - テスト: 区切りの偽装・改行による `system:` 行の挿入・長文の切り詰め (`LiveMessagesTests`)、記憶の注記 (`TweetPublishServiceTests`)。
  - 制約: 区切りと説明は混入の軽減策であり、モデルが従うことを保証しない。
- [x] **Studio の操作保護**: Host/Origin 検証と状態変更用トークンを実装する。別オリジン、偽 Host、トークン欠落を拒否し、正規 UI が動くことを確認する。
  - [x] `StudioRequestGuard`: 全要求で Host / Origin 許可リストと `Sec-Fetch-Site: cross-site` 拒否、状態変更要求に起動ごとのランダムトークン (`X-Studio-Token`、同一オリジンの `GET /api/session` でのみ取得)。app.js が自動付与し 403 時に1回だけ取り直す。テスト `StudioProtectionTests`。
  - [x] ローカルで Studio を起動し curl で確認: トークン無し POST・別 Origin・偽 Host が 403、トークン付きは処理される、GET /api/status は 200。
  - [x] 追加検証: Chrome の実ブラウザで状態/SSE、設定保存、古いトークンの 403→再取得→1回再試行、不正 personaDir の拒否と UI 復元、未設定キーでの開始エラー、ウィンドウ一覧更新を確認。`Studio.Tests/browser-smoke.cjs` は一時ディレクトリで起動し、API キーを子プロセス内で空にする。`/overlay?avatar=0` の字幕・コメントは合成 SSE で描画/HTML エスケープを確認。
  - [ ] 未確認: 正常な実発話を伴う開始/停止、VOICEVOX/PuruPuru の実起動、OBS 内のブラウザソース表示。実機検証の項目に残す。
- [x] **セッション排他**: Live・実況の開始を共通調停役で原子的に行い、別プロセスの音声資源競合も検出する。同時開始・二重停止・途中失敗後の再開始をテストする。
  - [x] `SessionCoordinator` (リース) + `data/locks/speech.lock` のプロセス間ロック。Studio の Live / 実況、Live CLI、GameCommentary CLI (発話ありの場合) が取得。開始途中の失敗でリースと作成済み資源 (コメントソース・キャプチャ) を解放。
  - [x] 二重停止は同じ終了処理を待つ実装。故障後も停止で資源を解放でき、停止後に再開始できる。実況の故障時に「Running」と表示されていた問題を修正 (Faulted 表示・停止ボタン有効化)。
  - [x] テスト: 32並列の同時開始で1つだけ成功、二重解放が無害で古いリースが新しいリースを消さない、別プロセス使用中は409かつリースが残らない。
  - [x] 第2段階で `SessionDependencies` を注入可能にし、`SessionHostLifecycleTests` で Live/実況の同時開始、双方の二重停止、起動途中の資源解放、致命故障後の停止・再開始、片方の Dispose 失敗時の残り資源解放を確認。UI コールバックの例外でも停止・後始末を継続する。実況 CLI もキャプチャ・発話を using スコープで所有し、ロック取得失敗やデバイス選択中止の早期 return で解放する。
- [x] **停止の期限**: LLM、VOICEVOX、コメント取得、要約に期限とキャンセルを設ける。要約不能でも停止し、リソースを解放することを確認する。
  - 実装: Live 1ターンの生成〜再生 90秒、配信メモ要約 30秒 (`LiveSessionLimits`)、実況の生成 60秒・発話 90秒、VOICEVOX HttpClient 60秒、YouTube API 30秒。Studio の停止は Live 45秒 / 実況 30秒で打ち切り、資源を強制解放して Faulted にする。Twitch は従来どおりキャンセル・Dispose で停止。
  - テスト: 要約が応答しなくても期限内に Stopped になりコメントソースを破棄、生成の期限切れでターン破棄後に次のコメントへ応答、実況の生成・発話の期限切れ。
- [x] **入力・イベントの上限**: コメントと SSE の無制限キューに容量・期限・破棄方針を設け、ドロップ数を表示する。遅い購読者と大量入力を検証する。
  - [x] コメント: Manual / Twitch / YouTube を上限200件の `BoundedCommentQueue` に統一 (古いものから破棄・件数を計上)。破棄時は配信ログに通知、Studio の状態に件数表示。`/api/live/comment` は 200字/40字超を 400。
  - [x] SSE: 購読者ごと500件 (DropOldest・破棄件数を計上)、同時購読16 (超過は 503)。状態に破棄件数を表示。
  - [x] テスト: 大量コメントで古い7件が破棄され通知、読まない購読者で古い50件が破棄、購読数上限。
  - [x] コメントの**時間による期限**: 統合セッション (`TopicSelector`、既定90秒・投稿時刻基準) に加え、第5段階の作業で従来の `LiveSession` にも `LiveSessionOptions.CommentMaxAgeSec` (既定90秒、0で無効) を追加。投稿時刻 (`SentAt`) を持つコメント (Twitch / YouTube) のみ対象で、手入力・コンソールは期限なし。破棄は配信ログ通知・`CommentsDiscarded` イベント・観測値に計上。テスト: `EvaluationE2ETests` (一時停止中に溜まった2分前のコメントを破棄し新しいコメントと時刻なしコメントに応答、期限0で従来どおり)。
  - 制約: 受信時刻は保持しないため、投稿時刻の無いソースは期限切れにならない。実ネットワークでの鮮度は未検証。
- [x] **パスと設定の検証**: 知識名・ペルソナパス・サイズ・JSON 値を検証する。Studio 設定は安全に保存し、壊れた設定を黙って上書きしない。
  - 実装: 知識名の形式検証 (区切り・`..`・先頭`.`・制御文字・64字) と knowledge/ 外への解決拒否、soul.md (旧 character.md 互換)/モード別 256KB・知識 64KB 上限。Studio の PUT /api/settings を範囲・列挙値・personaDir (manifest と soul.md / 旧 character.md をロード検証) で検証し、1件でも不正なら保存しない。studio.json は一時ファイル+置換で保存、読み込み時の不正値は無視して警告、壊れたファイルは最初の保存前に `.corrupt-*` へ退避。
  - テスト: `PersonaPackageTests` (トラバーサル・サイズ)、`StudioSettingsValidationTests`。
- [x] **公開処理の状態管理**: X / ブログの dry-run を既定に維持し、操作 ID、成功・失敗・成否不明を記録する。成否不明時に自動再送しないことをテストする。
  - 実装: `PublishLog` (`data/<slug>/publish-log.jsonl`、追記のみ) と `PublishCoordinator`。送信直前に Pending、結果で Succeeded / Failed / Unknown / DryRun。X の 4xx と git の push 前失敗は失敗確定、5xx・タイムアウト・通信断・送信中キャンセル・push 失敗は成否不明。未解決 (Unknown / Pending のまま) があると本番の自動投稿・公開を止め、`--publish-status` / `--resolve-publish <ID> succeeded|failed` で運用者が確定する。確定成功 (と従来どおり dry-run) のときだけ共有履歴に記録 (第4段階以降は SQLite)。
  - テスト: `PublishCoordinatorTests`、`TweetPublishServiceTests`、`GitBlogPublisherClassificationTests` (ローカルの一時 git リポジトリのみ)。
  - 制約: X API の重複防止機能は未使用。dry-run 時も従来どおり直近ツイート/記事に記録される (既存挙動を維持)。実際の X / GitHub への投稿は検証していない。
- [x] **安全な保存の基盤 (ローカル自動検証)**: `SharedMemory` を `data/<slug>/memory.sqlite3` に移行。SQLite 即時トランザクション・FULL sync・DELETE journal・secure_delete・schema 1・人格所有者検査を使用。原本 JSON は保持し、SHA256 付きコピーを flush / 再照合してから、一度だけ全件を取り込み、件数・内容・順序・重複を読み直して照合。移行マーカーと一緒に commit し、失敗は rollback。
  - [x] `SafeStorageTests` / `SqliteMemoryTests`: 独立4プロセス×20追記+初期1件が81件すべて保持、移行コピーは1個。別プロセスを未 commit の書き込み中に kill して元の内容へ復旧。破損 JSON、壊れたバックアップ、途中例外、未知 schema、別人格所有者で非上書きと再試行を確認。
  - [x] 追加監査: SQLite online backup、整合性/schema/人格/SHA256 検証、任意の利用時定期スナップショット、別の新規ディレクトリへの隔離復旧を実装 (`MemoryTool`)。削除・編集・矛盾による承認解除・保持期限短縮/消去で登録済みの未変更スナップショットを無効化/削除する。変更されたコピーは保持し Studio に要確認として表示。復旧データは全件を保留/運用者限定にして古い承認や削除済み情報の自動想起を防ぐ。
  - [ ] 運用確認: 実電源断・ディスク故障・本番データ復旧訓練は未実施。自動復元/別マシン同期/アプリ停止中の定期処理は未実装。旧 JSON 追記プロセスは移行前に停止する必要がある ([運用手順](docs/memory-operations.md))。
- [ ] **配信前の実機検証**: Windows、VOICEVOX、音声デバイス、OBS、YouTube/Twitch の開始・受信・発話・停止と障害復帰を確認し、結果と未確認事項を記録する。
  - 未実施。今回の作業では実機 (VOICEVOX・音声デバイス・OBS・実コメント接続・実配信) での確認を行っていない。

完了条件: 審査失敗時に出力されず、障害や同時操作後も安全に停止・再開できる。投稿の成否不明時に重複投稿せず、実機で一連の動作を確認する。

第1段階の残ブロッカー (2026-12-08、第5段階で更新): OBS と実発話を伴う Studio 操作確認、実機での一連の検証 (従来 LiveSession のコメント時間期限は第5段階の作業で実装済み)。トランザクション保存への移行と独立プロセス/強制終了の検証は完了。実電源断・本番 DB 復旧訓練は残る。

## 第2段階 — soul.md を人格の正本にする

- [x] **soul.md 読み込み**: `PersonaPackage` に新旧ファイルの優先順位と警告を実装し、新のみ・旧のみ・両方・欠落を検証する。既存外部ペルソナを壊さない。
- [x] **人格の移行**: サンプルと外部ペルソナの移行手順を用意し、感情タグ等の機械的契約をモード指示に整理する。旧ファイルの削除は互換実装と移行確認の後に行う。
- [x] **周辺機能の移行**: Reflect の提案先、Setup の検査、各モード、README、`docs/persona-architecture.md` とテストを新契約に合わせる。提案は自動適用しない。
- [x] **全活動での一貫性**: Live・実況・X・ブログ・Reflect が同じ人格スナップショットを使い、モード指示や外部入力で安全制約を上書きできないことを確認する。
- [x] **構成の統一**: CLI と Studio の生成処理・設定解決・依存関係生成を共通化し、設定の優先順位と即時反映範囲を明文化する。

実装・検証 (2026-12-08):
- `PersonaPackage.SoulPrompt` / `SoulFileName` / `Warnings`。`CharacterPrompt` は旧 API の互換エイリアス。schema v1 を維持し、両方ある場合も結合しない。空・過大・読み取り不能な soul.md は旧ファイルへ戻さず拒否する。
- 人格とロード済みモード指示を保持。`ActivityRuntime` が CLI / Studio の設定適用、Persona / LLM / 審査 / メモリ生成を共通化し、`StudioActivityRuntime` が明示 personaDir/provider を先に選択する。UI で provider のみ変更したときに変更前のモデルを選んでいた不具合も修正。
- Reflect / 壁打ちのプロンプト・Markdown 提案は soul.md を参照。提案は自動適用しない。Setup は正本・互換警告・Reflect/壁打ちを含む6モードを表示し、Studio のパス検査も人格ファイルを検証する。
- サンプル soul.md の既存内容を保持して旧サンプルの境界を補完。感情タグ契約を Live/実況のモード指示へ移し、旧 character.md は削除していない。README / CLAUDE.md / persona-architecture / マニュアル / ローカルの persona・blog スキル手順等を更新し、外部ペルソナのコピー・内容レビュー・モード契約移行を手順化した。
- `SoulMigrationTests` / Setup / Reflect / Studio のテストで互換選択、警告、サイズ・空・読み取り不能、6モードの優先順位・スナップショット、設定優先順位、人格名の実行中保持、提案による非変更、ホストの資源解放・復旧を検証。

最終検証 (2026-12-08): `dotnet build AiTuber.sln --no-restore` は警告0・エラー0。`dotnet test AiTuber.sln --no-build --no-restore` は10プロジェクト・489件合格 (失敗0・スキップ0、開始時461件から28件追加)。Chrome のヘッドレス検証は8項目合格。`git diff --check` とブラウザ検証スクリプトの構文検査も成功。テストの TRX とブラウザの JSON/画像は、この作業の報告ファイルに絶対パスを記録した。

第2段階の残確認: 外部ペルソナリポジトリ自体の変更と運用者の内容レビューは行っていない (互換読み込みを維持)。実際の人格の口調・VOICEVOX の声・OBS・実コメント接続の一巡は第1段階の実機検証に残す。自動テストでモデルが安全指示に従うことや実配信の品質を保証したとは扱わない。

完了条件: 既存ペルソナとの互換性を保ちつつ、全活動が `soul.md` を正本として利用し、人格提案を人間が確認して反映できる。

## 第3段階 — 視聴者から見える表現を増やす

- [x] **統合セッション**: コメントと画面を同一セッションで収集し、単一の生成・審査・音声経路に流す。既存のコメントのみ・実況のみも維持し、音声が重複しないことをテストする。
  - 実装 (2026-12-08): `Live/Unified/UnifiedSession`。コメントソースと画面キャプチャ (`IScreenSource`、最新1枚のみ保持) を背景で並行収集し、話題選択 → 生成 → 全文審査 (コメント/フリートークは LiveSpeech、画面は Commentary 用途) → 合成・再生を1本のループで直列実行。発話中に届いた候補は再生完了後に鮮度を再判定 (割り込みなし)。画面実況は同じ人格スナップショットの `game_system.md`、返答は `live_system.md`。停止時は配信メモを期限付きで保存。
  - Studio: `UnifiedSessionHost` と `POST /api/unified/start|stop` (body: source / target / window (空ならコメントのみ) / game / avatar)、状態は `GET /api/status` の `unified`、操作パネル「統合セッション」。発話資源リース `unified` で Live・実況・他プロセスと排他 (409)。コメント注入は実行中の統合セッションへ振り分け。既存の配信のみ (`LiveSession`)・実況のみ (`CommentaryLoop`)・CLI は変更なし。
  - テスト: `UnifiedSessionTests` (コメントと画面の両方に反応しつつ同時再生数1・字幕の開始/終了が交互、審査不許可で無発話・無字幕)、`UnifiedSessionHostTests` (Live 実行中は409・停止後に開始・リース解放後に Live 開始可、開始途中の失敗で資源とリース解放、二重停止)。
  - 確認: 隔離した Studio を実起動し curl で、トークン無し 403、統合開始 → Running、実行中の Live 開始は 409、停止 → Stopped (コメント未注入のため LLM・VOICEVOX 呼び出しなし)。
- [x] **話題の選択**: コメントの鮮度・質問・初見・待ち時間・連投を考慮し、画面実況とコメントの飢餓を防ぐ。古い入力は破棄し、画面取得失敗時はコメントのみで続行する。
  - 実装: `TopicSelector` (純粋・スレッドセーフ)。優先は 一時停止 > コメント > 画面 > フリートーク。コメントは初見 +2・質問 +1・待ち時間 1分 +3・直前ターンに選ばれた作者 -1.5、1ターン同一作者1件まで。コメントが3ターン続くと有効な画面を割り込ませ、画面どうしは最短12秒。コメント期限90秒 (投稿時刻基準)、画面期限20秒、待ち上限200件。選択理由・イベント ID を `TopicSelected` で通知。
  - 劣化動作: キャプチャ失敗・期限切れは通知してコメントのみで続行し再試行、画像非対応 (`LLM_VISION=0` または実行時の非対応エラー) は画面実況を止める、画像要求のレート制限・障害は60秒休止。
  - テスト: `TopicSelectorTests` (飢餓防止の順序、期限切れ、投稿時刻による期限、重複 ID、連投抑制、待ち時間優先、一時停止、上限)、`UnifiedSessionTests` (キャプチャ失敗・画像非対応契約・実行時の非対応で、コメント返答は続行)。
  - 制約: 重み・期限の既定値は暫定。実配信での調整は未実施。
- [x] **アバター連携**: 再生開始・終了と感情をアダプタへ通知する。PuruPuru の対応範囲を確認し、未対応・切断時は neutral に戻して音声を継続する。無効化と Studio の状態表示を用意する。
  - 調査 (sibling の rotejin/PuruPuruPNGTuber 9dc1e73、`scripts/run_local_server.py` と `app.js`): ローカルサーバの API は `/api/obs/input` (targetX/Y・angleX/Y・voiceRaw・talking)・`/api/obs/snapshot`・`/api/obs/config`・`/api/obs/events` のみで、**表情差分を外部から切り替える API は無い**。`/api/obs/input` は操作画面が一定 fps で送り続ける値で、外部送信は競合する。
  - 実装: `IAvatarAdapter` (接続・表情設定・解除) と `AvatarSync`。再生開始で表情、終了・中断・失敗で neutral、未知の感情は neutral、終了通知が無くても保持上限 (20秒) で neutral。アダプタ呼び出しは1本のワーカーで直列・期限2秒で、音声経路は待たない。`PuruPuruAvatarAdapter` は疎通確認 (`GET /`) のみで「表情非対応 (neutral 固定)」と報告し、存在しない API は呼ばない。開始時の `avatar: false` (UI のチェック) で無効化。状態 (Disabled / Connecting / Active / Unsupported / Error) を SSE `avatar` と `/api/status` で表示。
  - テスト: 開始/終了での設定・解除、失敗・無応答でも呼び出し側が待たず Error 表示、保持上限、無効化・非対応で表情操作を呼ばない、PuruPuru は `GET /` のみ、接続不可で Error のまま音声続行、停止時に neutral。実 Studio で PuruPuru 不在時に avatar が Error と表示され、セッションは Running のまま継続することを確認 (発話は行っていない)。
  - 制約: PuruPuru では表情は変わらない (API が無いため)。表情 API を持つアバターの実機連携は未検証。
- [x] **音声と字幕の整合性**: 実際に再生を開始した単位だけを字幕・履歴に反映し、拒否・合成失敗・中断・感情タグ異常を確認する。
  - 実装: `TtsPipeline` に再生状態の通知 (Started / Completed / Cancelled / Failed) を追加し、`AudioPlayer` は出力デバイスの再生開始直後に通知 (`IPlaybackStartAwareSink`)。`UtteranceSpeaker` が文単位で `SubtitleStarted` / `SubtitleEnded` を発火し、再生開始した文だけを履歴・配信メモ・ログに残す (部分発話は `partial`)。未定義の感情タグは neutral、文中のタグは読み上げから除外し警告。配信画面 (overlay) は統合セッションの字幕を SSE `subtitle` で表示し `subtitle-end` で消す。`synced` な reply / commentary は字幕にしない (二重表示防止)。従来の Live / 実況の SSE は変更なし。
  - テスト: 合成失敗以降の文は字幕なし・履歴に入れない、デバイスが再生開始前に失敗したら字幕なし、停止で中断した文は cancelled・部分のみ記録し表情 neutral、`TtsPipelineTests` (通知順・キャンセル・通知側の例外で再生継続)、`SseEventMapperTests`、ブラウザ検証 (合成 SSE で再生開始時の字幕表示、synced の無視、中断で最短表示時間より前に消える)。
  - 制約: 実際の VOICEVOX・VB-CABLE・OBS での字幕と音声のずれは未計測。
- [x] **再接続と重複**: コメントの ID・時刻・ソースを保持し、再接続時の重複排除、古い入力の破棄と欠落通知を実装する。
  - 実装: `Comment` に任意の `Id` / `Source` / `SentAt` を追加 (Twitch は `id`・`tmi-sent-ts` タグ、YouTube は message id・`publishedAt`)。長さ制限・無害化でも保持。統合セッションは ID で重複を除外 (直近5000件)、投稿時刻で期限切れを破棄し、破棄件数 (期限切れ・重複・上限超過) を通知・表示。Twitch は再接続時に「切断中のコメントは取得できていない可能性」(`PossibleGap`) を、YouTube は取得失敗と復旧 (同じ pageToken から再開) を `ICommentSourceDiagnostics` で通知し、統合セッションが配信ログに流す。
  - テスト: Twitch/YouTube の ID・時刻の解析、Twitch の偽ストリームでの切断 → 再接続通知、重複 ID の除外、投稿時刻での期限切れ、通知の配信ログ表示。
  - 制約: 重複排除・期限は統合セッションのみ (従来の `LiveSession` は変更なし)。実ネットワークでの切断・再接続は未検証。
- [ ] **プロバイダ契約**: LLM ごとの画像・ストリーミング対応、期限、レート制限、エラーと使用量を明示し、画像非対応時の代替動作を含む契約テストを整備する。
  - [x] `LlmProviderContracts` (claude / gemini / openai の画像・ストリーミング対応、使用量を返さないこと、期限は呼び出し側、429 は自動再試行しない) と `LlmErrorClassifier` (Cancelled / Timeout / RateLimited / Authentication / InvalidRequest / ServerError / Network / Unsupported / Unknown、ラップされた例外や SDK の Status も分類)。`LLM_VISION=0` で画像入力を無効化。統合セッションは呼び出し回数と失敗種別を数えて表示し、画像非対応で画面実況停止・一時的失敗で休止。
  - [x] テスト: `ProviderContractTests` (偽 HTTP で Claude の 429/401/400/500/529、Gemini の画像要求 429 を分類)、統合セッションの画像非対応時の代替動作。
  - [x] 追加監査: インストール済み OpenAI SDK 2.1.0 の実 `ChatClient` と fake HTTP transport で、通常/画像/ストリーミングの 401/403/400/408/429/500/503 を検証。実 `ClientResultException` を型で分類し、SDK の暗黙リトライを明示的に0回へ変更 (各要求1送信)。Claude/Gemini の同期 `EndOfStream` 読み取りを除去し、HTTP 200 内のエラー・終端前切断も失敗にする。
  - [x] トークン使用量 (2026-12-08 継続): `ILlmUsageReporter` / `LlmUsageMeter`。Claude/Gemini/OpenAI の通常・画像・ストリーミング・旧 API で**プロバイダが報告した値だけ**を通知 (推定・料金換算なし)。途中終了したストリームは受け取った分を未完了として通知、HTTP エラーは通知しない、使用量を返さないクライアントは「不明」。Studio `/api/status` の各セッションと UI、Live / GameCommentary CLI の終了時に表示。`UsageReportingTests` 14件 (OpenAI は実 SDK 2.1.0 が `include_usage` を送ることも確認) と Studio 1件。詳細 [docs/stages1-5-continuation.md](docs/stages1-5-continuation.md)。
  - [x] 料金換算・上限アラート (2026-12-08 実機準備パス): 運用者が設定した単価 (`LLM_PRICE_*` / `LLM_PRICING_FILE`) とプロバイダ報告トークンだけで推定し、`LLM_BUDGET_COST` / `LLM_BUDGET_TOKENS` の警告/上限を 1 回ずつ通知 (自動停止しない)。エンジンは価格を持たない。`LlmBudgetTests` 14件。[docs/llm-budget.md](docs/llm-budget.md)。
  - [ ] 残り: 実 API、実アカウント/モデルでの対応・使用量の実値・割当別レート制限値・実際の請求額との突き合わせは未検証。SDK を fake HTTP で動かした結果は実サービスの疎通確認ではない。

最終検証 (2026-12-08): `dotnet build AiTuber.sln --no-incremental` はエラー0 (警告4件はいずれも未変更ファイルの既存警告: ClaudeClient/GeminiClient の CA2024、XClient の CS0169)。`dotnet test AiTuber.sln` は10プロジェクト・540件合格 (失敗0、開始時489件から51件追加)。Live.Tests と Studio.Tests を5回連続実行して全合格。Chrome ヘッドレスのブラウザ検証は10項目合格 (統合セッションの字幕・パネルの2項目を追加)。

第3段階の残確認 (実機・未実施): VOICEVOX・VB-CABLE・PuruPuru・OBS・実コメント接続 (Twitch/YouTube) を使ったテスト配信で、コメントと画面への反応のタイミング、発話の非重複、字幕と音声のずれ、表情連携不可時の音声・字幕・停止操作を確認していない。話題選択の重みと期限の調整、トークン使用量の計測も未実施。

完了条件: テスト配信でコメントと画面の双方に適切なタイミングで反応し、発話が重ならない。表情連携が使えない場合も音声・字幕と停止操作が機能する。
- [ ] 完了条件の実機確認 (テスト配信) は未実施。

## 第4段階 — 記憶を育てる

- [x] **記憶の取り扱い (管理対象内)**: `MemoryRecord` に人格・種類・出所セッション/イベント・作成/更新/期限・公開範囲・確実性・保留/承認/削除・revision・人物キー・関係を保存。既存審査と追加の秘密/センシティブ表現検査を保存/編集/想起に適用。Studio `/memory.html` で100件ずつ確認、修正、承認、削除、人物一括削除、管理された移行コピーの検証付き削除が可能。Host/Origin/操作トークンを継承。
  - 保持: 既定90日、移行コピー7日。環境変数で設定し、短縮は既存記憶にも適用。期限切れは即時に想起対象外とし、次のストア利用/明示処理で本文等を消去。最大10000有効件、匿名の墓標は保持。原本・旧 `.bak` / `.corrupt-*`・利用者のコピーは勝手に消さない。
- [x] **視聴者の識別 (既定無効)**: Twitch `user-id` / YouTube `channelId` のみを一時メタデータとして取得。表示名へのフォールバックなし。生 ID を JSON/SSE/DB に保存せず、人格・プラットフォームを含む HMAC を DB ごとの鍵で生成。有効化には告知と削除方法の両方を必須化し開始時通知・確認画面を用意。候補作成は運用者の明示操作。無効化後も安定 ID による一括削除が可能。
- [x] **想起 (Live / 統合セッションのコメントターン)**: 同じ人格・承認済み・期限内・未削除・許可用途を検索。語と日本語2文字組のリテラル検索、関連語数/新しさ、適合候補500件まで、既定4件/参照行1600字 (絶対上限10件/4000字)。出所・確実性を付けて区切り、制御文字/区切り偽装を無害化。失敗/候補なしは記憶なし。人物限定は1コメント・同一提供元 ID の Live 入力のみで、複数コメント・他人・投稿/Reflect へ渡さない。
  - 漏出対策: 視聴者別モードでは各要求を現在のターンに限定し、自動配信要約を無効化。一般記憶でも、想起したターンの入力・回答をローリング履歴/新しい要約候補に再利用せず、削除後の復活を防ぐ。追補で X/Blog/Reflect も話題検索へ移行し、重複回避用の投稿/記事履歴だけ用途・期限・承認・人物なしで絞って継続使用する。
- [x] **記憶の更新 (初期の検出規則)**: 実際に発話したログから審査済み要約候補を作り、出所付きで保留。運用者が公開範囲と不確実性を編集・承認する。同文の正規化による重複、手動の同一事実キーによる異文の矛盾候補を最近2000件で検出し、矛盾相手も保留へ戻す。自動で事実を確定せず、`soul.md` は変更しない。
- [x] **回帰テスト**: `SqliteMemoryTests` / `MemoryContextTests`、Live/統合セッションの実ループを fake LLM/TTS で検証。別人格、同名の別人、提供元差、安定 ID 不在、既定無効/無効化後削除、用途、期限、編集競合、矛盾、削除後の想起/履歴/再要約、検索失敗、区切り偽装、PII/秘密検査を確認。独立プロセスの同時移行/追記と writer kill を含む。

第4段階の設計差分・運用残項目:
- [x] 文字列処理による言い換え・否定矛盾の候補検出と想起の順位付け (2026-12-08 継続): `MemorySimilarity`。表記ゆれ/言い換えは `possible-paraphrase` (相手は変えない)、否定・反対語だけが違う要約は `possible-contradiction` (相手の承認済み記憶も保留へ戻し両方とも想起しない = fail-closed)、判定不能は `similarity-unchecked`。想起はひらがな/カタカナ両表記・漢字語・IDF で順位付けし、弱い一致だけでは想起しない。固定データ (8件×9問、無関係2問) で precision/recall ≥0.85・無関係0件を回帰基準化。`MemorySimilarityTests` 19件。
- [ ] 意味レベルの矛盾/言い換え・自由文の事実抽出: 2026-12-08 の実機準備パスで**任意・運用者実行の LLM 補助** (`MemoryTool semantic-review --use-llm [--apply]`) を実装 (矛盾は両方を保留へ・言い換えは注記・事実は引用必須の提案のみ・失敗は記録のみで再試行しない・視聴者記憶は送らない。fake LLM で13件)。**実 LLM での判定精度と実データでの検索精度の評価は未実施** (評価セットが無い)。文字列処理の候補検出は従来どおり矛盾を網羅しない。
- [x] X/Blog/Reflect (壁打ち開始を含む) の記憶文脈を話題に基づく検索へ置換。`--topic` または用途内の最新承認済み配信メモで検索し、種/一致が無ければ想起なし。投稿/記事の履歴は重複回避用に残す。話題が無いフリートーク/画面実況には無関係な記憶を付与せず、視聴者別プロフィールの自動抽出は行わない。
- [ ] 完全な PII 検出・(任意の DB 暗号化は [docs/memory-encryption.md](docs/memory-encryption.md) で実装済みだが既定無効・平文の残置コピーは対象外)・既送信 LLM 入力/既発話の撤回・既存 SSE/端末ログ/録画/外部バックアップの削除は保証しない。原本・旧コピーの削除依頼時の運用は人間が決める。稼働中は約60秒ごとに保持処理するが、プロセス終了中/PC休止中/選択外人格の自動消去タイマーは無い。
- [ ] 本番の旧プロセス停止/移行/復旧訓練、実際の視聴者への告知・削除依頼、Twitch/YouTube 実 ID の取得、VOICEVOX/OBS を伴う過去話題の想起、長時間の遅延/負荷測定は未実施。ローカル fake と隔離 Studio の Chrome 検証は実配信の代わりにはしない。

実装契約・切り替え/削除/復旧の注意は [docs/memory-operations.md](docs/memory-operations.md)。検証証跡は [docs/stage4-validation.md](docs/stage4-validation.md)。本作業では既存の記憶 JSON・人格ファイルを変更せず、実データの移行/削除・外部投稿・実配信は行っていない。

第4段階の最終検証 (2026-12-08): 非増分 solution build はエラー0・既存警告4、solution test は10プロジェクト・576件合格 (失敗/スキップ0、第3段階540件から36件追加)。Chrome は新しい記憶画面6項目・既存10項目合格。Core の NuGet 脆弱性照合、追加 JS の構文検査、`git diff --check` も合格。実機/本番データの検証は上記の未完了項目に残す。

完了条件: 関連する過去の出来事を安全に想起でき、対象外・削除済みの情報を出さない。記憶の確認と削除が可能で、人格ファイルは自動変更されない。

- [x] 上記のローカル実装・fake / 隔離ブラウザでの確認。
- [ ] 実運用での告知・削除・本番データ移行/復旧と実機の想起確認。

## 第5段階 — 実配信で面白さを評価し改善する

実装したのは記録・算出・レビューの枠・比較・運用表示・fake 検証まで。**実配信・実機での評価、運用者によるレビュー、目標値の決定、次回との比較は一度も行っていない**ため、各項目の「実配信」部分は未完了として残す。手順と方針は [docs/evaluation.md](docs/evaluation.md)。

- [ ] **評価記録を用意**: 設定・モデル・ペルソナのバージョン、録画やログの保存方針、良い例・改善例・件数・未確認事項・次回変更を記録する。
  - [x] ツール (2026-12-08): `SessionObservation` (Live) が配信・統合セッションのイベントを記録 (`RecordedEvent`) に変換。見出しに人格名・slug・soul.md とモード指示の内容指紋 (SHA256 先頭16桁)・provider/model・発話モード・ソース種別・主要設定・エンジン版を残す。ファイル保存は `SESSION_RECORD=1` / `Live -- --record` のときだけ (`data/<slug>/sessions/<日時>-<id>.jsonl`、.gitignore 済み、既存ファイルは上書きしない、書き込み失敗は配信を止めず理由を表示)。`Evaluate -- --report` が観測値 (`*.metrics.json`) と評価記録の下書き (`data/<slug>/evaluations/*.md`: 条件・観測値・時刻付き事例・未確認事項は自動、6観点・良い例・改善例・観察範囲・次回変更 (最大3件)・安全・録画方針は運用者が記入) を作る。
  - [x] 保存方針: 視聴者の名前・本文・コメント ID・提供元 ID は記録しない (件数・出所・経過秒のみ)。不許可の本文は記録しない。環境変数の秘密値・トークン形式・メール・電話番号を伏せ字 (`LogRedactor`)。保持は `SESSION_RECORD_RETENTION_DAYS` (既定30日) で `Evaluate -- --purge` (一覧) / `--apply` (削除)、評価記録 Markdown は削除対象外。録画はエンジンでは行わず保存方針を評価記録に記入させる。
  - [ ] 実配信: 実際の配信での記録取得、録画の保存場所・保持期限・公開範囲の決定は未実施。
- [ ] **配信を振り返る**: 遅延・沈黙、繰り返し、コメントの拾い方、キャラクターらしさ、画面・表情・字幕の連動、安全・障害を時刻や事例とともに評価する。
  - [x] ツール: 観測値 (`SessionMetricsCalculator`) — 初回発話、応答遅延 (統合: 話題選択→再生開始 / 従来: コメント選択→発話終了で再生時間を含む) の中央値・95%・最大、沈黙 (30秒超を時刻付きで列挙)、繰り返し候補 (文字2-gram Jaccard ≥0.6、直近10発話)、ターン種別・結果、審査不許可と理由分類、期限切れ・失敗・警告・エラー・アバター連携エラー・故障、拾った/破棄したコメント件数。ログから測れない項目 (キャラらしさ・視聴者反応・実音声/口パク/OBS・コメント選択の妥当性) は「未確認事項」に自動列挙。`Evaluate -- --check` が6観点の評価値 (良い/要改善/問題あり/未確認+理由)・事例・各欄・reviewed 時の記入者/日付を検査し、記入済みの評価記録は `--force` でも上書きしない。
  - [ ] 実配信: 運用者が録画とログを見てレビューした評価記録はまだ無い。キャラクターらしさ・面白さは自動評価しない。
- [ ] **改善を比較する**: 初回の計測結果から目標を定め、少数の変更を行って次回配信と比較する。安全上の問題は回帰テストし、人格の変更は人間がレビューする。
  - [x] ツール: `Evaluate -- --suggest-targets` (初回から目標を提案するだけで保存しない)、`targets.json` (任意の上限値)、`Evaluate -- --compare` (小さいほど良い8指標の改善/悪化/同等±5%/比較不可と目標達成、人格指紋・モデル・モード差の注記)。次回の変更は評価記録で最大3件に制限。人格変更は soul.md を人がレビュー (エンジンは変更しない)。
  - [ ] 実配信: 初回計測・目標値の決定・次回配信との比較は未実施 (比較対象の実記録が無い)。
- [x] **運用状態の可視化**: セッションや依存先の状態、遅延、キュー破棄、審査・失敗理由を表示し、認証情報や不要な個人情報をログに含めない。
  - 実装: Studio「運用状態 (観測値)」パネル (配信・統合それぞれ、実行中は5秒ごと更新)、`/api/status` の `observability`、`GET /api/observability` (見出しと全観測値)。既存の依存先状態 (VOICEVOX/PuruPuru)・キュー/SSE 破棄・LLM 失敗種別・アバター状態の表示と併用。表示・記録に視聴者情報・認証情報・絶対パスを含めない。`CommentsDiscarded` イベントで破棄理由 (queue/expired/duplicate/overflow) を構造化。
  - 制約: ゲーム実況は Studio / CLI とも `IPlaybackAwareSpeaker` / `ICommentaryObserver` でキャプチャ開始 → 出力デバイスの再生開始を測り mode `commentary` で記録 (CLI は追補で対応)。再生開始を通知しない発話先は `unobserved`。伏せ字は正規表現による軽減策で完全ではない。トークン使用量は状態表示のみで評価記録には含めない。既存の SSE 会話ログ・端末出力は従来どおりコメント本文を表示する (記録ファイルには残さない)。
- [ ] **E2E と性能基準**: fake による入力から出力・停止までの自動テストを追加し、実機の初回発話時間と負荷を測って目標を定める。
  - [x] fake E2E: `EvaluationE2ETests` (統合セッションで3コメント → 返答・審査拒否・繰り返し → 停止 → 記録ファイル → 観測値 → 評価記録の下書き → 検査未完了。記録・下書き・観測値に視聴者名・本文・偽 API キー・不許可本文・ペルソナのパスが無いこと、同時再生1)、従来配信のコメント期限、記録失敗時の継続、観測変換の情報落とし。`UnifiedSessionHostTests` (Studio ホストの観測・既定でファイル無し・要約に視聴者情報/キー無し)。ブラウザ検証に運用状態パネルの1項目を追加。
  - [x] fake 経路の性能確認: 20コメント・即時 fake で初回発話 0.05秒・遅延 p95 0.01秒 (エンジン内部のオーバーヘッドの上限確認。テストの上限は初回2秒/p95 1秒)。
  - [ ] 実機: VOICEVOX・LLM・音声デバイスを使った初回発話時間・遅延・負荷 (長時間・大量コメント) の測定と目標値の決定は未実施。
- [x] **既存資料の整理**: `docs/` の現行仕様と本設計との差分を解消し、実装済み・計画中・実機未検証を区別する。
  - 実装: [docs/status.md](docs/status.md) (機能ごとの 実装済み/fake 検証済み/未実装/実機未確認) を追加し、`docs/index.md`・`docs/evaluation.md` (新規)・`docs/studio-architecture.md` (API)・`docs/studio-usage.md`・`docs/manual.md` (環境変数・Evaluate)・`docs/implementation-plan.md` (Phase P)・`docs/e2e-test-architecture.md` (StageCheck 未実装・リハーサル未実施の明記)・`design.md`・`CLAUDE.md` を更新。
  - 制約: 既存設計書の本文 (当時の設計記述) は書き換えず、状態の正本を status.md / TODO.md に寄せた。StageCheck (Phase L) は未実装のまま。

第5段階の検証 (2026-12-08):
- `dotnet build AiTuber.sln --no-incremental`: エラー0、警告4 (いずれも未変更ファイルの既存警告: ClaudeClient/GeminiClient の CA2024、XClient の CS0169)。
- `dotnet test AiTuber.sln --no-build`: 11 プロジェクト中テストを持つ10プロジェクトで598件合格 (失敗0・スキップ0。第4段階の576件から22件追加: Core 15、Live 6、Studio 1)。
- Chrome ヘッドレスのブラウザ検証 (`Studio.Tests/browser-smoke.cjs`、隔離 Studio・キー未設定): 11項目合格 (運用状態パネル/`/api/observability` の1項目を追加)。
- `Evaluate` CLI を一時ディレクトリの合成記録で実行: `--list`・`--report` (下書き生成、2回目は上書き拒否 exit 2)・`--check` (未記入12件で exit 1)・`--suggest-targets`・`--compare`・`--purge` (一覧のみ) の動作を確認。リポジトリの `data/` や実記憶・soul.md は変更していない。
- 実配信・外部投稿・外部送信・実機 (VOICEVOX/VB-CABLE/PuruPuru/OBS/実コメント接続) の利用は行っていない。

第5段階の残項目 (実配信・運用者が必要): 限定的なテスト配信での記録取得と録画方針の決定、運用者による評価記録のレビュー、初回測定からの目標値の決定、少数の変更を加えた次回配信との比較、実機の初回発話時間・負荷の測定。第1〜4段階の実機検証 (配信前の実機検証、テスト配信、本番データ移行/復旧訓練、告知) も未実施のまま。

完了条件: 評価項目に沿った配信記録と、比較可能な次回改善が残り、以降も評価・改善を繰り返せる。測定できなかった項目は未確認として残す。
- [x] 記録・評価・比較を繰り返すためのツールと手順 (fake 検証まで)。
- [ ] 実配信の評価記録と、比較可能な次回改善の実績 (未実施)。

## 第1〜5段階の追加監査 (2026-12-08、この Windows / Orca ワークスペース)

実装可能な保存・プライバシー・期限・統合モード・SDK・観測の具体的な欠陥を修正した。**下記はローカル実装/自動検証の完了であり、各段階の実機/運用/実配信完了ではない**。詳細、テスト内訳、証跡と運用者の作業は [追加監査報告](docs/stages1-5-audit.md)。既存の変更・ユーザーファイルを保持し、コミット/外部公開/メッセージ送信/実配信/本番データ操作/`soul.md` の変更は行っていない。

- [x] **第1・4段階: SQLite バックアップ/復旧**。`MemoryTool backup|list|status|restore`、online backup、integrity/schema/owner/hash の検証と flush、任意の `MEMORY_SNAPSHOT_INTERVAL_HOURS` (0=既定無効、ストア利用時のみ)、保持期限。復旧は新規ディレクトリのみ・全件保留/運用者限定・現在の保持期限適用。旧 DB/JSON を上書きしない。並行追記中のコピー整合性と、別人格/変更 hash/未知 schema/既存復旧先の拒否を検証した。
- [x] **第1・4・5段階: 削除範囲とファイル保護**。管理スナップショットは削除/編集/矛盾/保持期間短縮で無効化し、登録 ID と内容が一致するものだけ削除。変更されたコピーは保持/要確認表示し、現行 DB の削除は続行。評価の purge は拡張子だけの削除をやめ、生成名と明示的な見出しを照合する。リンク/不明形式/別名のユーザーファイル/Markdown を残す。下書き生成は別セッションや不明な metrics、評価欄以外の追記も上書きせず、入力記録との出力先衝突も拒否する。
- [x] **第1・3段階: 期限と出力審査**。Live/統合の生成と終了要約、実況生成、TTS 合成を、キャンセルを無視する Task でも期限内に打ち切る。遅れた結果を発話/保存しない。ストリーム待ちも期限付きにし、進行中 iterator の破棄を完了後へ延期。TTS 供給/合成失敗で現在の再生と未再生バッファを停止。低遅延経路も用途別の長さ/PII/累積本文を検査し、全用途で代表的 credential 形式を拒否する。拒否本文や raw provider error を診断へ出さない。
- [x] **第3段階: 統合モードの資源寿命**。キャプチャの timeout 後に同時タスクを増やさず画面を停止し、コメントは続行。capture の実完了後に破棄し、未完了なら次の画面セッションは409 (コメントのみの再開始は可能)。依存の生成失敗時の avatar 漏れ、source 起動失敗時の診断購読、二重 Dispose、停止後の記録ファイルと旧イベント購読を修正。avatar 接続/破棄にも Task の期限を付けた。
- [x] **第3段階: 実 SDK/ストリームの失敗**。実 OpenAI SDK 2.1.0 の ChatClient と fake HTTP で3経路×7ステータスを検証し、暗黙 retry を0回へ固定。実 ClientResultException と深いラップを分類する。Claude/Gemini は同期 EndOfStream を除去し、SSE 内エラー/終端前切断/Gemini safety 終端で成功の部分回答を返さない。実 API は未使用。
- [x] **第5段階: 観測の正確さ/漏出防止**。5000件超過の観測窓と省略数を UI/API に明示し、初回発話を未確認にする。部分発話の timeout/failure を計上し、最新事象を分類をまたいで時刻順に選ぶ。記録開始失敗に絶対パスを含めず、source 種別は許可リストのみ、SSE の診断は伏せ字化。Studio 記憶画面に管理コピー数/変更済みコピー/自動作成失敗を表示する。

正確な最終検証:

- `dotnet build AiTuber.sln --no-incremental --nologo -v minimal`: **エラー0・警告2**。未変更 `X/XClient.cs` の CS0169 (`_bearerToken` / `_authType`) のみ。初回の CA2024 2件は同期読取の修正で解消。
- `dotnet test AiTuber.sln --no-build --nologo --logger trx`: **10テストプロジェクト・641件合格、失敗0/スキップ0** (従来598件から43件追加)。Core171 / Live123 / Studio106 / MultiLLMClient40 / Voicevox33 / GameCommentary42 / TwitterBot46 / BlogBot39 / Reflect32 / Setup9。プロセス間保存/移行/未 commit writer kill の既存回帰も含む。
- build log は `%USERPROFILE%\AppData\Local\Temp\aituber-final-audit-b9ae6db4d1364fd096fe2a1e6c9d35e1\build-final.log`。最終 test log は同ディレクトリの `test-verified.log`、TRX は `verified-tests\*.trx`。`test.log` は途中の古い期待値2件の失敗を含むため最終証跡ではない。
- Chrome: `node Studio.Tests/browser-smoke.cjs` は **11項目合格**、`node Studio.Tests/memory-browser-smoke.cjs` は **7項目合格** (キー無し/隔離 Studio、合成 SSE と fixture、実ローカル MemoryTool のバックアップ状態を含む)。`%USERPROFILE%\AppData\Local\Temp\aituber-browser-smoke-Mf5Nhh\report.json` と `%USERPROFILE%\AppData\Local\Temp\aituber-memory-browser-3r0FyP\report.json` / `memory-review.png` (目視確認済み)。起動した Studio は終了。
- `node AiTuber.Core.Tests/memory-cli-smoke.cjs`: **5項目合格** (backup/list/status、隔離復旧と既存先非変更、別人格/hash 拒否、オプションと exit code)。証跡 `%USERPROFILE%\AppData\Local\Temp\aituber-memory-cli-BvUqKs\report.json`。fixture は全て一時ディレクトリ。
- `git diff --check` と変更 JS の `node --check` は成功。CRLF 変換の警告はあるが whitespace error は無い。

未チェックのまま残す要求と必要な作業:

- [ ] **外部機器**: VOICEVOX/VB-CABLE/音声デバイス/PuruPuru/OBS の実起動・停止・障害復帰、発話非重複、口パク/字幕同期、初回発話時間/長時間負荷、StageCheck `--audio` / `--lipsync` の実機 pass と閾値調整。fake と合成 SSE は実機の代替ではない。
- [ ] **サービス/アカウント**: 選択した各 LLM モデルの実 vision/stream/期限、割当別 rate limit、実応答でのトークン使用量の値、Twitch/YouTube 実 ID と受信/再接続。実サービスでの確認を捏造せず、認証設定後に別途実施する。
- [ ] **運用者**: 外部ペルソナの内容レビュー、旧 writer の停止、本番 DB 移行/削除履歴と照合した復旧訓練、別媒体/暗号化/保持/旧 JSON・変更済み/未登録コピーの扱い、視聴者への告知と削除依頼の手続き。復旧した候補は照合・不要分の再削除・必要分の再承認・切り替え先の確認が必要。
- [ ] **実配信**: 限定テスト配信での記録/録画方針、運用者の時刻付きレビュー、初回目標値と少数変更後の次回比較。今回は実放送/投稿を行っていない。
- [x] **継続実装 (2026-12-08)**: トークン使用量、Studio の実況専用モードの再生開始観測、文字列処理による言い換え/否定矛盾の候補と想起の順位付け・精度評価、StageCheck (Phase L。実機未実行)。build エラー0・警告2 (既存 CS0169)、11プロジェクト695件合格 (+54)、Chrome 11+7項目合格。証跡と限界は [docs/stages1-5-continuation.md](docs/stages1-5-continuation.md)。
- [ ] **残る実装差分 (追補後)**: 一般的な意味レベルの矛盾/言い換え・自由文からの事実抽出・実データでの検索精度評価、DB 暗号化と鍵/移行運用、アプリ終了中の OS 保持期限スケジュール、使用量の料金換算/上限アラート。StageCheck と使用量・観測の実機/実 API 確認。X/Blog/Reflect の話題検索、実況 CLI の観測、稼働中タイマー、限定形式の好み抽出は下記追補で実装した。自動プロフィール抽出/自動復元/外部同期は実装していない。
- [ ] **保証できない範囲**: 全 PII/秘密/意味的有害性の検出、既送信入力・既発話・SSE/端末ログ・録画・外部コピーの撤回/消去、キャンセルを無視する要求の遠隔実行/課金や遅れたアバター操作、同期 native call 自体の強制終了。capture は1つを保持して再試行を止めるが、永久停止した native call は運用者のプロセス再起動が必要になり得る。実デバイス強制停止と本番の復旧は未検証。

## 残る実装差分の追補 (2026-12-08、この Windows / ローカル Orca ワークスペース)

下記はコードと隔離テストの結果。既存の変更・実記憶・人格ファイルを保持し、コミット/公開/配信/外部メッセージ送信/`soul.md` の変更は行っていない。具体的な契約と判断理由は [継続実装の追補](docs/stages1-5-continuation.md#追補-残る実装差分の対応-2026-12-08)、操作は [記憶の運用](docs/memory-operations.md) と [評価](docs/evaluation.md)。

- [x] **X / Blog / Reflect の話題検索**: `SharedMemory.ForTopic`、各 CLI の `--topic`、Reflect の壁打ち開始。省略時はその用途の最新承認済み配信メモで検索し、種/一致/取得が無ければ想起なし。人格・用途・承認・期限・人物なしの境界、4件/参照行1600字、出所/不確実性/参照データ注記を維持。重複回避用の投稿/記事履歴は用途で絞って残し、無関係な配信メモは送らない。ストア障害時は過去履歴との重複判定もできない。
- [x] **GameCommentary CLI の観測・任意の記録**: Core の JSONL/評価形式を使用、既定はメモリ上のみ、`--record` / `SESSION_RECORD=1` で保存。終了時にキャプチャ開始→再生開始の中央値/初回再生/省略数を表示。`--no-voice` は `unobserved` で発話時刻・遅延なし。保存エラーは種類のみ、既存ファイルは非上書き。停止前未発話の `cancelled`、開始後の `partial`、完了後の遅い通知の無視も検証した。
- [x] **稼働中の保持期限**: `MemoryMaintenance` と Studio hosted service。約60秒間隔・直列・失敗後再試行・終了時の待ち合わせ。Studio は配信セッション停止中も現在の人格の既存 DB を処理し、Live/X/Blog/Reflect CLI もプロセス寿命中に処理する。未使用 DB は自動作成/移行しない。API に成功時刻/周期/失敗種類、記憶画面に周期/失敗/アプリ終了中の動作を表示。変更済み移行コピーは保持して警告し、DB の期限切れ消去は巻き戻さない。明示処理の削除件数も正しく返す。
- [x] **安全な限定事実抽出**: 生成配信メモの全文が `私は猫が好きです。` / `私は猫が嫌い！` のような単文のときだけ自己の好みキー/値を抽出。候補は保留、逆の値は比較対象2000件内の矛盾相手全件の承認も保留、同値の表現差はキーの矛盾にしない (古い承認済み表現だけが残る問題も回帰検証)。引用/条件/複数文/視聴者/他人/数値を推論せず、編集/削除時に古い抽出値を捨てる。意味理解や一般的な事実抽出ではない。
- [x] **StageCheck の実装上の欠陥**: 音声出力時のプロセス間排他、出力の CreateNew/既存内容の保護、一意の既定ディレクトリ、再生開始通知の確認、指定枚数不足と NaN/Infinity の不合格、再生待ち90秒キャンセル期限。テストは画像配列・fake Task・一時ファイルのみで、実機の合格を意味しない。
- [x] **暗号化の実装判断**: 一時 DB で標準 SQLite の平文ヘッダーと `PRAGMA cipher_version` の値なしを確認。現構成に暗号化機能を持つ native provider は無い。[Microsoft の手順](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/encryption) と現行パッケージを照合し、provider 差し替え、鍵保存/復旧/更新、全ツールの接続統一、旧平文コピーと backup/restore の移行検証が必要と記録した。暗号化を有効にしたとは主張しない。

最終検証 (現行コード、失敗/スキップ0):

- `dotnet build AiTuber.sln --no-incremental --nologo -v minimal`: **エラー0・警告2** (既存 `X/XClient.cs` の CS0169 のみ)。ログ `%USERPROFILE%\AppData\Local\Temp\aituber-remaining-build-final-complete.log`。
- `dotnet test AiTuber.sln --no-build --nologo --logger trx --results-directory ...`: **11プロジェクト・723件合格** (前回695件から28件追加)。Core206 / Live123 / Studio108 / MultiLLMClient54 / GameCommentary55 / TwitterBot47 / BlogBot40 / Voicevox33 / Reflect33 / StageCheck15 / Setup9。ログ `%USERPROFILE%\AppData\Local\Temp\aituber-remaining-test-final-complete.log`、TRX は同 Temp の `aituber-remaining-final-trx\`。TRX の counters を合算し total=passed=723、failed=notExecuted=0 を確認した。
- 追加28件: Core16 (用途別の漏出境界・検索種・別人格・バックグラウンド期限/障害再試行/未使用 DB 非作成・変更コピー保持・限定抽出と編集・平文確認)、GameCommentary6 (記録往復/遅延/部分失敗/伏せ字/未観測/記録障害/観測窓/停止/遅延通知)、X/Blog/Reflect 各1 (実 Generator の入力文脈)、StageCheck3 (非上書き/再生開始/枚数不足/不正値)。1テスト内の複数検査は件数を水増ししない。
- Chrome ヘッドレス・キー無し/隔離 Studio: `node Studio.Tests/browser-smoke.cjs` **11項目合格** (`%USERPROFILE%\AppData\Local\Temp\aituber-browser-smoke-TZOg3H\report.json`)、`node Studio.Tests/memory-browser-smoke.cjs` **8項目合格・exit 0** (`...\aituber-memory-browser-yqUuV6\report.json`、ログ `...\aituber-remaining-memory-browser-final.log`)。後者は候補の期限後、記憶 API / MemoryTool を呼ばず読み取り専用 SQLite だけでタイマーの本文消去を確認した。配信セッションは停止したまま。初回成功時の画面 (`...\aituber-memory-browser-Wvkidq\memory-review.png`) も目視確認し、表示崩れなし。最終 runner と一時 Studio の終了を確認した。
- `node AiTuber.Core.Tests/memory-cli-smoke.cjs`: **5項目合格** (`...\aituber-memory-cli-CTh5wy\report.json`)。別の一時 CLI 検証 **6項目合格** (`...\aituber-remaining-cli-e0pqhg1u\report.json`): StageCheck help=0 / 不正引数=2 / 接続拒否の loopback VOICEVOX=2、X/Blog/Reflect の空 `--topic`=1。実画面・実音声を使わず、StageCheck の失敗で artifacts を作らないことを確認した。
- `node --check Studio/wwwroot/memory.js` / `Studio.Tests/memory-browser-smoke.cjs`、`git diff --check`: 成功。Node の `node:sqlite` の ExperimentalWarning はあるがブラウザ検査の失敗ではない。
- 中間のコンパイル/1文字対象の抽出テストの失敗は修正済み。隔離ブラウザの一時 Studio が DLL を保持した際のビルド失敗は、テスト終了/プロセス解放後に上記完全ビルドで解消した。`aituber-remaining-build-verified.log` など中間ログは最終成功の証跡ではない。ブラウザの全検査完了後も Windows の close 待ちが残った中間 runner は自分が起動した PID だけ終了し、最終 runner は準備用 HTTP 本文の drain、先行する Studio 停止、Chrome close の5秒待ち上限、成否の明示 exit で終了処理を修正した。

残す制約・ブロッカー:

- [x] **DB 暗号化/鍵と移行** (実装・隔離検証。2026-12-08 実機準備パス): sqlite3mc による任意の暗号化 DB、DPAPI 鍵ファイル・復旧用コピー・ローテーション・非破壊の検証付き移行/平文エクスポート。既定は平文のまま。[docs/memory-encryption.md](docs/memory-encryption.md)。
  - [ ] 本番 DB の移行・残置した平文コピー (旧 DB・JSON・`.bak`・平文スナップショット) の扱い・復旧用コピーの保管は運用者の作業として未実施。HMAC / secure_delete / OS のファイル権限を DB 暗号化と呼ばない。
- [ ] **一般的な意味矛盾/自由文の事実抽出**: 限定形式以外の文脈、時点、同義語/略語、数値、実データの検索精度は未評価。自動承認や視聴者プロフィール推論はしない。
- [ ] **アプリ終了中の期限**: 終了/PC休止/選択外人格はタイマー対象外、次の利用時に処理する。最終実装パスで運用者が明示実行する `MemoryTool retention [--apply]` と OS スケジューラ連携の手順を追加した (下記)。OS スケジューラの自動登録はしない (**登録・実機スケジューラでの実行は運用者の作業として未実施**)。I/O/DB ロック障害で稼働中処理も遅れ得るため、期限時刻どおりの消去は保証しない。元 JSON・変更済み/未登録コピー・ログ・録画は別途運用者の扱いが必要。
- [ ] **StageCheck 実機**: VOICEVOX/VB-CABLE/PuruPuru/OBS と音声デバイスで未実施。口領域は最終実装パスで `--region` (手動指定) を追加したが、口の自動検出はせず、他アプリの音も識別しない。閾値と領域の校正、OBS までの実到達/obs-websocket、同期 native call の停止は未対応/未検証。
- [ ] **実 API/実配信/運用**: 第1〜5段階の外部機器、実サービス、告知・削除依頼、本番移行/復旧訓練、配信評価と次回比較は引き続き未実施。利用者データ/人格/配信設定を使った検証は今回行っていない。

## 最終実装パス (2026-12-08、この Windows / ローカル Orca ワークスペース)

継続記録 ([docs/stages1-5-continuation.md](docs/stages1-5-continuation.md) の「最終実装パス」) の残りのうち、コードだけで安全に実装できるものの最終パス。既存の変更・未追跡のユーザーファイル・実記憶 (`data/`)・`soul.md` は変更せず、コミット/公開/配信/外部メッセージ送信/OS タスク登録は行っていない。

- [x] **停止中の期限処理 (明示実行)**: `MemoryTool retention` (読み取り専用プレビュー、件数のみ表示) / `retention --apply` (既存 DB にだけ稼働中タイマーと同じ `ApplyRetention`)。DB が無ければ作成・移行せず exit 0、別人格/未知スキーマ/不正オプションは exit 2 で無変更。`SqliteMemoryStore.PreviewRetention` を追加。
- [x] **OS スケジューラ連携の手順**: [docs/memory-operations.md](docs/memory-operations.md) に Windows `schtasks` / systemd timer から `retention --apply` を呼ぶ手順と注意 (事前プレビュー、電源断・休止中は動かない、失敗は OS のタスク履歴) を記載。**登録はしていない**。
- [x] **StageCheck `--lipsync --region x,y,w,h`**: 縮小前に口の周りを切り出して差分を測る (`CaptureRegion`)。画像外・非数・`--lipsync` 以外は exit 2。保存フレームは全体、report.json に `region`。
- [x] **再判断 (実装せず)**: DB 暗号化、意味レベルの矛盾/自由文の事実抽出、obs-websocket・口の自動検出。理由は継続記録の「判断して実装しなかったもの」。

検証 (現行コード、失敗/スキップ0):

- `dotnet build AiTuber.sln --no-incremental --nologo -v minimal`: エラー0・警告2 (既存 `X/XClient.cs` CS0169 のみ)。ログ `%USERPROFILE%\AppData\Local\Temp\aituber-finalpass-Npu8\build.log`。
- `dotnet test AiTuber.sln --no-build --nologo --logger trx`: **11プロジェクト・732件合格** (723件から9件追加)。Core207 / Live123 / Studio108 / MultiLLMClient54 / GameCommentary55 / TwitterBot47 / BlogBot40 / Voicevox33 / Reflect33 / StageCheck23 / Setup9。ログ `...\aituber-finalpass-Npu8\test.log`、TRX は同 `trx\`。
  - 追加: Core 1 (プレビューが DB を作らない・バイト不変・apply 件数と一致・保持日数短縮の事前計数・別人格拒否)、StageCheck 8 (不正領域6例・解析とピクセル変換・領域外の動きを数えない)。
  - 失敗→修正の経緯: 初回のプレビューは JSON 文書の期限を見ており、`expires` 列を使う apply と件数が食い違うことを新テストが検出 (期待1/実際0)。apply と同じ列 + 保持日数による短縮の規則に揃えて合格。
- `node AiTuber.Core.Tests/memory-cli-smoke.cjs`: **6項目合格** (retention 1項目を追加。一時 fixture のみ、`...\aituber-finalpass-Npu8\memory-cli.log`)。障害・復旧系: 存在しない DB への `--apply` で作成しない、別人格 DB・二重 `--apply`・他コマンドへの `--apply` が exit 2 で DB/旧 JSON 不変。
- StageCheck CLI (一時ディレクトリ): 不正 `--region` 3例が exit 2 で成果物なし、`--help` exit 0。実画面・実音声・VOICEVOX は使っていない。
- Chrome ブラウザ検証は今回の変更が Studio UI に触れないため再実行していない (前回の 11+8 項目合格が最新)。

人間/外部の前提が必要で未完了のもの:

- [x] **DB 暗号化**: 実機準備パスで任意機能として実装・隔離環境で検証 (下記)。既定は平文、本番での有効化・移行は運用者の判断で未実施。
- [ ] **停止中の期限処理の運用**: OS スケジューラへの登録判断と登録、実スケジューラでの実行確認、Studio 稼働中の同時実行 (ロック待ち→exit 2) の確認。登録用 XML/systemd ユニットの生成 (`MemoryTool schedule`) は実機準備パスで追加済み、登録は未実施。
- [ ] **StageCheck 実機**: `--audio` / `--lipsync` (領域指定あり/なし) の実機 pass、領域と閾値の校正、OBS 到達確認。
- [ ] **意味レベルの記憶処理**: 任意の LLM 補助は実機準備パスで実装済み。実 LLM・実データでの精度評価が残る。
- [ ] **実 API/実機/実配信/運用者レビュー**: 上記「残す制約・ブロッカー」と第1〜5段階の未チェック項目は変わらず未実施。

## 実機準備パス (2026-12-08、この Windows / ローカル Orca ワークスペース)

残る実装項目のうちコードで安全に実装できるものと、実機検証の準備。既存の変更・未追跡のユーザーファイル・実記憶 (`data/`)・人格ファイルは変更せず、
コミット/公開/配信/外部メッセージ送信/OS タスク登録/音声出力/LLM API 呼び出しは行っていない (Gemini のキーは存在確認のみ)。

- [x] **任意の DB 暗号化** ([docs/memory-encryption.md](docs/memory-encryption.md)): SQLite provider を `Microsoft.Data.Sqlite.Core` + `SQLitePCLRaw.bundle_e_sqlite3mc` 2.1.11 に変更 (鍵なしは標準 SQLite 3.49.1 の平文。既存 Core 207件は無変更で合格)。`MEMORY_DB_ENCRYPTION=1` のときだけ `memory.enc.sqlite3` を使い、鍵は `MEMORY_DB_KEY_FILE` (既定は `%LOCALAPPDATA%\ai-tuber\keys`、Windows は DPAPI) または `MEMORY_DB_KEY`。暗号機能の無い provider・平文ヘッダー・指紋不一致・誤った鍵・混在状態はすべて拒否 (平文で書かない)。
  - `MemoryTool key init|export-recovery|import|verify|rotate`、`MemoryTool encryption status|migrate|export-plaintext`、`restore --snapshot-key-file`。移行/ローテーション/エクスポートは一時コピー → 暗号状態・integrity_check・論理 SHA-256 一致・旧鍵/鍵なしで開けないことを検証 → 上書きなしで配置。平文の移行元は変更・削除しない。暗号化ストアのスナップショットも暗号化し manifest に KeyId。
  - 検証: `MemoryEncryptionTests` 13件、`node AiTuber.Core.Tests/memory-encryption-cli-smoke.cjs` 9項目 (鍵紛失 → 復旧用コピーからの復元を含む)。想起 50 回平均 6.2 ms → 36.7 ms (鍵導出。一時 DB 200件)。
- [x] **推定料金・上限アラート** ([docs/llm-budget.md](docs/llm-budget.md)): `LlmBudgetSettings` / `LlmUsageMeter.BudgetAlert`。運用者の単価だけで計算 (価格を同梱しない)、単価なし・使用量なし・途中終了は「以上」、警告/上限は 1 回ずつ・自動停止なし、不正設定は開始時エラー。Studio 3 ホスト・`/api/status` の `llmUsage.budget`・UI、Live/GameCommentary CLI、semantic-review に接続。`LlmBudgetTests` 14件。
- [x] **意味レベルの審査 (任意の LLM 補助)** ([docs/memory-operations.md](docs/memory-operations.md#意味レベルの審査-任意運用者が明示実行2026-12-08-追加)): `MemorySemanticReviewer` と `MemoryTool semantic-review` (既定は計画表示のみで LLM を呼ばない、`--use-llm` で判定、`--apply` で記録)。保守的な検査と失敗時動作は同文書。`MemorySemanticReviewTests` 13件 (fake LLM)。
- [x] **任意のスケジュール設定** (`MaintenanceSchedule` / `MemoryTool schedule`): `retention --apply` 用のタスクスケジューラ XML (`StartWhenAvailable`・多重起動なし・最小権限) と systemd service/timer (`Persistent=true`) を生成し、手で実行する登録コマンドを表示。新しいディレクトリにだけ書き、**登録・有効化・実行はしない**。`MaintenanceScheduleTests` 11件。
- [x] **実機検証の準備** ([docs/device-validation.md](docs/device-validation.md)): 読み取り専用の `scripts/readiness-probe.ps1` を追加し、この PC で実行。結果: Windows/.NET・VB-CABLE (`CABLE Input`)・OBS (未起動)・Gemini キー (存在のみ)・dry-run 設定は ok。**blocker は VOICEVOX 未起動**、要対応は `PERSONA_DIR` 未設定 (サンプル人格) とぽとふの soul.md 未作成・`VOICEVOX_EXE_PATH` / `PURUPURU_PATH` 未設定・予算未設定・YouTube/X 認証情報なし。
- [x] 付随: Studio の記憶 API が返す `policy` に鍵を含めない (`[JsonIgnore]`)、暗号化が有効なのに未移行のとき稼働中の期限処理がその旨を表示。

検証 (現行コード、失敗/スキップ0):

- `dotnet build AiTuber.sln --no-incremental`: エラー0・警告2 (既存 `X/XClient.cs` CS0169 のみ)。ログ `%USERPROFILE%\AppData\Local\Temp\aituber-readiness-pass\build.log`。
- `dotnet test AiTuber.sln --no-build`: **11プロジェクト・783件合格** (732件から51件追加: Core 37 / MultiLLMClient 14)。Core244 / Live123 / Studio108 / MultiLLMClient68 / GameCommentary55 / TwitterBot47 / BlogBot40 / Voicevox33 / Reflect33 / StageCheck23 / Setup9。ログ・TRX は同 Temp の `aituber-readiness-pass\`。
- `node AiTuber.Core.Tests/memory-encryption-cli-smoke.cjs` 9項目・`memory-cli-smoke.cjs` 6項目・Chrome ヘッドレス `Studio.Tests/browser-smoke.cjs` 11項目 (隔離 Studio・キー無し) 合格。`node --check Studio/wwwroot/app.js` 成功。
- 失敗→修正の経緯: 移行時に書き込みトランザクション中の同一接続で読み取りコマンドを実行して例外 → 別の読み取り専用接続に分離。SQLite が書き込みで開いているファイルのハッシュ取得が共有違反 → 共有読み取りに変更。テストの `\s` がシェル置換で崩れた正規表現を修正。

残る未確認・ブロッカー (人間/外部の前提が必要):

- [ ] **実機**: VOICEVOX の起動 (0.14.10 が Downloads にあるが未起動・未確認)、StageCheck `--audio` / `--lipsync` の実機 pass と閾値/領域の校正、Studio の実起動・発話・OBS 表示 ([docs/device-validation.md](docs/device-validation.md) の Stage 0〜4)。
- [ ] **人格**: `PERSONA_DIR` を本番ペルソナに設定し、ぽとふの soul.md への移行をレビュー (現状は旧 character.md のみ)。
- [ ] **実 API**: Gemini の実応答・使用量の実値・推定料金と請求の突き合わせ、意味レベル審査の実精度 (今回は API を呼んでいない)。
- [ ] **運用者の判断**: 暗号化の有効化と本番移行・平文の残置コピーの扱い・復旧用鍵の保管、保持期限タスクの登録、リハーサル用の単価と上限。
- [ ] **実配信**: Twitch/YouTube の実接続・限定公開での配信・評価記録 (YouTube/X の認証情報は未設定)。

## 実機準備パスの独立監査 (2026-12-08、このマシンの Orca ワークスペース)

既存の作業・実データ・人格は保持。実施した機器確認は読み取り専用 probe と出力デバイス一覧のみ。実 API 呼び出し・音声出力・画面取得・本番移行・配信・外部メッセージ・OS タスク登録・コミットは行っていない。

- [x] **読み取り専用操作の副作用**: `MemoryTool list/status` と `semantic-review` の計画/dry-run が通常の Open を経由し、JSON 移行・期限削除・自動スナップショットを起こす問題を修正。既存 DB の読み取り専用接続へ変更。DB 不在では作成しない。回帰検査はディレクトリ/DB のバイト不変と期限切れレコードで確認。
- [x] **鍵の切り替え失敗**: DB 配置後の指紋ファイル書き込み失敗で新 DB が残り、CLI が `.next` 鍵を消す経路を修正。旧 DB へ戻し、失敗時の `.next` を保持。`key verify` は実復号で古い指紋を診断し、`FingerprintMatches` を表示。復旧鍵 import は指紋不在でも実 DB を復号検証。既定鍵パスの人格文字を制限し、壊れた鍵 envelope の診断を安全化。[復旧手順](docs/memory-encryption.md) を更新。
- [x] **意味レベル審査**: JSON 前後の説明文/コードフェンス・相手の判定漏れを拒否。モデル応答中に比較相手が変わった場合も revision を照合しスキップ。保留/未承認の原則は維持。
- [x] **予算**: 入力/出力の片方だけでも使用量欠如を「以上」と表示。対象プロバイダ/モデルに一致しない価格表で料金上限を開始させない。極端な負のトークン上限を設定エラーとして拒否。
- [x] **保持期限スケジュール**: コマンドを PowerShell/POSIX shell 向けに引用。systemd のエスケープ/制御文字を拒否し、登録手順は root ではなく `systemctl --user` に修正。登録/有効化はしない。ユーザーマネージャー常駐・同じポリシー/鍵環境は運用者の前提。
- [x] **readiness probe**: HTTP リダイレクトを拒否し本文を出さない。アプリと同じプロセス環境を参照し、dry-run は未設定または正確な `1` のみ安全と判定。タスク照会の shell 経由を廃止。ローカル HTTP fixture で拒否と本文非表示を確認。
- [x] **実機手順**: [docs/device-validation.md](docs/device-validation.md) に完全な StageCheck/Studio コマンド、長い口パク検査文、正規化領域、固定閾値、Studio の保存済み設定の優先、音声ロック、停止時要約の課金を明記。`Live --twitch/--youtube` が LLM・発話・記憶更新を伴うことを訂正。Evaluate の記録パス引数も補正。

検証証跡:

- `dotnet build AiTuber.sln --no-incremental --nologo -v minimal`: **エラー0・既存 CS0169 警告2件** (`X/XClient.cs`)。ログ `%TEMP%\aituber-readiness-audit\build.log`。
- `dotnet test AiTuber.sln --no-build --nologo --logger trx`: **11プロジェクト・802件合格、失敗/スキップ0** (783件から19件追加: Core244→260、MultiLLMClient68→71)。最終 TRX `%TEMP%\aituber-readiness-audit\final\` (途中の800件の結果は `full\`)。
- `node AiTuber.Core.Tests/memory-encryption-cli-smoke.cjs`: **12項目合格** (`%TEMP%\aituber-enc-cli-rFkmB4\report.json`)。`memory-cli-smoke.cjs`: **6項目合格** (`%TEMP%\aituber-memory-cli-oTgXlX\report.json`)。いずれも一時データ/生成鍵のみ。
- `node scripts/readiness-probe-smoke.cjs`: URL 検査・本文非表示・リダイレクト非追従・リクエスト境界の拒否が合格 (loopback のテストサーバーのみ)。
- 読み取り専用 probe: **ok12/info15/warn4/blocker1、exit 1**。blocker は VOICEVOX 未起動。保存結果 `%TEMP%\aituber-readiness-audit\readiness-final.json`。`Live -- --list-devices` exit 0 で CABLE Input を確認。Gemini 鍵は存在確認のみ。PuruPuru/OBS 未起動、Studio ポート5100空き、サンプル人格、予算未設定、保持期限タスク未登録を再確認。
- UI は変更していないため Chrome の実機起動/追加ブラウザ検査はしていない。

残る制約は上段の未完了項目を維持する。特に **DB・指紋・鍵の切り替え全体の電源断に対する原子性は保証しない** (失敗時の鍵保全と実鍵検証で復旧)、Linux/arm64 の実動作とスケジューラ登録/実行、実機 StageCheck/OBS、実 API の料金/意味審査精度、本番移行と平文残置コピーの整理は未実施。次は人格/鍵/予算の運用判断 → VOICEVOX/PuruPuru 起動 → Stage 1 → Studio manual → 実接続/実配信の順に人が進める。
