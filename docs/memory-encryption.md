# 記憶 DB の暗号化 (任意・既定無効)

更新日: 2026-12-08。対象は `data/<slug>/memory.sqlite3` (第4段階の記憶ストア)。**既定は従来どおり平文**で、
運用者が `MEMORY_DB_ENCRYPTION=1` と鍵を用意したときだけ暗号化 DB (`memory.enc.sqlite3`) を使う。
実装・自動検証は一時ディレクトリと生成した鍵だけで行い、**既存の実データ (`data/`)・人格ファイルは変更していない**。
本番 DB の移行は運用者の作業として未実施。

## 方式

| 項目 | 内容 |
| --- | --- |
| SQLite | `Microsoft.Data.Sqlite.Core` 10.0.15 + `SQLitePCLRaw.bundle_e_sqlite3mc` 2.1.11 (SQLite3 Multiple Ciphers、SQLite 3.49.1)。全プロセスでこのネイティブ SQLite を使う。**鍵を渡さない限り標準 SQLite と同じ平文ファイル**で、既存の 207 件の Core テストは差し替え後も無変更で合格 |
| 暗号 | sqlite3mc の既定 ChaCha20-Poly1305 (ページ単位、改ざん検知付き)。鍵は 32 バイト乱数を 64 文字の hex として `PRAGMA key` に渡す (sqlite3mc 内で PBKDF2-SHA256 による鍵導出) |
| ファイル | 暗号化時は `memory.enc.sqlite3` (+ 指紋ファイル `memory.enc.sqlite3.keyid`)。平文の `memory.sqlite3` とは別名で、**平文ファイルは移行でも変更・削除しない** |
| 開く前の検査 | 暗号化が有効なのに暗号機能の無い provider だった (`PRAGMA cipher` が空) / ファイル先頭が平文 SQLite / 指紋が鍵と違う / 鍵で読めない (SQLite error 26) → すべて `MemoryKeyException` で拒否し、平文で書き込まない |
| 混在状態 | 有効なのに平文 DB しか無い → `MemoryEncryptionMigrationRequiredException` (何も作らない)。無効なのに暗号化 DB がある → 拒否 (古い平文 DB を黙って使い続けて記憶が分裂・削除済み記憶が復活するのを防ぐ) |
| 想起の失敗 | 鍵エラー時、`Recall` は従来どおり「記憶なし」で続行 (fail closed)。記憶 API (Studio) は 503、CLI は exit 2 |
| スナップショット | 暗号化ストアのスナップショットは同じ鍵で暗号化し、manifest に `KeyId` を記録。復旧は鍵の指紋を照合し、別の鍵 (ローテーション前の鍵) は `--snapshot-key-file` で渡す。復旧先の暗号化有無は復旧時の設定に従う (暗号化スナップショット → 平文への復旧も可) |
| 性能 | 接続ごとに鍵導出が入る。一時 DB 200 件の想起 50 回平均で平文 6.2 ms → 暗号化 36.7 ms (このマシン、Release)。LLM 応答に比べ小さいが、実機の配信での影響は未測定 |

## 設定

| 環境変数 | 既定 | 意味 |
| --- | --- | --- |
| `MEMORY_DB_ENCRYPTION` | 0 | `1` で暗号化 DB を使う。`0` のまま鍵の変数だけ設定すると起動時エラー (設定漏れの検知) |
| `MEMORY_DB_KEY_FILE` | `%LOCALAPPDATA%\ai-tuber\keys\<slug>.memory-key.json` (Linux は `~/.local/share/ai-tuber/keys/`) | 鍵ファイル。**リポジトリ・`data/` の外**に置くので、`data/` をコピー・同期しても鍵は付いていかない |
| `MEMORY_DB_KEY` | 空 | 64 文字 hex の鍵を直接渡す (鍵ファイルより優先)。DPAPI が無い Linux (ラズパイの TwitterBot) 向け。プロセス環境に見えるため、`EnvironmentFile` を 600 権限で置く等の運用が前提 |

鍵ファイルは JSON (`format` / `persona` / `keyId` / `protection` / `data`)。Windows では **DPAPI (CurrentUser)** で包むため、
同じ Windows ユーザー以外・別 PC では復号できない。Linux 等では包まずに保存し、グループ/他人に読める権限なら読み込みを拒否する (chmod 600)。
鍵の値はログ・JSON・例外・`ToString()` に出さず、表示するのは指紋 `KeyId` (SHA-256 の先頭 16 hex) だけ。Studio の `/api/memory` が返す `policy` にも鍵は含まれない。

