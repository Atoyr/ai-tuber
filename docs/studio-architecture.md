# Studio(配信コントロールパネル)アーキテクチャ設計

配信中に使うローカル Web UI。ブラウザから **会話ログの閲覧・設定変更・配信の開始/停止・
VOICEVOX / PuruPuruPNGTuber の起動** を行えるようにする。
配信者(開発者)は喋らない前提なので、配信中の操作はすべてこの画面に集約するのがゴール。

## 全体像

```
ブラウザ (http://127.0.0.1:5100)
   │  静的UI + REST + SSE(イベントストリーム)
┌──▼───────────────────────────────────────────┐
│ Studio (ASP.NET Core / Kestrel, localhost限定)│
│ ├── AppLauncher     ── Process.Start ──► VOICEVOX (engine)      │
│ │                   ── Process.Start ──► PuruPuruPNGTuber (run_local_server.bat) │
│ ├── LiveSession(Live から抽出したループを in-process 実行)      │
│ │     ICommentSource(console/twitch/youtube) + UI注入コメント   │
│ │     → LLM → フィルタ → TtsPipeline → AudioPlayer(CABLE Input) │
│ └── StudioSettings  ── data/studio.json(UI で編集した設定)     │
└──────────────────────────────────────────────┘
```

- **Studio は Live の置き換えではない**。配信ループ本体を `LiveSession` クラスに抽出し、
  従来の `dotnet run --project Live -- --console` (CLI) と Studio (Web) の両方から同じループを使う
- **Setup(WPF)との棲み分け**: Setup = APIキー等シークレットの初期設定(ユーザー環境変数への保存)。
  Studio = 配信中の運用操作。**Studio では APIキーを表示・編集しない**(設定済み/未設定の表示のみ)。
  配信中に画面共有してもシークレットが映らないようにするため
- **外部投稿はしない**(発話・キャプチャ・プロセス起動のみ)。dry-run 原則に抵触する操作は持たない

## プロジェクト構成

- プロジェクト: `Studio/`(`Microsoft.NET.Sdk.Web`、`net10.0-windows10.0.19041.0`、名前空間 `Medoz.Studio`)
- 参照: `Live`(LiveSession / ICommentSource 実装)、`GameCommentary`(WindowCapture / CommentaryLoop)、
  `AiTuber.Core`、`Voicevox`、`MultiLLMClient`
- フロントエンドは `Studio/wwwroot/` の **素の HTML + CSS + JS(ビルド不要・外部ライブラリ不要)**。
  リアルタイム更新は Server-Sent Events(`EventSource`)を使い、SignalR 等のクライアントJSを持ち込まない。
  このリポジトリに node ツールチェーンを増やさない(Nuxt は ai-tuber-blogs 側だけ)
- 待ち受けは **`http://127.0.0.1:5100` 固定(localhost のみ)**。LAN には公開しない。
  ポートは環境変数 `STUDIO_PORT` で変更可
- 操作保護(`StudioRequestGuard`): 全要求で Host(127.0.0.1 / localhost / [::1] + ポート)と Origin を許可リストで検証し、
  状態を変える要求(POST/PUT 等)は起動ごとのランダムな操作トークン(`X-Studio-Token`)を必須にする。
  トークンは同一オリジンの `GET /api/session` でだけ取得でき、UI(app.js)が自動で付与する
- 配信と実況の開始は `SessionCoordinator` が原子的に排他し(409)、別プロセスの Live / GameCommentary CLI とも
  `data/locks/speech.lock` で音声出力を排他する

起動:

```
dotnet run --project Studio            # ブラウザで http://127.0.0.1:5100 を開く
dotnet run --project Studio -- --open  # 既定ブラウザを自動で開く
```

## Live のリファクタリング(LiveSession 抽出)

現在 `Live/Program.cs` に in-line で書かれている配信ループを `Live/LiveSession.cs` に抽出する。
**挙動は変えない**(4秒バッチ・45秒フリートーク・12ターン履歴・フィルタ違反時の履歴破棄・
終了時の配信メモ要約はそのまま)。

