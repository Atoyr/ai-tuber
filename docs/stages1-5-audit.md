# 第1〜5段階の追加監査 (2026-12-08)

配置はこの Windows マシンの Orca ワークスペース。既存の未コミット変更を保持したまま、TODO のローカルで実装・確認できる保存/削除・期限・審査・統合モード・観測・SDK の問題を修正した。各段階の実機/実サービス/運用者/実配信の条件は完了にしていない。コミット、外部公開、メッセージ送信、実配信、本番の記憶データ操作、`soul.md` の変更は行っていない。

## 修正内容

| 対象 | 修正と検証範囲 |
| --- | --- |
| SQLite の現行データ保護 | `MemorySnapshots.cs` / `MemoryTool`。online backup、integrity/schema/owner/hash 検証、flush、現行 DB の登録、任意の利用時定期作成と保持期限、失敗表示。独立接続の同時追記とスナップショットを検証 |
| 復旧での削除情報の復活 | 元 DB/JSON を上書きせず新規ディレクトリへ復旧。元コピーの変更と別人格/未知 schema を拒否。登録先や移行コピー参照を引き継がず、残存レコードを保留・運用者限定にしてから公開ファイル名へ移す。再承認前は想起不可 |
| 管理バックアップの削除範囲 | 削除・編集・矛盾・保持期限の変更で登録済みの未変更コピーを除去。変更済みファイルは保持/無効化し、現行 DB の削除を続行。コピー数/要確認/自動作成失敗を Studio に表示 |
| 評価ファイルの誤削除 | 拡張子だけの削除を廃止。生成名と明示的な見出しの一致を要求し、リンク/不明形式/別名/無関係の JSONL・metrics・Markdown を保持。preview と apply を維持 |
| 下書きによるユーザー編集の上書き | 既存 metrics は既定で上書きしない。force 時も同一セッションと未編集の生成下書きだけを許可し、評価欄以外の追記も保護。Windows の大文字小文字違いを含む入力/出力の衝突を拒否 |
| 生成・要約・合成の期限 | Live/統合の生成と終了要約、実況の生成、TTS 合成はトークンを無視する Task を待ち続けない。遅れて完成した結果を発話/保存しない。ストリームは MoveNext を期限付きで待ち、進行中の iterator 破棄を完了後へ延期 |
| TTS の途中失敗 | 供給/合成失敗で現在の再生をキャンセルし、未再生のバッファも停止。実際に開始した文だけの字幕/履歴という契約を維持 |
| 統合キャプチャの寿命 | 同期キャプチャの timeout 後は再試行せず画面を停止し、コメントを続行。操作の完了を追跡してから capture を破棄。終了前の新しい画面セッションは409、コメントのみの再開始は可能 |
| 開始/停止の所有権 | 後続依存の生成失敗でも作成済み avatar を破棄。source 起動失敗時に診断購読を解除。統合 Dispose を重複実行しない。停止後の記録ファイルを閉じ、旧セッションのイベント購読を解除 |
| 審査・診断のプライバシー | 全用途で代表的な credential 形式を拒否。低遅延経路も用途別の長さ/PII/累積本文の検査を使用。拒否本文を skip/実況ログに出さない。診断は型/分類を使い、SSE の診断を伏せ字化。記録の source 種別を許可リストに限定 |
| 実 SDK/HTTP 内エラー | OpenAI SDK 2.1.0 の実 ChatClient に fake HTTP を注入し3経路×7ステータスを検証。暗黙 retry を0に固定、実 ClientResultException を分類。Claude/Gemini の同期ストリーム読取を除去し、SSE 内エラー/終端前切断/Gemini safety 終端を失敗扱い |
| 観測の正確さ | メモリ観測の5000件超過を表示し、初回発話を未確認にする。部分発話の timeout/failure も数え、事象は分類をまたいで時刻順に保持。記録開始失敗に絶対パスを含めない |

## 検証証跡

最終 build: `dotnet build AiTuber.sln --no-incremental --nologo -v minimal` はエラー0、警告2。警告は未変更の `X/XClient.cs` の CS0169 (`_bearerToken` / `_authType`) のみ。初回の既存 CA2024 警告2件は、同期 `EndOfStream` の除去により解消した。

最終 test: `dotnet test AiTuber.sln --no-build --nologo --logger trx` はテストを持つ10プロジェクト、**641件合格・失敗0・スキップ0**。開始時の TODO 記録598件から43件追加 (Core17、Live8、Studio2、MultiLLMClient14、Voicevox2)。Core の既存プロセス間追記/未 commit writer kill/旧データ移行の回帰もこの実行に含まれる。

