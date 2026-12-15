# 実装状況 (実装済み・計画中・実機未検証)

更新日: 2026-12-13。各設計ドキュメントは目標や当時の設計を含むため、現在の状態はこの表と [TODO.md](../TODO.md) を正とする。
「fake 検証済み」はユニットテスト・fake を使った統合テスト・隔離した Studio のブラウザ検証で確認したことを意味し、
実機 (VOICEVOX / VB-CABLE / PuruPuru / OBS / 実コメント接続 / 実配信) で確認したことは意味しない。

| 機能 | 状態 | 詳細 | 実機・運用で未確認のこと |
| --- | --- | --- | --- |
| Live (コメントのみの配信) | 実装済み・fake 検証済み | [architecture.md](architecture.md) / TODO 第1段階 | YouTube / Twitch の実配信、実発話 |
| 出力審査・全文審査後の発話・入力境界 | 実装済み・fake 検証済み | TODO 第1段階 | 意味的な有害性は判定しない (語リスト・正規表現) |
| Studio 操作保護・排他・停止期限・キュー上限 | 実装済み・fake/ブラウザ検証済み | [studio-architecture.md](studio-architecture.md) | 実発話を伴う開始/停止、OBS ブラウザソース |
| コメントの時間期限 | 実装済み (統合セッション: 90 秒。従来配信: 投稿時刻を持つコメントのみ 90 秒、`LiveSessionOptions.CommentMaxAgeSec`) | TODO 第1段階 | 実コメント接続での鮮度 |
| X / ブログの公開状態管理 (dry-run 既定) | 実装済み・fake 検証済み | TODO 第1段階 | 実 X / GitHub への投稿 |
| 記憶の SQLite 移行・想起・レビュー | 実装済み・fake 検証済み | [memory-operations.md](memory-operations.md) / [stage4-validation.md](stage4-validation.md) | 本番データ移行・復旧訓練・視聴者への告知 |
| SQLite online スナップショット・隔離復旧 | 実装済み・一時 DB で検証。`MemoryTool`、任意の利用時定期作成、hash/整合性/人格確認、全件保留で復旧 | [memory-operations.md](memory-operations.md) / TODO 追加監査 | 本番復旧訓練・別媒体保管。自動復元/外部同期は未実装 |
| soul.md を人格の正本にする | 実装済み | [persona-architecture.md](persona-architecture.md) | 外部ペルソナリポジトリの移行レビュー |
| 統合セッション・話題選択・字幕同期・再接続時の重複排除 | 実装済み・fake 検証済み | studio-architecture.md「統合セッション」 | テスト配信での反応タイミング・字幕と音声のずれ |
| アバター表情連携 | 統合版では許可済みタグを字幕に載せ、Live2D の表情を切り替える。PuruPuru の外部アダプタは neutral 固定 | TODO 第3段階 | 表情 API を持つアバターとの実機連携 |
| 配信の評価記録・観測値・レビュー検査・比較 | 実装済み・fake 検証済み | [evaluation.md](evaluation.md) | 実配信の記録取得、運用者のレビュー、目標値の決定、次回との比較 |
| 運用状態の可視化 (Studio パネル / `/api/observability`) | 実装済み・fake/ブラウザ検証済み | evaluation.md | 配信中の実表示 |
| StageCheck (実機の画面・音声の自動検証) | 実装済み・判定ロジックと引数のみ検証 (**実機で未実行**) | [e2e-test-architecture.md](e2e-test-architecture.md) / [stages1-5-continuation.md](stages1-5-continuation.md) | `--audio` / `--lipsync` の実機 pass、閾値の妥当性、WGC での撮影 |
| 配信リハーサル Stage 0〜4 | Stage 0 のビルド・ローカル自動試験済み。実機未実施 | e2e-test-architecture.md / implementation-plan Phase M | 機材・外部サービスを使う項目 |
| TwitterBot の Linux 常時運用 | CI・発行設定まで | [twitterbot-linux-deployment.md](twitterbot-linux-deployment.md) | 実機配置・timer 運用 |
| トークン使用量の計測 | 実装済み・fake HTTP 検証済み (プロバイダ報告値。Claude/Gemini/OpenAI の通常・画像・ストリーミング、Studio 表示、CLI 終了時表示) | [stages1-5-continuation.md](stages1-5-continuation.md) | 実 API の応答での値 |
| 推定料金・上限アラート | 実装済み・既定無効 (運用者の単価のみ。低料金スクリプト用の設定例あり。通知のみで自動停止しない) | [llm-budget.md](llm-budget.md) | 実 API での金額・請求との突き合わせ |
| 記憶 DB の暗号化 | 実装済み・既定無効・一時 DB/CLI で検証 (sqlite3mc、DPAPI 鍵ファイル、復旧用コピー、ローテーション、非破壊移行) | [memory-encryption.md](memory-encryption.md) | 本番移行、Linux での動作、平文の残置コピーの扱い (運用者) |
| 意味レベルの記憶審査 (LLM 補助) | 実装済み・任意・運用者が明示実行 (`MemoryTool semantic-review`)。fake LLM で検証 | [memory-operations.md](memory-operations.md) | 実 LLM での判定精度、実データでの評価 |
| 停止中の期限処理のスケジュール | 生成のみ実装 (`MemoryTool schedule`。タスクスケジューラ XML / systemd)。登録しない | memory-operations.md | OS への登録と実行 (運用者) |
| 実機検証の準備 | 読み取り専用の `scripts/readiness-probe.ps1` と手順書 | [device-validation.md](device-validation.md) | Stage 0〜4 の実施 |
| 実況専用モードの観測 (再生開始までの遅延) | 実装済み・fake 検証済み (Studio のみ。CLI は対象外) | stages1-5-continuation.md | 実機の再生開始遅延 |
| 記憶の言い換え・否定による矛盾候補、想起の順位付け | 実装済み・fake/固定データで検証 (文字列処理。意味理解ではない。意味レベルは上の LLM 補助) | [memory-operations.md](memory-operations.md) / stages1-5-continuation.md | 実データでの検索精度 |
| obs-websocket 連携・Twitch への書き込み | 計画のみ | architecture.md ロードマップ | — |