```csharp
public sealed class LiveSession : IAsyncDisposable
{
    public LiveSession(LiveSessionOptions options, ICommentSource source,
                       Persona persona, ModerationFilter filter, SharedMemory memory,
                       VoicevoxClient voicevox, AudioPlayer player);

    public Task RunAsync(CancellationToken ct);          // ループ本体 (Ctrl+C / Stop で抜けて配信メモ保存)
    public event Action<LiveEvent>? EventRaised;         // UI・コンソールへの通知 (下記)
    public void UpdateOptions(Action<LiveSessionOptions> mutate); // 実行中パラメータの変更
}

// UI・ログに流すイベント。UI 非依存の record にして Live 側に置く
public abstract record LiveEvent(DateTimeOffset At);
public record CommentsPicked(DateTimeOffset At, IReadOnlyList<Comment> Comments) : LiveEvent(At);
public record FreeTalkTriggered(DateTimeOffset At) : LiveEvent(At);
public record ReplySpoken(DateTimeOffset At, string Text) : LiveEvent(At);
public record ReplySkipped(DateTimeOffset At, string Reason) : LiveEvent(At);   // フィルタ違反等
public record SessionStateChanged(DateTimeOffset At, SessionState State) : LiveEvent(At); // Starting/Running/Stopping/Stopped/Faulted
public record StreamNoteSaved(DateTimeOffset At, string Summary) : LiveEvent(At);
```

- `Live/Program.cs` は「引数パース → LiveSession 構築 → EventRaised を Console.WriteLine に接続」だけの
  薄い CLI になる(従来の表示・体験は維持)
- `LiveSessionOptions` は実行中に変更可能なパラメータを持つ:
  `CommentBatchSec` / `FreetalkAfterSec` / `FreetalkEnabled` / `SpeakerId` / `EmotionStyleIds` /
  `Muted`(合成はするが再生しない、ではなく**応答生成自体を一時停止**する Pause として実装)
- UI からの任意コメント注入のため `ManualCommentSource`(スレッドセーフな Enqueue を公開)を追加し、
  プラットフォームソースと合成する `CompositeCommentSource` を用意する。
  Studio では常に「選択したソース + ManualCommentSource」の合成で起動する
  (配信中にテストコメントを差し込める。console モードは Manual のみ)

## AppLauncher(外部アプリの起動・監視)

VOICEVOX / PuruPuruPNGTuber を UI のボタンで起動・停止し、状態を表示する。

PuruPuruPNGTuber は exe アプリではなく**ブラウザで動く Web アプリ**
(静的な index.html + app.js を同梱の `run_local_server.bat` = Python ローカルサーバで配信し、
既定 `http://127.0.0.1:8223/` をブラウザや OBS で開いて表示する)。
そのため Studio が起動するのはローカルサーバで、死活判定も VOICEVOX と同じ HTTP 方式になる。

| アプリ | 起動 | 死活判定 | 停止 |
|---|---|---|---|
| VOICEVOX | `VOICEVOX_EXE_PATH` を `Process.Start`(エンジン単体 `vv-engine/run.exe` 推奨。エディタ exe でも可) | `GET {VOICEVOX_URL}/version` をポーリング(2秒間隔、起動待ちタイムアウト60秒) | Studio が起動したプロセスのみ Kill |
| PuruPuruPNGTuber | `PURUPURU_PATH`(`run_local_server.bat` のパス)を `Process.Start`。画面は UI の「画面を開く」リンクからブラウザで開く | `GET {PURUPURU_URL}/`(既定 `http://127.0.0.1:8223`)をポーリング(2秒間隔、タイムアウト30秒)。応答は HTML なのでバージョンとしては表示しない | 同上(プロセスツリーごと Kill = bat 配下の python も止まる) |

設計原則:

- **すでに起動していたら起動しない**: VOICEVOX は `/version`、PuruPuru はローカルサーバの
  HTTP 応答があれば「起動済み(外部)」と検出。この場合 UI の停止ボタンは無効化する
  (**ユーザーが手で起動したアプリを Studio が殺さない**)
- 起動パスは環境変数(`VOICEVOX_EXE_PATH` / `PURUPURU_PATH`)または studio.json。未設定なら
  UI に「パス未設定」と表示してボタンを無効化する(起動失敗時はエラーメッセージをそのまま表示)
- 状態機械は `NotConfigured / Stopped / Starting / Running / RunningExternal / Faulted` の6状態。
  判定ロジックはプロセス操作を `IProcessRunner` インターフェースで注入してユニットテスト対象にする
  (`TwitchCommentSource.ParseLine` と同じ「純粋部分を切り出す」方針)
- 「まとめて起動」ボタン: VOICEVOX 起動 → `/version` 応答待ち → PuruPuru 起動 →
  (任意)Live セッション開始、を1クリックで行う

