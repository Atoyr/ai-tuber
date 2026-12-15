# TwitterBot の Linux (ラズパイ / 軽量VM) 常時運用設計

配布先では発行ディレクトリ内で `./TwitterBot --check-sqlite` を実行し、バージョンと終了コード 0 を確認する。設定を読み込む前にメモリ内 SQLite の接続だけを検査する。ネイティブ共有ライブラリを含む一式をコピーする。

Windows でローカル検証した構成を Linux に配布するための手順案。Linux ARM64 でのネイティブ SQLite 読み込みと実投稿は未検証。[記憶の運用手順](memory-operations.md) を併せて確認する。

## 目的

X への自律投稿 (TwitterBot) を、配信用 Windows PC とは独立した常時稼働の
Raspberry Pi または軽量 Linux VM 上で動かし、ランダムな時間 (180〜360分間隔・9〜24時) に投稿する。

## 前提の確認 (現状コードの Linux 互換性)

- 発行ディレクトリ一式、`persona.json`・`soul.md`・`tweet_system.md` を含む人格パッケージ、書込み可能な専用データディレクトリを用意する。
- Windows の DPAPI 鍵は持ち込まない。対象 CPU で SQLite 接続と復旧を確認してから運用する。
- `TweetScheduler.InActiveHours` は `DateTime.Now` を使うため、**ホストのタイムゾーンが Asia/Tokyo であることが必須**
  (UTC のままの VM だと 9〜24時判定がずれる)

## 起動方式

systemd timer から `TwitterBot --scheduled` を起動する。時間帯外は投稿をスキップする。`--once` は時間帯にかかわらず一度だけ生成・投稿する。常駐モードとの併用を避ける。

### ランダム間隔の実現

systemd timer の組み合わせで Python 版の仕様 (前回投稿から 180〜360 分後) をそのまま表現できる:

```
OnUnitInactiveSec=180min   # 前回のサービス終了から180分後
RandomizedDelaySec=180min  # さらに 0〜180分 の一様ランダムを加算 → 合計 180〜360分
```

時間帯 (9〜24時) の判定はアプリ側の `TweetScheduler.InActiveHours` に残す
(timer は時間帯を気にせず発火し、時間外ならアプリが「投稿時間外のためスキップ」してすぐ終了する。
常駐版ループの挙動と同じ)。

## デプロイ

### 発行 (Windows 側で実行)

.NET ランタイムをラズパイに入れずに済む self-contained で発行する。`PublishSingleFile` 指定時も SQLite のネイティブライブラリが別ファイルになるため、出力をまとめて配布する。

```powershell
# Raspberry Pi (64bit OS / Pi 3 以降) 向け
dotnet publish TwitterBot -c Release -r linux-arm64 --self-contained -p:PublishSingleFile=true -o publish/twitterbot

# x64 の軽量VM向けなら -r linux-x64
```

注意: 32bit Raspberry Pi OS (armv6/armv7 の Pi Zero / Pi 1) は .NET 公式サポート外。64bit OS を使う。

### 配置 (ラズパイ側)

```
/opt/ai-tuber/
├── TwitterBot              # 実行ファイル (chmod +x)
├── *.so                    # 発行されたネイティブ依存も同じ配置に保つ
├── persona/                # ペルソナディレクトリ (ai-tuber-potofu を clone/転送。PERSONA_DIR で指す)
│   ├── persona.json
│   ├── soul.md
│   └── tweet_system.md
└── data/
    └── <slug>/             # ローカル専用の SQLite と公開ログ
```

配布前に timer を停止し、実行中のサービスが終了したことを確認する。`publish/twitterbot/` の内容をまとめて配置し、更新時も `data/` と人格は保全する。サービスユーザーにデータディレクトリへの書込権限を与える。

### 環境変数 (シークレット)

`/etc/ai-tuber/twitterbot.env` (owner root / `chmod 600`) に置き、unit から読み込む:

