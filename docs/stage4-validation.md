# 第4段階の実装・検証記録

実施日: 2026-12-08 (Asia/Tokyo)。配置: `%USERPROFILE%\src\github.com\atoyr\ai-tuber`、このマシンの Orca ワークスペース。既存の変更済み・未追跡ファイルをリセット/削除せず、必要箇所へ加筆した。コミット、公開、外部メッセージ、実コメント接続、音声再生、実配信、本番データの移行/削除は行っていない。

## 結果

| 検証 | 結果 |
| --- | --- |
| `dotnet build AiTuber.sln --no-incremental --no-restore --nologo` | エラー0、警告4 (既存: Claude/Gemini CA2024、XClient 未使用フィールド CS0169×2) |
| `dotnet test AiTuber.sln --no-build --no-restore --nologo --logger trx --results-directory <下記>` | 10プロジェクト、576件合格、失敗/スキップ0 (第3段階の540件から36件追加) |
| 新しい記憶画面の Chrome ヘッドレス | 6項目合格、ページエラー0。画像も確認済み |
| 既存 `Studio.Tests/browser-smoke.cjs` | 10項目合格、ページエラー0 |
| `dotnet list AiTuber.Core/Medoz.AiTuber.Core.csproj package --vulnerable --include-transitive --format json` | NuGet の照合結果に既知の脆弱性なし。SQLite provider は `Microsoft.Data.Sqlite 10.0.15` |
| `node --check Studio/wwwroot/memory.js` / `node --check Studio.Tests/memory-browser-smoke.cjs` | 合格 |
| `git diff --check` | 合格 (既存の LF→CRLF 通知のみ) |

プロジェクト別件数: Core 139、Live 109、Studio 103、TwitterBot 46、GameCommentary 42、BlogBot 39、Reflect 32、Voicevox 31、MultiLLMClient 26、Setup 9。

## 実行した境界・障害ケース

`SqliteMemoryTests` (29件): BOM を含む JSON の原本と SHA256 コピーの一致、配列順序・日付・同文重複・全件照合、一度だけの取り込み、原本を後で修正しても再取り込みしないこと、削除後の再起動でも復活しないことを確認した。壊れた JSON/欠落した要素/不一致の既存コピーでは schema と import marker を含めて rollback し、修復後の再試行が成功する。変更された管理コピーは上書き/削除しない。

独立した `dotnet` 子プロセス4個が同じ JSON/DB に初回アクセスし、各20件の追記を行った。初期1件と合わせて81件すべてを保持し、重複移行なし・移行コピー1個・原本不変を確認した。同一プロセス内の複数インスタンス試験とは別の OS プロセスである。別の子プロセスは SQLite 書き込みトランザクション内で全レコードを書き換えて待機し、親が kill した。再接続で commit 済みの元の本文と履歴が回復した。これは writer 異常終了試験であり、実電源断試験ではない。

保存コールバックと審査の途中例外、未知 schema、壊れた DB、別人格所有者、既定無効の人物記憶、提供元/人格別の HMAC、安定 ID 不在/表示名の拒否、生 ID 非保存、無効化後の人物削除、用途別権限、期限前後、保持期間短縮、編集競合、同文の重複、同一キーの矛盾、本文/人物キーの消去、再承認拒否、関連度/件数/文字数、区切り偽装、SQL パラメータ、旧日付からの秘密/指示混入、代表的な PII/秘密/センシティブ表現を確認した。

Live の追加7件 (`MemoryContextTests` 4件、YouTube ID 解析1件、Live/統合セッション各1件): 別人・複数コメント・安定 ID 不在では人物記憶を付与しないこと、人物 ID が JSON/SSE に出ないこと、想起した参照データをローリング履歴に書き戻さないことを確認。実際の Live / 統合セッションのループを fake LLM/TTS/再生先で動かし、想起した回答の後にレコードを削除しても、次の要求や配信後要約から内容が復活しないことを検証した。既存の出力審査/停止/公開/dry-run/人格非変更テストも全件合格。

Chrome の記憶画面試験は隔離した一時ディレクトリのペルソナと JSON を使い、移行表示、Host/Origin/トークン、候補修正/承認、HTML のテキスト表示、古い revision の409、削除後の本文消去、既定無効/PIIの400、管理コピー削除、原本と `soul.md` の不変を検証した。LLM/TTS/APIキーを空にし、配信や公開を行っていない。

## 証跡

このマシン上の実行ログ・10個の TRX・集計 JSON:

`%USERPROFILE%\AppData\Local\Temp\aituber-stage4-validation-b72c92b71160495bb0d218ebaf020160\`

- `build.txt`: 最終非増分ビルド
- `tests.txt`: 最終 solution test と各 TRX のパス
- `summary.json`: 10 TRX の件数・合格・失敗の集計元

Chrome (記憶画面): `%USERPROFILE%\AppData\Local\Temp\aituber-memory-browser-4ypNSC\report.json` と `memory-review.png`。

Chrome (既存10項目): `%USERPROFILE%\AppData\Local\Temp\aituber-browser-smoke-saJYGQ\report.json`。

Playwright は既存の一時インストール `%USERPROFILE%\AppData\Local\Temp\aituber-stage2-browser-93950b3cdbee4552878e4079e97ae3df\node_modules` を `NODE_PATH` に指定して再利用した。新しい依存ディレクトリやブラウザプロファイルを既存ファイルに上書きしていない。

リポジトリ `data/` の tracked 差分は空で、`data/` に `*.sqlite3` は作成されていない。実データの確認時 SHA256 (本文は出力していない):

| ファイル | SHA256 |
| --- | --- |
| `data/default/memory.json` | `184119FA3F228ABD73C55EC48A3F984B184E93B9B97142F372957FA698D35FAC` |
| `data/potofu/memory.json` | `626E852465AD2B5FD4160F5C8C0856B8A1F8AE73F1AB29FDC43539F82A7C9AF1` |
| `personas/default/soul.md` | `04DA65D0627DBD5F1C7B14EDBBE3BAF604F675614222C5654F97C2BE0CDB8911` |

## 未実施・未実装

本番データの切り替え/復旧訓練、旧プロセスの停止確認、実電源断/ディスク故障、Linux の native SQLite 配布/遠隔同期、VOICEVOX/VB-CABLE/OBS と実 Twitch/YouTube ID を伴う想起・削除運用は未実施。実際の告知と削除依頼の窓口は運用者が確認する。定期 SQLite スナップショット/自動復元、意味による矛盾検出・自動事実キー抽出、完全な PII 判定、DB 暗号化、停止中の自動消去は未実装。X/Blog/Reflect は既存の直近履歴フローを用途等で絞ったまま使用する。

管理されたコピーは期限処理/明示操作で消せるが、保存された原本・旧コピー・外部バックアップ・ログ・録画や送信済み LLM 入力まで消去したとは扱わない。検索が失敗した場合は記憶なしで進み、すでに進行中/送信済みの回答の撤回は保証しない。これらは [TODO.md](../TODO.md) と [記憶の運用手順](memory-operations.md) に未完了として残した。