OBS の起動・操作は v1 ではやらない(将来 obs-websocket 対応とまとめて。e2e-test-architecture.md 参照)。

## 設定変更(UI での設定の扱い)

設定は3種類に分けて扱いを変える:

| 種類 | 例 | UI での扱い |
|---|---|---|
| 実行中に反映 | FreetalkAfterSec, CommentBatchSec, フリートークON/OFF, SpeakerId, 感情スタイル, 一時停止, 実況の間隔設定(captureIntervalSec / commentaryTimingMode / commentaryAfterSpeechSec) | 変更即時反映(Live は `LiveSession.UpdateOptions`、実況はループが待ち時間の計算ごとに studio.json を読み直す)+ studio.json に保存 |
| セッション再起動で反映 | コメントソース(console/twitch/youtube と接続先), 出力デバイス, LLMプロバイダ/モデル, PERSONA_DIR | 編集可。ただし「次回セッション開始時に反映」と明示。studio.json に保存 |
| シークレット | ANTHROPIC_API_KEY 等の各種APIキー | **編集・表示しない**。設定済み/未設定のバッジのみ(編集は Setup ツールへ誘導) |

- 保存先は `data/studio.json`(実行時に変化するファイルなのでリポジトリ管理外。`data/` の扱いは memory.json と同じ)
- 優先順位: **エンジンのデフォルト < persona.json < 環境変数 < studio.json(UI で明示的に変えた項目のみ)**。
  Studio から起動したセッションだけに適用し、CLI(`Live -- --console`)は従来どおり studio.json を読まない。
  studio.json には「UI で触った項目」だけを保存する(全設定のスナップショットにしない。
  env や persona を変えたのに古い値が勝ち続ける事故を防ぐ)
- 出力デバイスは `GET /api/devices` で一覧を返し、ドロップダウンで選択(Setup と同じ部分一致解決)

## HTTP API(契約)

```
GET  /                       → wwwroot/index.html
GET  /api/status             → { voicevox: {state, version?}, purupuru: {state},
                                 live: {state, source, persona, startedAt?},
                                 commentary: {state, window?, startedAt?} }
POST /api/apps/{voicevox|purupuru}/start
POST /api/apps/{voicevox|purupuru}/stop
POST /api/apps/start-all     → まとめて起動
POST /api/live/start         → body: { source: "manual"|"twitch"|"youtube", target?: "<channel|videoId>" }
POST /api/live/stop          → 配信メモ保存まで行って停止 (Ctrl+C 相当)
POST /api/live/comment       → body: { author: "テスト", text: "こんにちは" } (ManualCommentSource へ注入)
GET  /api/windows            → 可視ウィンドウのタイトル一覧 (ゲーム実況の対象選択用)
POST /api/commentary/start   → body: { window: "<タイトル片>", game?: "<知識名>" } (ウィンドウキャプチャ→Vision実況→発話。
                               game はペルソナの knowledge/<名前>.md を実況コンテキストに結合する任意指定)
POST /api/commentary/stop    → ゲーム実況の停止
GET  /api/settings           → 現在の実効設定 (シークレットは "set"/"unset" のみ)
GET  /api/session            → 操作ヘッダー名と起動ごとのトークン。変更要求に X-Studio-Token を付与
DELETE /api/settings/{name}  → 指定した設定の上書きを解除
GET  /api/overlay/config     → 選択中の表示先と SDK・モデル・PNG の準備状態
PUT  /api/settings           → 変更項目のみ受け取り studio.json 更新 + 反映可能なものは即時反映
GET  /api/devices            → 出力デバイス名の一覧
GET  /api/events             → SSE。LiveEvent と AppLauncher の状態変化を JSON で流す
                               (?replay=0 で接続直後のリプレイを行わない = 配信画面用)
GET  /api/observability     → 直近の配信・統合・実況セッションの見出しと観測値 (遅延・沈黙・審査・失敗・破棄。evaluation.md)
                               /api/status にも observability.{live,unified,commentary} として要約を含める。視聴者情報・認証情報・パスは含めない
                               /api/status の live / commentary / unified には llmUsage (プロバイダ報告のトークン使用量の累計。
                               supported=false は「使用量を通知しないクライアント」で 0 ではない) も含める
GET  /overlay                → 配信画面 (OBS ブラウザソース用オーバーレイ)
GET  /api/overlay/config     → { avatarUrl, overlayUrl }。avatarUrl は PuruPuru の OBS モード URL
```