| プロジェクト | 合格 |
| --- | ---: |
| AiTuber.Core.Tests | 171 |
| Live.Tests | 123 |
| Studio.Tests | 106 |
| MultiLLMClient.Tests | 40 |
| Voicevox.Tests | 33 |
| GameCommentary.Tests | 42 |
| TwitterBot.Tests | 46 |
| BlogBot.Tests | 39 |
| Reflect.Tests | 32 |
| Setup.Tests | 9 |

ローカル証跡ディレクトリ:

- `%USERPROFILE%\AppData\Local\Temp\aituber-final-audit-b9ae6db4d1364fd096fe2a1e6c9d35e1\build-final.log`
- 同ディレクトリの `test-verified.log` と `verified-tests\*.trx` が最終641件の結果。`test.log` は初期監査中の古い期待値2件の失敗を含み、最終結果ではない。
- 同ディレクトリの `browser.log` / `memory-browser.log` / `memory-cli.log` が以下の実行ログ。

Chrome ヘッドレス (実ブラウザ・隔離 Studio、LLM/API/TTS キー無し):

- `node Studio.Tests/browser-smoke.cjs`: **11項目合格**。操作保護・設定/token 再取得・overlay 合成 SSE・統合パネル・観測初期表示。`%USERPROFILE%\AppData\Local\Temp\aituber-browser-smoke-Mf5Nhh\report.json`。
- `node Studio.Tests/memory-browser-smoke.cjs`: **7項目合格**。旧 fixture の移行、実ローカル CLI で作ったスナップショットの Studio 表示/編集時無効化、審査/競合/削除/操作保護、元 fixture JSON とコピーした soul.md の非変更。`%USERPROFILE%\AppData\Local\Temp\aituber-memory-browser-3r0FyP\report.json` と目視確認した `memory-review.png`。
- Playwright は既存の `%USERPROFILE%\AppData\Local\Temp\aituber-stage2-browser-93950b3cdbee4552878e4079e97ae3df\node_modules` を NODE_PATH で利用。ブラウザ用 Studio は終了済み。

`node AiTuber.Core.Tests/memory-cli-smoke.cjs`: **5項目合格**。backup/list/status、別ディレクトリへの restore、既存復旧先の非変更、別人格/変更 hash の拒否、誤オプション exit2/help exit0。`%USERPROFILE%\AppData\Local\Temp\aituber-memory-cli-BvUqKs\report.json`。本番 data/ ではなく一時ディレクトリだけで実行した。

`git diff --check`、追加/変更 JavaScript の `node --check` も成功。Git の CRLF 自動変換の警告はあるが whitespace error は無い。

## 真の未完了と運用者の作業

- **外部機器**: VOICEVOX・VB-CABLE・音声デバイス・PuruPuru・OBS の実開始/停止/障害復帰、口パク/字幕のずれ、実際の非重複発話、初回発話/長時間負荷を確認していない。
- **サービス/アカウント**: Claude/Gemini/OpenAI の実 API・選択モデルの vision/stream 対応・割当別 quota/実レート制限、Twitch/YouTube 実 ID・受信/切断/再接続を確認していない。fake transport はこれらの代わりではない。
- **運用者**: 外部ペルソナの内容レビュー/移行、旧 writer の停止、本番 DB 移行/削除履歴と照合した復旧訓練、バックアップ媒体/暗号化/保持/旧 JSON・変更済みコピーの扱い、視聴者への告知/削除受付を決める必要がある。
- **実配信**: 限定テスト配信の記録/録画方針、時刻付きの6観点レビュー、初回の目標値、少数変更後の次回との比較は未実施。リアルな放送/投稿は今回行わない。
- **残る実装差分**: トークン使用量 API、言い換え/否定による矛盾候補 (文字列処理)、想起の順位付けと精度評価、StageCheck、実況専用モード (Studio) の再生開始観測は [stages1-5-continuation.md](stages1-5-continuation.md) で実装した (実機未確認)。意味レベルの矛盾/言い換え、事実キー自動抽出、X/Blog/Reflect の全面的な話題検索、DB 暗号化、停止中の保持期限タイマーは未実装。自動プロフィール抽出/自動復元/外部同期も行わない。
- **限界**: 正規表現で全ての PII/秘密/意味的有害性を検出できない。既送信入力・既発話・SSE/端末ログ・録画・原本/未登録/外部コピーを自動消去しない。キャンセルを無視する外部要求の遠隔実行/課金、遅れたアバター操作、同期 native 処理そのものの終了は保証できない。統合 capture は同時に増やさず保持し、停止しない native call は運用者のプロセス再起動が必要になり得る。実デバイスの強制停止は未検証。

これらは [TODO.md](../TODO.md) の未チェック項目として残す。ローカル自動検証の完了を各段階の実運用完了と扱わない。
