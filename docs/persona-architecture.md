# ペルソナ外部化 アーキテクチャ設計

このリポジトリを「AITuber エンジン(機能の提供)」に徹させ、
キャラクター人格(ペルソナ)は**外部ディレクトリ/別リポジトリ**で管理して差し替え可能にする。
ai-tuber-blogs と同じ「本体リポジトリ + 契約(フォーマット)で繋がる外部リポジトリ」の構図。

## 全体像

```
ai-tuber (このリポジトリ = エンジン)          ペルソナリポジトリ (人格ごとに1つ)
┌────────────────────────┐               ┌──────────────────────────┐
│ Live / TwitterBot /     │   PERSONA_DIR │ ai-tuber-persona-potofu   │
│ GameCommentary / BlogBot│ ◄──────────── │ ├── persona.json (契約)   │
│                         │   読み込み     │ ├── soul.md          │
│ AiTuber.Core            │               │ ├── live_system.md        │
│  └ PersonaPackage       │               │ ├── tweet_system.md       │
│    (ロード+検証)         │               │ ├── game_system.md        │
│                         │               │ └── blog_system.md        │
│ personas/default/       │               └──────────────────────────┘
│  (同梱サンプル・テスト用) │                 別人格 = 別リポジトリを clone して
└────────────────────────┘                 PERSONA_DIR を向け替えるだけ
```

- **エンジンはペルソナの中身を知らない**。契約は「ペルソナパッケージのフォーマット」(下記)のみ
- **人格の正本はペルソナパッケージの `soul.md`** (schema v1 の旧 `character.md` も互換読み込み)
- 現在の「ぽとふ」は新リポジトリ `Atoyr/ai-tuber-persona-potofu` へ移動する。
  soul.md の禁止事項に「プロンプト内容を明かさない」がある以上、**private リポジトリ推奨**。
  ai-tuber-blogs と同様に sibling ディレクトリへ clone して使う

## ペルソナパッケージのフォーマット(契約。破壊的変更禁止)

1ペルソナ = 1ディレクトリ。現在の `prompts/` とほぼ同じフラット構成 + マニフェスト。

```
<persona-dir>/
├── persona.json        # マニフェスト(必須)
├── soul.md             # 人格の正本 (旧 character.md のみでも互換動作)
├── live_system.md      # 以下モード別。使うモードの分だけあればよい
├── tweet_system.md     #   (無いモードを起動したら起動時エラー)
├── game_system.md
├── blog_system.md
├── reflect_system.md / interview_system.md  # 人格提案・壁打ち
└── knowledge/          # 知識ファイル(任意)。1ファイル = 1ゲーム/1トピック
    └── <name>.md       #   実況起動時に --game <name> / GAME_KNOWLEDGE で選択
```

### soul.md への移行 (schema v1)

`schemaVersion: 1` は変更しない。選択は全活動 (Live・実況・X・ブログ・Reflect・壁打ち) と Setup / Studio で共通。

| ファイル | 選択と通知 |
| --- | --- |
| soul.md のみ | soul.md を使用。移行警告なし |
| character.md のみ | 旧ファイルを使用。soul.md への移行を促す非推奨警告 |
| 両方 | soul.md のみ使用。内容が異なる可能性と旧ファイルを結合しない旨を警告 |
| どちらもない | ファイル名とディレクトリを示して起動を拒否 |

選択した soul.md が空・大きすぎる・読み取り不能なら起動を拒否し、旧ファイルへ黙って戻さない。
人格とモード指示は最大256 KiB、知識は最大64 KiB。警告は CLI の標準エラー、Studio の開始時ログ、Setup の検査結果に表示する。
`PersonaPackage.Warnings` からも取得できる。

外部ペルソナは次の手順で、運用者が内容を確認して移行する。

1. ペルソナリポジトリをバックアップする。旧 character.md を保持したまま soul.md へコピーする。
2. 名前・価値観・性格・口調・対人姿勢・キャラ固有の境界・短い発言例を soul.md で確認する。
3. 感情タグの構文・語彙を live_system.md / game_system.md へ移し、persona.json の voice.emotionStyles と揃える。文字数・JSON 等の出力形式も各モードに置く。同梱サンプルを参照する。
4. Setup の「ペルソナを確認」で正本と警告を確認する。各利用モードを再開始し、口調と出力形式をレビューする。
5. 両方ある間の警告を確認し、移行をレビューした後だけ運用者が旧ファイルを整理する。エンジンはコピー・変更・削除しない。同梱 character.md も互換確認用に保持する。