SSE のイベント形式(AI や他ツールからも読める素直な JSON):

```
event: reply
data: {"at":"2026-07-15T20:31:05+09:00","text":"[joy]こんばんは!"}

event: comments
data: {"at":"...","comments":[{"author":"viewer1","text":"初見です"}]}

event: commentary
data: {"at":"...","text":"[fun]敵が出てきたよ!"}

event: state
data: {"live":"Running","voicevox":"Running","purupuru":"RunningExternal","commentary":"Stopped"}
```

接続直後に直近のログ(メモリ上のリングバッファ、最大200件)をリプレイしてから追記配信する
(ページをリロードしてもログが消えない)。ログの永続化(ファイル書き出し)は v1 ではやらない。

## 画面構成(1ページ)

```
┌──────────────────────────────────────────────────────┐
│ ヘッダ: ペルソナ名 | 状態バッジ [VOICEVOX●] [PuruPuru●] [Live●] │
├──────────────────────────────┬───────────────────────┤
│ 会話ログ (タイムライン)        │ ▼ 起動パネル            │
│  20:31 viewer1: 初見です       │   [まとめて起動]         │
│  20:31 ぽとふ: [joy]こんばんは!│   VOICEVOX  [起動][停止] │
│  20:32 [skip] フィルタ違反     │   PuruPuru  [起動][停止] │
│  20:33 (フリートーク) …        │ ▼ 配信パネル            │
│                              │   ソース [manual|twitch|…]│
│  ────────────────            │   [配信開始] [配信停止]   │
│  コメント注入:                 │ ▼ 設定パネル             │
│  [author] [text    ] [送信]   │   フリートーク秒数 [45]   │
│                              │   話者ID [3] / 一時停止 □ │
└──────────────────────────────┴───────────────────────┘
```

- 会話ログは種別で色分け(コメント / 発話 / skip / フリートーク / 実況 / システム)。自動スクロール+一時停止
- 設定パネルの各項目に「即時反映」か「次回セッションから」かを明示する
- ダーク基調(配信中に画面の一部として映っても眩しくない)

## ゲーム実況パネル(CommentarySessionHost)

GameCommentary の `CommentaryLoop`(キャプチャ→Vision実況→フィルタ→発話)を Studio 内で
バックグラウンド実行する。CLI(`dotnet run --project GameCommentary`)と同じループ・同じ挙動
(CAPTURE_INTERVAL_SEC 間隔、game_system.md、実況履歴 4 件)。

実況の間隔は UI(設定パネルの「実況」グループ)から即時変更できる:

- `commentaryTimingMode`: `interval`(既定。キャプチャ開始から一定間隔 = CLI と同じ従来挙動)/
  `afterSpeech`(発話が終わってから一定秒数待って次のキャプチャへ)
- `captureIntervalSec`: interval 方式の間隔秒数(既定は CAPTURE_INTERVAL_SEC = 12)
- `commentaryAfterSpeechSec`: afterSpeech 方式の待ち秒数(Studio 固有。既定 5)
- 実況ループは待ち時間の計算ごとに studio.json を読み直すため、変更は次の待ちから反映される
  (待ち時間の計算は `CommentaryTiming.NextWaitSec` に純粋関数として分離しユニットテスト)
- 発話テキストは `CommentaryLoop` の `onSpeaking` コールバック経由で SSE `commentary` イベントに流す。
  **Studio 実行時はコンソールに書かない**(コンソールのテキスト選択 = QuickEdit で1クリックしただけで
  Console.WriteLine がブロックされ、実況ループごと凍結して発話が止まる不具合の対策。CLI は従来どおり表示)

- 対象ウィンドウは `GET /api/windows`(`WindowCapture.GetVisibleWindowTitles`)の一覧から
  ドロップダウンで選択。start 時に未発見なら可視ウィンドウ一覧付きの 400 を返す(CLI と同じ UX)
- 設定の解決は Live と同じ「デフォルト < persona.json < 環境変数 < studio.json」
- **Live セッションとの同時実行は 409 で相互排他**(両方が別々に発話してかぶるため)
- 実況文は SSE `commentary` イベント、[error] / [skip] は `log` イベントで会話ログに流す
  (`CommentaryLoop` に診断ログの出力先 `Action<string>` を注入できるようにした)
- キャプチャ方式は `CAPTURE_METHOD`(既定 `wgc` = Windows.Graphics.Capture)。
  管理者権限で動くゲームも撮れる(詳細は architecture.md「ゲーム実況のキャプチャ方式」)。
  studio.json / UI からの切替は未対応(切り替えたい場合は環境変数)