## 手順 (運用者)

すべて `dotnet run --project MemoryTool -- <コマンド>` (または発行済みの `MemoryTool.exe`)。`--memory data/<slug>/memory.json --persona <slug>` を付けると `PERSONA_DIR` に依存しない。
**移行・ローテーションの前に Studio・Live・実況・TwitterBot・BlogBot・Reflect をすべて停止する** (書き込みが残っていると移行はロック待ちで失敗、ローテーションは名前変更が失敗して何も変えない)。

### 1. 鍵の用意と退避

```
MemoryTool key init                                   # 鍵ファイルを作成 (既存なら exit 2。上書きしない)
MemoryTool key export-recovery --out E:\offline\potofu-memory-key.json
```

- `export-recovery` は**包まれていない**鍵のコピー。Windows では継承を切り、本人に限定した ACL を設定して出力する。インポートでも権限を検査する。ACL 非対応の媒体では保護された保管先を別に用意する。パスワードマネージャーや取り外し可能媒体など、PC の外へ移して元のファイルは削除する。
- DPAPI の鍵ファイルは Windows の再インストール・ユーザー削除で使えなくなる。**この復旧用コピーが無いと暗号化 DB は二度と読めない** (エンジンに鍵の復元手段は無い)。

### 2. 移行 (平文 → 暗号化)

```
MemoryTool backup                     # 平文 DB の管理スナップショット (任意)
set MEMORY_DB_ENCRYPTION=1            # PowerShell: $env:MEMORY_DB_ENCRYPTION = "1"
MemoryTool encryption migrate
MemoryTool key verify
```

`migrate` の処理: 旧 JSON ロック + 平文 DB の書き込みロックを取ったまま、平文 DB を一時ファイルへ SQLite backup → スナップショット登録を除去 → `PRAGMA rekey` で暗号化 →
暗号状態・`integrity_check`・人格・**論理 SHA-256 (スキーマ・全記憶行・メタデータ) が移行元と一致**・鍵なしでは開けないことを検証 → 平文 DB のバイト列が処理中に変わっていないことを確認 →
`memory.enc.sqlite3` へ上書きなしで移動。失敗時は自分が作った一時ファイルだけを消し、何も変更しない。

**移行後も平文のまま残るもの** (出力の `PlaintextCopiesRemaining`。エンジンは消さない):
`memory.sqlite3`・`memory.sqlite3.snapshots/`・旧 `memory.json`・`memory.json.migration-*.bak`。
暗号化 DB で各アプリの動作を確認した後、運用者が保管/削除を判断する。削除するまでは「記憶は暗号化されている」とはみなさない。
OS のファイル削除は SSD 上の痕跡を完全には消さない (BitLocker 等のディスク暗号化との併用を推奨)。

### 3. 確認と状態

```
MemoryTool encryption status          # どのファイルが存在するか (DB は開かない)。鍵エラーもここで分かる
MemoryTool key verify                 # 実際に鍵で読み取り専用に開き integrity_check と論理 SHA-256。FingerprintMatches も確認
```

### 4. 鍵のローテーション

```
MemoryTool key rotate
MemoryTool key export-recovery --out E:\offline\potofu-memory-key-<日付>.json
```

新しい鍵を `<鍵ファイル>.next` に作成 → 暗号化 DB を一時ファイルへコピーして新しい鍵で再暗号化・検証 → 現在の DB を
`memory.enc.sqlite3.retired-<旧KeyId>-<時刻>` に改名 (Windows で他プロセスが開いていれば改名失敗。Linux の改名ではこの排他は保証できないので、必ず全アプリを停止する) → 改名後の旧 DB の内容が
コピー時と同じことを確認 (違えば元に戻して中止) → 新しい DB を配置 → 鍵ファイルを `<鍵ファイル>.retired-<旧KeyId>` に退避して `.next` を本番へ。

旧鍵・旧 DB・旧スナップショット・旧い復旧用コピーは**同時に**破棄するまで旧鍵で読める。ローテーションは「今後の書き込みを新しい鍵にする」操作で、既に出回った旧ファイルを無効にはしない。
`MEMORY_DB_KEY` (環境変数) 運用ではローテーションを拒否する (新しい鍵の配布先をエンジンが知らないため。鍵ファイル運用に切り替えてから行う)。
指紋ファイルの配置失敗も旧 DB へ戻す。**失敗時には `.next` を保持する** (配置/ロールバックの途中でプロセスが落ちていた場合の復旧鍵を失わないため)。
DB・指紋ファイル・鍵ファイルの切り替え全体は単一トランザクションではない。電源断/強制終了後は下記の実鍵検証を行うまで再起動しない。