```ini
TZ=Asia/Tokyo
PERSONA_DIR=/opt/ai-tuber/persona
AITUBER_DATA_DIR=/opt/ai-tuber/data
LLM_PROVIDER=claude
ANTHROPIC_API_KEY=sk-ant-...
# 本番のみ。投稿権限付き OAuth 2.0 ユーザートークンを期限前に手動更新する
# X_ACCESS_TOKEN=...
# 動作確認が終わるまで dry-run (原則どおりデフォルトは dry-run)
TWEET_DRY_RUN=1
```

あわせて OS 側も `sudo timedatectl set-timezone Asia/Tokyo` にしておく。

### systemd unit

`/etc/systemd/system/twitterbot.service`:

```ini
[Unit]
Description=AITuber TwitterBot (post once)
Wants=network-online.target
After=network-online.target

[Service]
Type=oneshot
User=aituber
WorkingDirectory=/opt/ai-tuber
EnvironmentFile=/etc/ai-tuber/twitterbot.env
ExecStart=/opt/ai-tuber/TwitterBot --scheduled
# LLM 生成 + 投稿に十分な上限
TimeoutStartSec=5min
```

`/etc/systemd/system/twitterbot.timer`:

```ini
[Unit]
Description=AITuber TwitterBot random-interval timer

[Timer]
# 前回実行の終了から 180分 + 0〜180分ランダム = 180〜360分後 (Python版仕様と同一)
OnUnitInactiveSec=180min
RandomizedDelaySec=180min
# OnUnitInactiveSec は一度も実行されていないと発火しないため、起動後の初回発火を用意する
OnBootSec=10min
Persistent=false

[Install]
WantedBy=timers.target
```

```bash
sudo useradd -r -s /usr/sbin/nologin aituber
sudo systemctl daemon-reload
sudo systemctl start twitterbot.service   # まずプレビューで確認する
# 確認後に sudo systemctl enable --now twitterbot.timer
systemctl list-timers twitterbot.timer   # 次回発火時刻の確認
journalctl -u twitterbot.service -f      # ログ
```

## データの隔離と公開復旧

- 同一の投稿先を複数ホストから運用すると、予約・重複検査が分散する。送信元は一台に固定する。稼働中の DB、公開ログ、ロックを別ホストと同期しない。`memory.json` は初回移行用で、編集や再コピーをしても履歴の同期には使えない。
- 同じ環境設定・人格で `--publish-status` を確認する。Pending / Unknown は送信中でないことと公開先の結果を調べ、`--resolve-publish <操作ID> succeeded` または `failed` で確定する。成否が不明なら確定しない。成功済みの履歴反映だけが残る場合は `--sync-publish` で再開する。いずれも再送しない。
- 一回実行の終了コードは正常・時間外スキップが 0、失敗が 1、成否不明が 2、未解決・履歴未反映等の保留が 3。異常時の即時再送を設定しない。

## 運用フロー

1. `TWEET_DRY_RUN=1` で配置する。未設定・空もプレビューになる。`0` と `1` 以外の非空値は起動エラーになる。
2. timer の有効化前に `sudo systemctl start twitterbot.service` で unit の環境変数と作業ディレクトリを使って試す。時間帯内のプレビューも確認する。生成は外部 LLM を利用し、費用が発生し得る。旧 JSON の取込み、投稿履歴の追加、公開ログの記録はしない。端末や journal に出るプレビュー本文の閲覧範囲と保存期間を制限する。
3. timer の発火と時間外スキップを確認する。本番の宛先・権限、DB、復旧手順を確認した場合に限り `X_ACCESS_TOKEN` を設定し、`TWEET_DRY_RUN=0` にする。

## セキュリティ / 運用メモ

- API キーは env ファイル (600) のみ。リポジトリ・バイナリに含めない (既存原則どおり)
- 専用ユーザー `aituber` で実行し、書き込みは `/opt/ai-tuber/data` のみに限定
- ラズパイの死活が気になる場合は Phase 5 (エラー復旧・監視) で
  `OnFailure=` による通知 unit の追加を検討する