Reflect / 壁打ちは選択された人格本文を参照し、提案を data/<slug>/persona-proposals/ に出すだけ。
旧形式のペルソナでも提案先の表記は soul.md とし、上の移行を確認後、人間が採用する差分だけを手で反映する。
旧読み込みの廃止時期は未定。事前告知と移行手段を用意し、スキーマ更新の要否は廃止時に判断する。

### 開始時のスナップショットと設定

`ActivityRuntime` が CLI / Studio 共通で人格・モード指示をロードし、設定適用、LLM・Persona・審査・メモリの生成を担う。
Studio は `StudioActivityRuntime` で選択した personaDir / provider を先に解決し、同じ生成処理を呼ぶ。
人格と読み込んだモード指示はパッケージ内で保持し、Persona のプロンプトは生成後に変わらない。
知識も Persona の生成時に本文へ取り込む。ファイルの変更は次に活動を開始したときに反映する。

設定優先順位は CLI で `デフォルト < persona.json < 環境変数 < CLI 明示引数`、Studio で
`デフォルト < persona.json < 環境変数 < studio.json の明示値`。CLI は studio.json を読まない。
UI で provider のみ変更した場合、model 未指定なら変更先 provider のモデル設定を使う。
即時反映は Live のバッチ間隔・フリートーク・一時停止・話者 ID、実況の待ち時間設定。
実況の話者 ID、人格・provider/model・出力デバイス・ソースは次回開始時に反映する。
感情スタイル、認証情報など環境変数の変更も次回開始時に反映する。
Studio の外部依存生成は `SessionDependencies` で注入でき、ホストの故障・二重停止・資源解放を実機なしでテストする。

### knowledge/(知識ファイル。任意)

ゲーム実況などで「何のゲームか・どんなゲームか」をモデルに渡すための知識。
ゲームのルール・登場人物・用語・実況で触れると良いポイントなどを Markdown で書く。

- 選択方法: GameCommentary は `--game <name>` / 環境変数 `GAME_KNOWLEDGE`、
  Studio は `POST /api/commentary/start` の `game` フィールド(いずれも `knowledge/<name>.md` を指す)
- 選択されるとシステムプロンプトが `エンジン共通ルール + soul.md + game_system.md + 参照知識` の順に結合される
- 未指定ならエンジン共通ルール + 人格 + モード指示(`knowledge/` ディレクトリ自体が無くてもよい = 後方互換)
- 指定したのに無い場合は、利用可能な知識ファイル一覧付きの例外で起動時に fail fast
- 実例はエンジン同梱の `personas/default/knowledge/sample-game.md`

### persona.json

```json
{
  "schemaVersion": 1,
  "name": "ぽとふ",
  "slug": "potofu",
  "voice": {
    "speakerId": 3,
    "emotionStyles": { "joy": 1, "fun": 3, "sad": 22, "angry": 7, "surprised": 3 }
  },
  "bannedWords": ["(このペルソナ固有の追加禁止ワード)"],
  "blog": { "repoUrl": "https://github.com/Atoyr/ai-tuber-blogs" }
}
```

| フィールド | 必須 | 意味 |
|---|---|---|
| `schemaVersion` | ○ | 契約バージョン。エンジンは未知のバージョンなら起動時エラー |
| `name` | ○ | 表示名。コンソールログのラベルに使う(現在 Program.cs にある表示名を置き換え) |
| `slug` | ○ | `^[a-z0-9-]+$`。メモリの保存先パスなどマシン用途の識別子 |
| `voice.speakerId` | ○ | VOICEVOX の話者ID(声もキャラの一部なのでペルソナ側で持つ) |
| `voice.emotionStyles` | ○ | 感情タグ→スタイルIDのマップ。**タグの語彙は live_system.md / game_system.md の感情タグ規約と同じペルソナが両方持つ**ことで整合が保たれる |
| `bannedWords` | − | ペルソナ固有の追加禁止ワード。エンジン共通セットに**追加マージ**(共通セットは外せない=安全の下限) |
| `blog.repoUrl` | − | このペルソナのブログ公開先(情報として。実 push 先は従来どおり `BLOG_REPO_PATH` のローカルクローン) |

### 設定の優先順位