### 5. 復旧

| 状況 | 対処 |
| --- | --- |
| 鍵ファイルを失った (PC 再インストール等) | `MemoryTool key import --from <復旧用コピー>`。指紋照合に加えて**実 DB があれば復号を検証**するので、指紋ファイルが無くても誤った鍵を登録しない。既存の鍵ファイルは上書きしない |
| ローテーションが途中で止まった (`.next` が残る) | 全アプリを停止し、DB・指紋・現在の鍵・`.next`・退避 DB/鍵を保全する。現在の鍵で `key verify`、次に `$env:MEMORY_DB_KEY_FILE='<.next の絶対パス>'` で `key verify` を実行する (確認後は元の環境設定に戻す)。指紋が古くても **実際に復号・integrity_check に成功した鍵**が現行 DB の鍵。`.next` だけ成功なら現在の鍵を新しい名前へ退避して `.next` を本来の名前へ改名。現在の鍵が成功する場合だけ `.next` を退避して再実行できる。両方失敗なら鍵を消さずスナップショット/退避 DB からの隔離復旧へ進む |
| `key verify` が成功するが `FingerprintMatches=false` | 通常のアプリは引き続き拒否する。全アプリ停止のまま指紋ファイルを別名に保全し、検証に成功した `KeyId` を使う JSON (`{"format":1,"keyId":"<検証済み KeyId>"}`) を元の `.keyid` パスに新規作成する。現在の鍵で `key verify` を再実行し、一致を確認してから再開する。指紋だけを見て復旧鍵を削除しない |
| 暗号化 DB が壊れた | 暗号化スナップショットから `MemoryTool restore --snapshot ... --destination <新しいディレクトリ>\memory.json --persona <slug> [--snapshot-key-file <旧鍵>]`。従来どおり全件「保留・運用者のみ」で復旧 |
| 暗号化をやめたい | `MemoryTool encryption export-plaintext --destination <新しいディレクトリ>\memory.json` で検証済みの平文コピーを作り、内容を確認してから運用者が切り替える (暗号化 DB は残る) |

## 検証 (2026-12-08、このマシン)

- `MemoryEncryptionTests` 18 件: 既定は平文 / 暗号化 DB に本文の平文が残らない・標準 SQLite で読めない / 誤った鍵・指紋なしでも拒否し想起は空 /
  混在状態の拒否と何も作らないこと / 移行の非破壊 (平文 DB・JSON のハッシュ不変、記録一致、再実行拒否) / ホットジャーナル・鍵なしの拒否 /
  ローテーション (旧鍵拒否・退避 DB は旧鍵で同一内容・旧スナップショットは旧鍵でのみ復旧) / 暗号化スナップショットの平文復旧 /
  平文エクスポート (元 DB 不変) / 鍵ファイル (DPAPI・上書き拒否・別人格・改ざん検知・復旧用) / 鍵ファイル欠如時にディスクへ触れない / 鍵が ToString・JSON に出ない / SharedMemory 経由。
- `node AiTuber.Core.Tests/memory-encryption-cli-smoke.cjs` 12 項目: MemoryTool の key/encryption コマンドを一時ディレクトリで通し実行 (鍵紛失からの復元・指紋なしの誤鍵インポート拒否・配置失敗時の DB 復元と `.next` 保持・読み取り専用の計画を含む)。独立監査で Core の鍵/読み取り/審査/スケジュールと LLM 予算の回帰検査も追加 (詳細は TODO.md)。
- 既存の Core テスト・`memory-cli-smoke.cjs` は provider 差し替え後も合格。

## 保証しないこと・未確認

- **本番データの移行は未実施** (運用者がアプリを止め、バックアップを取ってから実施する)。Linux (ラズパイ) 上での暗号化 DB の動作、`linux-arm64` 発行物での sqlite3mc ネイティブライブラリの読み込みは未確認 (パッケージに linux-arm64 のネイティブバイナリが含まれることだけ確認)。
- メモリ上の平文 (プロセス内のページキャッシュ・鍵・LLM に送った本文)、平文の残置コピー、SSD 上の削除済み領域、OS のスワップ/ハイバネーションファイルは保護しない。
- 同じ Windows ユーザーで動くマルウェアは DPAPI の鍵を復号できる。暗号化は「PC/ディスク/バックアップの持ち出し・誤共有」への対策で、侵害された端末への対策ではない。
- sqlite3mc の暗号実装そのものの監査はしていない (広く使われている OSS に依存)。
