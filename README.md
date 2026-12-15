# AI Tuber

Claude API を頭脳とする AITuber(AIバーチャル配信者)を動かすためのツール一式です。
配信でのリアルタイム視聴者対話・ゲーム実況・X(Twitter)への自律投稿を行います。
開発者が喋る必要はありません。実行環境は Windows を想定しています。

## できること

第4段階では、記憶をローカル SQLite に保存し、Studio の [記憶の確認画面](http://127.0.0.1:5100/memory.html) で候補の確認・修正・承認・削除ができます。配信後の要約は承認待ちとなり、視聴者別記憶は既定無効です。旧 JSON の一度だけの取り込み・保持期間・告知・削除の運用は [記憶ストアの手順](docs/memory-operations.md) を参照してください。

### 1. AIキャラクターとのおしゃべり(実装済み)

ペルソナパッケージ(後述)の `soul.md` に書かれた人格を読み込み、LLM が視聴者コメントに応答します。
応答は VOICEVOX で音声合成され、VB-CABLE 経由で PuruPuruPNGTuber に渡ることで
アバターが口パクします。

```
コメント → Claude(人格) → VOICEVOX(音声合成) → VB-CABLE → PuruPuruPNGTuber(口パク) → OBS配信
```

- **LLM を選べる**: Claude / Gemini / OpenAI(GPT)を切り替えて使えます
- **会話の文脈を保つ**: 直近12ターンの会話履歴を渡すため、話の流れを踏まえた返答をします
- **コメントが途切れたら自動でフリートーク**: 45秒コメントが無ければ自分から話し始めます
- **禁止ワードフィルタ**: 不適切な応答は破棄して発話しません
- **配信メモの自動生成**: 配信終了時に内容を要約して SQLite に保留候補として保存します。承認と用途の指定後に X の投稿に利用できます
- **人格を差し替えられる**: 人格は「ペルソナパッケージ」として外部ディレクトリ/別リポジトリで管理し、
  環境変数 `PERSONA_DIR` の向け替えだけで別キャラとして起動できます(後述)
- **YouTube Live / Twitch のコメント取得に対応**: `--youtube <videoId|URL>` または
  `--twitch <channel|URL>` で実配信のコメントに応答できます(Twitch は API キー不要)

### 2. X(Twitter)への投稿(実装済み)

- **PostX**: コンソールから入力したテキストを X に投稿するツール
- **TwitterBot**: 配信メモをもとに Claude が自律的にツイート文を生成し、
  9〜24時の間に 180〜360 分のランダム間隔で投稿します。既定は dry-run(コンソール出力のみ)で、
  `TWEET_DRY_RUN=0` を設定したときだけ実投稿します

### 3. ゲーム実況(実装済み)

ゲームのウィンドウを 12 秒間隔でキャプチャし、Claude の Vision 機能で画面を認識して
実況コメントを生成・発話します。実況は 3〜5 文のまとまった話として生成されます
(生成上限は環境変数 `COMMENTARY_MAX_TOKENS`、既定 500)。

```
dotnet run --project GameCommentary -- --window "<ウィンドウタイトルの一部>"

# ペルソナの knowledge/minecraft.md をゲーム知識として実況に反映する
dotnet run --project GameCommentary -- --window "Minecraft" --game minecraft
```

- **ゲーム知識を渡せる**: ペルソナパッケージの `knowledge/<名前>.md` にゲームのルール・用語・
  実況で触れると良いポイントを書いておくと、`--game <名前>`(または環境変数 `GAME_KNOWLEDGE`、
  Studio の「ゲーム知識」欄)でその知識を踏まえた実況になります
- 直近 4 件の実況を文脈として渡し、同じ話の繰り返しを防ぎます

### 4. ブログ記事の自動投稿(実装済み)

配信メモをもとに Claude が記事を生成し、別リポジトリ
[Atoyr/ai-tuber-blogs](https://github.com/Atoyr/ai-tuber-blogs)(GitHub Pages)へ公開します。
既定は dry-run で、`BLOG_DRY_RUN=0` のときだけ commit & push します。

## 実装状況

| 機能 | 状態 |
|---|---|
| LLM とのメッセージ送受信(Claude / Gemini / OpenAI) | 実装済み |
| VOICEVOX を使ったおしゃべり機能 | 実装済み |
| キャラクター人格・記憶・禁止ワードフィルタの共通基盤 | 実装済み |
| Live 配信本体(コンソール入力でのローカルテスト) | 実装済み |
| X への投稿機能(手動投稿) | 実装済み |
| YouTube Live のコメント自動取得 | 実装済み(実配信での動作テストは未実施) |
| Twitch チャットの自動取得(API キー不要) | 実装済み(実配信での動作テストは未実施) |
| X への自律投稿(TwitterBot) | 実装済み(dry-run 既定) |
| ゲーム実況(Vision) | 実装済み |
| ブログへの投稿機能(BlogBot) | 実装済み(dry-run 既定。公開先の GitHub Pages 設定が残) |
| ストリーミング発話・感情タグ・コメント優先度(品質向上) | 実装済み |
| Studio 配信コントロールパネル(ローカル Web UI) | 実装済み(実機での通し確認は未実施) |

詳細な進捗は [docs/implementation-plan.md](docs/implementation-plan.md) を参照してください。

## 事前準備

1. **.NET 10 SDK** をインストールします
2. **VOICEVOX** をインストールして起動します(`http://127.0.0.1:50021` で待ち受けます)
3. 仮想オーディオデバイス(VB-CABLE / VoiceMeeter など)をインストールし、
   PuruPuruPNGTuber のマイク入力をその出力側(例: `CABLE Output`)に設定します
4. 使用する LLM の API キーを環境変数に設定します
   (既定は Claude の `ANTHROPIC_API_KEY`。Gemini / OpenAI も選べます。詳細は後述)
   環境変数の設定は下記の **Setup - 初期セットアップ UI** から GUI で行えます。

## 使い方

### Setup - 初期セットアップ UI

LLM API キー / VOICEVOX 設定 / 外部アプリ (VOICEVOX の exe・PuruPuruPNGTuber の
run_local_server.bat のパス) / X 認証情報を GUI から一括で設定できる WPF アプリです。
Windows でのみ動作します。

```
dotnet run --project Setup
```

- タブごとに「この項目を保存しない (スキップ)」チェックボックスがあり、
  未設定のまま保存対象から外せます
- 音声出力デバイスは現在利用可能なデバイス一覧から選択できます
- 保存すると **ユーザー環境変数** に書き込まれ、
  新しく起動した Live / Chat / TwitterBot から有効になります
  (既に開いている PowerShell / CMD セッションには反映されません)
- TwitterBot の本番投稿では投稿権限付き OAuth 2.0 ユーザートークン `X_ACCESS_TOKEN` を使います。期限前に手動更新してください。Setup は `PostX/.env` を変更しません

### Live - 配信本体

コンソール入力を視聴者コメントに見立てて、応答から発話までの一連の流れを試せます。

```
dotnet run --project Live -- --console
```

コメントを入力すると、キャラクターが応答して喋ります。
45秒放置すると自分からフリートークを始めます。
`Ctrl+C` で終了すると、その日の配信内容を要約して SQLite に保留候補として保存します。

実配信のコメントを取得する場合:

```
dotnet run --project Live -- --youtube <videoId|URL>   # YouTube Live (要 YOUTUBE_API_KEY)
dotnet run --project Live -- --twitch <channel|URL>    # Twitch (匿名接続 / APIキー不要)
```

#### 使用する LLM の切り替え

Claude / Gemini / OpenAI(GPT)のいずれかを選べます。既定は Claude です。
`--provider` オプション、または環境変数 `LLM_PROVIDER` で切り替えます。

```
dotnet run --project Live -- --console --provider gemini
dotnet run --project Live -- --console --provider openai
```

選んだプロバイダに対応する API キーの環境変数を設定してください。

#### 出力デバイスの選択

VOICEVOX の音声を流す出力デバイス(VB-CABLE / VoiceMeeter などの仮想オーディオデバイス)を選べます。
デバイス名は部分一致で判定されます(既定は `CABLE Input`)。

```
dotnet run --project Live -- --list-devices                    # 利用可能なデバイス一覧を表示して終了
dotnet run --project Live -- --console --device "VoiceMeeter"  # コマンドラインで指定
dotnet run --project Live -- --console --select-device         # 起動時に対話で選ぶ
```

環境変数 `VOICEVOX_OUTPUT_DEVICE` でも既定値を上書きできます。
指定したデバイスが見つからないときは対話ピッカーにフォールバックします。

| プロバイダ | API キー | モデル指定(任意) | 既定モデル |
|---|---|---|---|
| `claude` | `ANTHROPIC_API_KEY` | `CLAUDE_MODEL` | `claude-sonnet-4-6` |
| `gemini` | `GEMINI_API_KEY` | `GEMINI_MODEL` | `gemini-2.5-flash` |
| `openai` | `OPENAI_API_KEY` | `OPENAI_MODEL` | `gpt-4o` |

#### その他の環境変数

| 環境変数 | 既定値 | 説明 |
|---|---|---|
| `PERSONA_DIR` | `personas/default` | ペルソナパッケージのディレクトリ(下記「ペルソナ(人格)の差し替え」参照) |
| `LLM_PROVIDER` | `claude` | 使用する LLM(`claude` / `gemini` / `openai`) |
| `VOICEVOX_URL` | `http://127.0.0.1:50021` | VOICEVOX の API エンドポイント |
| `VOICEVOX_SPEAKER_ID` | (persona.json の値) | 話者 ID の上書き(`GET /speakers` で確認できます) |
| `VOICEVOX_OUTPUT_DEVICE` | `CABLE Input` | 音声の出力先デバイス名(部分一致 / VB-CABLE 以外の仮想デバイスも指定可) |
| `CHARACTER_NAME` | (persona.json の値) | コンソールに表示するキャラ名の上書き |

### Studio - 配信コントロールパネル (ローカル Web UI)

会話ログの閲覧・テストコメントの注入・設定変更・配信の開始/停止・
VOICEVOX / PuruPuruPNGTuber の起動をブラウザから行えます(localhost 限定・外部投稿なし)。

```
dotnet run --project Studio -- --open   # http://127.0.0.1:5100 を既定ブラウザで開く
```

UI から VOICEVOX / PuruPuruPNGTuber を起動する場合は `VOICEVOX_EXE_PATH` /
`PURUPURU_PATH`(PuruPuru は exe ではなく同梱 `run_local_server.bat` のパス)を設定します
(未設定でも手動起動したアプリを自動検出します)。
詳細は [docs/studio-usage.md](docs/studio-usage.md) を参照してください。

### Chat - LLM の疎通確認

Claude / Gemini / OpenAI のいずれかと対話し、任意で VOICEVOX 発話も試せます。

```
dotnet run --project Chat
```

### PostX - X への投稿

コンソールから入力したテキストを X に投稿するコマンドラインツールです。

リポジトリルートから `dotnet run --project PostX` を実行します。`TWEET_DRY_RUN` の未設定・空・`1` はプレビューです。`0` の場合だけ `X_CLIENT_ID` と `X_CLIENT_SECRET` で対話認可し、TwitterBot と同じ公開ログに記録します。作業ディレクトリの非公開 `.env` を使う場合も既存の環境変数が優先されます。人格・データルートを他の CLI と揃えてください。

### 自動投稿の確認と復旧

TwitterBot と BlogBot はそれぞれ `TWEET_DRY_RUN`、`BLOG_DRY_RUN` の明示的な `0` でのみ公開します。未設定・空・`1` はプレビューです。生成には外部 LLM を利用します。未解決時は [復旧手順](design.md#公開と復旧) を参照してください。

### 記憶の引継ぎ

旧版から更新する前に、必要な `data/<slug>/memory.json` を退避してください。追跡から外れた旧ファイルは Git の更新時に削除される場合があります。DB の閲覧では移行しません。初回書込みの前に [保全・暗号化・初期化](docs/memory-operations.md) を確認してください。

## ペルソナ(人格)の差し替え

このリポジトリは「AITuber エンジン」に徹し、キャラクターの人格は**ペルソナパッケージ**
(1人格 = 1ディレクトリ。通常は別リポジトリ)として外部管理します。
環境変数 `PERSONA_DIR` を向け替えるだけで、C# のコードを変更せずに別キャラとして起動できます。
フォーマットの正式契約は [docs/persona-architecture.md](docs/persona-architecture.md) を参照してください。

```
# 未設定なら同梱のサンプルペルソナ (personas/default) で起動する
dotnet run --project Live -- --console

# 外部のペルソナリポジトリを指定して起動する
$env:PERSONA_DIR = "..\ai-tuber-potofu"
dotnet run --project Live -- --console
```

### ペルソナパッケージの構成

| ファイル | 必須 | 役割 |
|---|---|---|
| `persona.json` | ○ | マニフェスト(表示名・slug・VOICEVOX 話者ID・感情スタイル・追加禁止ワード) |
| `soul.md` | ○ | 人格の正本(名前・口調・性格・価値観・避けたい振る舞い) |
| `character.md` | 互換 | soul.md がない場合のみ読み込む旧形式 (非推奨) |
| `live_system.md` | 使うモードのみ | 配信モード専用の指示 |
| `tweet_system.md` | 〃 | ツイートモード専用の指示 |
| `game_system.md` | 〃 | ゲーム実況モード専用の指示 |
| `blog_system.md` | 〃 | ブログモード専用の指示 |
| `knowledge/<名前>.md` | 任意 | ゲーム知識(実況で `--game <名前>` / `GAME_KNOWLEDGE` を指定したとき使用) |

- 必須ファイルや起動するモードの md が無い場合は、不足ファイル名を示して起動時にエラーになります
- schema v1 のまま `soul.md` を優先します。旧 `character.md` のみでも警告付きで動作し、両方ある場合は警告して `soul.md` だけを使います。自動コピー・削除・結合はしません。[移行手順](docs/persona-architecture.md#soulmd-への移行-schema-v1)で内容を確認してください。
- 感情タグや文字数・JSON 等の出力契約はモード指示に置きます。Reflect は `soul.md` 宛ての提案を別ファイルに出し、人間が手で反映します。
- 設定の優先順位は「エンジンのデフォルト値 < persona.json < 環境変数」です。
  たとえば話者 ID は persona.json の `voice.speakerId` が使われ、環境変数 `VOICEVOX_SPEAKER_ID` を
  設定した場合のみそちらが優先されます
- 配信メモやツイート履歴は `data/<slug>/` の SQLite に保存されます。`memory.json` は初回移行用です。作業ディレクトリが異なる場合は `AITUBER_DATA_DIR` に同じ絶対パスを指定してください
- 同梱の [personas/default/](personas/default/) はフォーマットの実例を兼ねたサンプルです。
  新しいペルソナを作るときはこれをコピーして書き換えてください

> **ぽとふで起動する場合**: 従来の人格「ぽとふ」は private リポジトリ
> [Atoyr/ai-tuber-potofu](https://github.com/Atoyr/ai-tuber-potofu) に移動しました。sibling に clone し
> `PERSONA_DIR=../ai-tuber-potofu` を設定してください(未設定だと同梱サンプルが起動します)。

## プロジェクト構成

| プロジェクト | 説明 |
|---|---|
| `AiTuber.Core/` | 人格・記憶・禁止ワードフィルタ・設定の共通基盤 |
| `Live/` | 配信本体(コメント取得 → 応答 → 発話のメインループ。コンソール / YouTube / Twitch) |
| `GameCommentary/` | ゲーム実況(ウィンドウキャプチャ → Vision 実況 → 発話。Windows 専用) |
| `TwitterBot/` | X への自律投稿ボット(dry-run 既定) |
| `BlogBot/` | ブログ記事の自動生成・公開(dry-run 既定) |
| `Voicevox/` | VOICEVOX クライアントと NAudio による音声再生・TTS パイプライン・感情タグ |
| `MultiLLMClient/` | Claude / Gemini / OpenAI を抽象化した LLM クライアント |
| `X/` | X API v2 クライアント |
| `Setup/` | 初期セットアップ用 WPF アプリ (Windows 専用) |
| `Chat/`, `PostX/` | 動作確認用のコンソールアプリ |

## ビルドとテスト

リポジトリのルートから、全プロジェクトをまとめてビルド・テストできます。

```
dotnet build
dotnet test
```

テストプロジェクトは `AiTuber.Core.Tests` / `Live.Tests` / `MultiLLMClient.Tests` / `Voicevox.Tests` /
`TwitterBot.Tests` / `GameCommentary.Tests` / `BlogBot.Tests` の7つです。

## ドキュメント

**Web 版マニュアル(GitHub Pages): https://atoyr.github.io/ai-tuber/**

- 利用者向け運用マニュアル: [docs/manual.md](docs/manual.md)
  (Web 版: [manual](https://atoyr.github.io/ai-tuber/manual.html))
- Studio の使い方: [docs/studio-usage.md](docs/studio-usage.md)
- 設計と動作仕様: [docs/architecture.md](docs/architecture.md)
- ペルソナ外部化(人格の別リポジトリ管理)の設計: [docs/persona-architecture.md](docs/persona-architecture.md)
- タスクと進捗: [docs/implementation-plan.md](docs/implementation-plan.md)

Web 版は `docs/` 配下を GitHub Actions(Jekyll)でそのまま公開しています
(ワークフロー: [.github/workflows/pages.yml](.github/workflows/pages.yml))。