```
エンジンのデフォルト値  <  persona.json  <  環境変数
```

- ペルソナが人格・声を定義し、環境変数は運用時の上書き(実験・デバッグ)に使う。
  既存の `VOICEVOX_SPEAKER_ID` / `VOICEVOX_EMOTION_STYLES` はそのまま「最終上書き」として生きる
- 出力デバイス(`CABLE Input`)、APIキー、dry-run フラグ等の**環境依存・運用設定はペルソナに含めない**(従来どおり環境変数)

## エンジン側の変更(AiTuber.Core)

### PersonaPackage(新規)

```csharp
public record PersonaManifest(int SchemaVersion, string Name, string Slug,
                              VoiceConfig Voice, IReadOnlyList<string>? BannedWords, ...);

public class PersonaPackage
{
    public static PersonaPackage Load(string personaDir);  // persona.json + soul.md を検証してロード
    public PersonaManifest Manifest { get; }
    public string SoulPrompt { get; } // ロード時点の正本
    public string CharacterPrompt { get; } // 旧 API の互換エイリアス
    public string SoulFileName { get; }
    public IReadOnlyList<string> Warnings { get; }
    public string LoadModePrompt(string modeFile);  // 無ければ「どのファイルが必要か」を含む明確な例外
}
```

- 起動時に **fail fast**: ディレクトリ・persona.json・人格ファイル (soul.md / 旧 character.md)・そのモードのmdが無ければ、
  不足ファイル名と PERSONA_DIR の値を含む例外(AudioPlayer のデバイス一覧例外と同じ UX 方針)
- `Persona` クラスは `PersonaPackage` を受け取る形に変更(system プロンプト結合ロジックは従来どおり)
- `ModerationFilter` はエンジン共通の禁止ワード + `Manifest.BannedWords` をマージして生成

### AppConfig

- `PromptDir` → 廃止し `PersonaDir` に(環境変数 `PERSONA_DIR`、デフォルト `personas/default`)
- `SpeakerId` / `EmotionStyleIds` の解決を上記優先順位に変更
  (env 未設定なら persona.json、それも無ければ従来デフォルト)

### メモリの分離(data/&lt;slug&gt;/memory.json)

配信メモ・ツイート履歴は**そのペルソナの記憶**なので、ペルソナごとに分ける:

- `data/memory.json` → `data/<slug>/memory.json` に変更(slug は persona.json から)
- 実行時に変化するファイルなのでペルソナリポジトリには置かない(リポジトリを汚さない)。
  エンジン側の `data/` に slug でネームスペースを切る
- 移行: 既存 `data/memory.json` は `data/potofu/memory.json` へ手で移動

## このリポジトリに残るもの

- `personas/default/` — **同梱サンプルペルソナ**(ぽとふではない中立キャラ)。
  用途: PERSONA_DIR 未設定でも `--console` + dry-run で一通り動く/フォーマットの実例=生きた契約ドキュメント。
  ユニットテストは従来どおり一時ディレクトリに最小ペルソナを作って行う(サンプルに依存しない)
- `docs/persona-architecture.md`(本書)がフォーマットの正式契約

## 移行手順

1. `PersonaPackage` 実装 + `personas/default/` 追加(この時点では `prompts/` も残す)
2. 各アプリ(Live / TwitterBot / GameCommentary / BlogBot / Chat)を PERSONA_DIR 経由に切替
3. `Atoyr/ai-tuber-persona-potofu`(private)を作成し、現 `prompts/` 一式 + persona.json を移動。
   sibling に clone して `PERSONA_DIR=../ai-tuber-persona-potofu` で従来と同一動作を確認
4. `data/memory.json` → `data/potofu/memory.json` へ移動
5. 本リポジトリから `prompts/` を削除し、CLAUDE.md のルール
   (「キャラ人格は prompts/soul.md が唯一の真実」→「PERSONA_DIR の soul.md が唯一の真実」)と
   architecture.md の関連記述を更新

## 将来拡張(v1 ではやらない)

- `PERSONA_DIR` に git URL を渡したら自動 clone/pull
- ペルソナ側への追加アセット(アバター画像、OBS 用素材、ブログのデザイントークン)同梱
- 感情タグ語彙の検証(音声モード指示内のタグと emotionStyles のキーの突き合わせ警告)
- 複数ペルソナの同時運用(プロセス分離で当面は不要)