- この参照のため Studio の TFM は `net10.0-windows10.0.19041.0`
  (ウィンドウ探索が Win32 API 依存 + WGC が Windows 10 1903+ を要求するため)

## 配信画面 (Overlay / OBS ブラウザソース)

OBS に映す配信画面そのものを Studio が配信する。**OBS 側はブラウザソース1個 (1920x1080) で完成する**。

```
OBS ブラウザソース  http://127.0.0.1:5100/overlay   (1920x1080)
┌──────────────────────────────────────────────┐
│ ┌ iframe (全面・透過) ────────────────────┐ │
│ │ PuruPuruPNGTuber OBS モード                │ │ ← アバター (位置・大きさは PuruPuru 側で調整)
│ │ http://127.0.0.1:8223/?mode=obs&transparent=1│ │
│ └────────────────────────────────────────┘ │
│  [コメント一覧]                                 │ ← SSE comments
│                 [ 字 幕 ]                       │ ← SSE reply / commentary
└──────────────────────────────────────────────┘
```

- ファイルは `Studio/wwwroot/overlay.{html,css,js}`。素の HTML/CSS/JS(本体 UI と同じ方針)
- **1920x1080 のステージを組み、`--scale` でブラウザソースのサイズに合わせて縮小する**
  (ソースサイズが違ってもレイアウトが崩れない)。背景は完全透過
- アバターの埋め込み先は `GET /api/overlay/config` の `avatarUrl`(= `PURUPURU_URL` + `?mode=obs&transparent=1`)。
  PuruPuru の OBS モードは**自分ではマイクを触らず**、ローカルサーバの `/api/obs/events`(SSE)から
  口の開き(`voiceRaw`)と顔向きを受け取って描画する。この値を送っているのは PuruPuru の**操作画面**なので、
  **口パクさせるには PuruPuru の操作画面をブラウザで開いたままにしておく必要がある**
  (アバターの見た目・位置・スケールの調整も従来どおり操作画面で行い、「OBSへ反映」でスナップショットを publish する)
- 字幕は `reply` / `commentary` の SSE を受けて表示し、感情タグ(`[joy]` 等)を除去してから出す。
  表示時間は文字数から算出(4〜16秒)。コメントは `comments` の SSE を最大6件・45秒表示
- **SSE は `?replay=0` で購読する**。通常の UI と違い、配信画面では接続直後に過去ログが
  一気に流れてはいけないため(リロードや OBS のソース再作成のたびに古い発話が出るのを防ぐ)
- **配信に映る画面なのでエラーを一切表示しない**。Studio に繋がらなければアバター無しで動き、
  SSE が切れても EventSource の自動再接続に任せて黙って復帰する
- URL クエリで構成を変えられる: `avatar=0` / `comments=0` / `subtitle=0`(各レイヤを消す)、
  `side=left|right`(コメント位置)、`avatarUrl=<URL>`(埋め込み先の上書き)。
  例えば PuruPuru を OBS の別ソースとして置きたい場合は `?avatar=0` で字幕とコメントだけのオーバーレイになる
- 本体 UI の起動パネルから「プレビュー」「URLをコピー」で開ける

## 統合セッション(コメント + 画面。TODO.md 第3段階)

配信 (コメントのみ) と実況 (画面のみ) を同時に起動する代わりに、`UnifiedSessionHost` が `Live/Unified/UnifiedSession` を実行する。
コメントと画面は並行収集し、話題選択 (`TopicSelector`) → 生成 → 全文審査 → 合成・再生を 1 本のループで直列化するため音声は重ならない。
発話資源リース `unified` で配信・実況・別プロセスと排他する (409)。既存の配信パネル・実況パネルはそのまま使える。

```
POST /api/unified/start  → body: { source: "manual"|"twitch"|"youtube", target?, window?: "<タイトル片>" (空ならコメントのみ),
                                   game?: "<知識名>", avatar?: true|false (表情連携。既定 true) }
POST /api/unified/stop   → 配信メモ保存まで行って停止
POST /api/live/comment   → 統合セッション実行中はそちらへ注入
GET  /api/status         → unified: { state, source, window, avatar{state,adapter,detail,expression}, screenStatus,
                                     pendingComments, expiredComments, duplicateComments, droppedComments, turns, llmCalls, llmErrors }
```

SSE の追加イベント (統合セッションのみ):

| event | data | 用途 |
|---|---|---|
| `topic` | `{turnId, kind, eventIds, reason}` | 選んだ話題と理由 (Comments / Screen / FreeTalk) |
| `subtitle` | `{utteranceId, segment, text, emotion}` | **実際に再生を開始した文**。配信画面はこれで字幕を出す |
| `subtitle-end` | `{utteranceId, segment, outcome}` | completed / cancelled / failed。配信画面は字幕を消す |
| `turn` | `{turnId, kind, status, text, detail}` | spoken / partial / rejected / failed / timeout / empty |
| `avatar` | `{state, adapter, detail, expression}` | 表情連携の状態 |

統合セッションの `reply` / `commentary` には `synced: true` が付き、配信画面は字幕にしない (二重表示防止。会話ログには出る)。
アバターは `IAvatarAdapter` 経由で、PuruPuru には表情を切り替える API が無いため neutral 固定と表示する (`PuruPuruAvatarAdapter`)。
画像非対応のモデルは `LLM_VISION=0` で画面実況を止め、コメントのみで続行する。

## テスト方針

- `LiveSession` 抽出はリファクタリングなので、既存の Live.Tests を壊さないこと +
  イベント発火(コメント→ReplySpoken、フィルタ違反→ReplySkipped と履歴破棄)をフェイクの
  IChatClient / ICommentSource / 合成シンクで検証するテストを追加
- `AppLauncher` の状態遷移は `IProcessRunner` フェイクでユニットテスト
- studio.json のマージ(「UI で触った項目だけが env より優先」)をユニットテスト
- Web ハンドラは薄く保ち、E2E は StageCheck / Stage 2(e2e-test-architecture.md)に委ねる。
  Claude Code が `curl http://127.0.0.1:5100/api/status` と SSE を読めば配信状態を確認できるので、
  StageCheck の検証ワークフローからも利用できる

## 将来拡張(v1 ではやらない)

- **Studio から PuruPuru の口パクを直接駆動する**: PuruPuru のローカルサーバには
  `POST /api/obs/input`(`{targetX, targetY, angleX, angleY, voiceRaw, talking, timestamp}`、
  信頼判定は Host/Origin が 127.0.0.1 / localhost かのみ)がある。`AudioPlayer` に再生中の音量(RMS)を
  取り出すコールバックを足して Studio から voiceRaw を送れば、**マイク(VB-CABLE)も PuruPuru の
  操作画面の開きっぱなしも不要**になり、発話と口の同期も正確になる。感情タグを顔向きに反映することもできる
- obs-websocket 連携(シーン切替・配信開始/停止・`GetSourceScreenshot`)
- TwitterBot / BlogBot の状態表示と dry-run 実行ボタン(全モードの統合コンソール化。
  ~~GameCommentary~~ → ゲーム実況パネルとして実装済み)
- 配信ログのファイル永続化とセッション履歴の閲覧
- 会話履歴(LLM に渡す 12 ターン)の中身の可視化・手動編集
- 視聴者プロフィール(ロードマップ Phase 4)の閲覧 UI


### 第2段階の共通起動処理 (2026-12-08)

CLI / Studio は `ActivityRuntime` を通して schema v1 の soul.md (旧 character.md 互換) を開始時にロードする。
Studio は `StudioActivityRuntime` で personaDir / provider の明示値を先に選択し、その人格の設定へ UI の明示値を重ねる。
LLM のモデル未指定時は、選択した provider のモデルを使う。
`SessionDependencies` で LLM・コメントソース・音声・キャプチャを注入し、ホストの同時開始・二重停止・途中失敗・故障後再開始をテストする。
モード指示と人格ファイルの変更は次回開始から反映。Live の話者 ID と実況の待ち時間は即時反映し、実況の話者 ID は次回開始から反映する。

ブラウザの回帰確認は `dotnet build Studio/Medoz.Studio.csproj` の後、Playwright を一時ディレクトリなどに用意し、その node_modules を NODE_PATH に指定して `node Studio.Tests/browser-smoke.cjs` を実行する。
既定はインストール済み Chrome のヘッドレス実行。`STUDIO_SMOKE_BROWSER` で Playwright の channel を変更できる。
一時データ・キー未設定の子プロセスを使い、設定保存・操作保護・エラー復元・合成 SSE の overlay を検査し、JSON 結果と画面画像を一時ディレクトリに保存する。OBS と実音声の確認は含めない。
