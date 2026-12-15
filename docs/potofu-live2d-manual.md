# ポトフ Live2D 表示・表情操作マニュアル

Studio に内蔵されたポトフ専用 Live2D ビューア（`potofu-live2d.html`）のセットアップ、ブラウザ操作パネルの使い方、OBS 配信連携、表情プリセットのカスタマイズ、およびトラブルシューティングをまとめた運用マニュアルです。

設計の背景・セキュリティ制約は [live2d-overlay-design.md](live2d-overlay-design.md)、Studio 全体の操作は [studio-usage.md](studio-usage.md) を参照してください。

---

## 1. できること

- **ブラウザ上でポトフを透過 Live2D 表示**（VTube Studio / PuruPuruPNGTuber 不要）
- **9種類の表情プリセット切り替え**（`.exp3.json` を自動読み込みし、スムーズ補間で遷移）
- **リアルタイム操作パネル**（20種類のパラメータスライダー、ウインク、口パクテスト、リセット）
- **自動モーション**（呼吸・体/頭の揺れ・髪揺れ・自動まばたき・マウス視線追従）
- **VOICEVOX 口パク連動**（Studio の SSE 音量イベント `audio-level` でリアルタイムに口を開閉）
- **OBS 透過ブラウザソース対応**（`?obs=1` を付けると操作パネル・トグルボタンを完全非表示）

---

## 2. 事前準備（初回のみ）

### 2-1. Live2D Cubism SDK for Web の配置

Live2D 公式の `CubismSdkForWeb-5-r.5`（または互換バージョン）の利用条件を確認のうえ公式サイトから入手・展開し、以下のいずれかで展開先を指定します（`Core/live2dcubismcore.min.js` は Git 管理外です）。

- **方法 A（推奨）**: `ai-tuber/data/live2d.json` を作成してパスを保存（`.gitignore` 対象）

```json
{
  "sdkDirectory": "C:\\path\\to\\CubismSdkForWeb-5-r.5"
}
```

- **方法 B**: 環境変数 `CUBISM_WEB_SDK_DIR` に展開先ディレクトリを設定（`data/live2d.json` より優先されます）

> 展開先直下に `Core/live2dcubismcore.min.js` が存在することを確認してください。

### 2-2. ポトフのペルソナ・Live2D モデルの配置

1. `ai-tuber` と同じ親ディレクトリに [Atoyr/ai-tuber-potofu](https://github.com/Atoyr/ai-tuber-potofu) をクローンします。
2. `ai-tuber-potofu/assets/live2d/` に以下のモデル一式が揃っていることを確認します。

```text
ai-tuber-potofu/assets/live2d/
├── potofu.model3.json         # モデル定義（FileReferences.Expressions に9表情を登録）
├── potofu.moc3                # Live2D モデル本体
├── potofu.cdi3.json           # パラメータ表示情報
├── potofu.2048/
│   └── texture_00.png         # 2048×2048 テクスチャアトラス（37パーツ）
└── expressions/
    ├── neutral.exp3.json      # 通常
    ├── happy.exp3.json        # 笑顔
    ├── shy.exp3.json          # 照れ
    ├── surprised.exp3.json    # 驚き
    ├── jitome.exp3.json       # ジト目
    ├── troubled.exp3.json     # 困り
    ├── angry.exp3.json        # 怒り
    ├── wink.exp3.json         # ウインク
    └── laugh.exp3.json        # 大笑い
```

3. Studio の設定画面でペルソナディレクトリに `../ai-tuber-potofu`（`potofu`）を選択します。

---

## 3. 起動と表示

1. **VOICEVOX Engine**（`http://127.0.0.1:50021`）を起動します（口パク確認・配信時）。
2. **AITuber Studio** を起動します。

```powershell
dotnet run --project Studio
```

3. ブラウザで以下の URL を開きます。

| 用途 | URL | 操作パネル | 視線追従（初期値） |
|---|---|---|---|
| 通常プレビュー・表情操作 | `http://127.0.0.1:5100/potofu-live2d.html` | 表示（右上のボタンで開閉可） | ON |
| OBS ブラウザソース用 | `http://127.0.0.1:5100/potofu-live2d.html?obs=1` | 非表示（完全透過） | OFF |

> Studio のポートを `STUDIO_PORT` で変更している場合は `5100` を該当ポートに読み替えてください。

---

## 4. ブラウザ操作パネルの使い方

`http://127.0.0.1:5100/potofu-live2d.html` を開くと、画面右側に操作パネルが表示されます。右上の **「操作パネルを隠す / 表示」** ボタンで折りたたむことができます。

### 4-1. 表情プリセット（9種）

ボタンをクリックすると、現在の表情から目標表情へ滑らかに遷移します。各ボタンと `.exp3.json` の対応は以下の通りです。

| ボタン名 | ファイル | 主な変化 |
|---|---|---|
| **通常** | `neutral.exp3.json` | 標準の目・眉・閉じた微笑み |
| **笑顔** | `happy.exp3.json` | 両目 `^ ^` 笑顔目＋ほほ染め＋開き笑顔 |
| **照れ** | `shy.exp3.json` | 濃い照れ＋困り眉＋視線を少し逸らす＋首傾げ |
| **驚き** | `surprised.exp3.json` | 眉を高く上げ＋大口 |
| **ジト目** | `jitome.exp3.json` | 半目上まぶた＋下げ眉＋困り口 |
| **困り** | `troubled.exp3.json` | ハの字眉（内側上げ）＋困り口＋首傾げ |
| **怒り** | `angry.exp3.json` | 吊り眉（内側下げ・位置下げ）＋照れ＋困り口 |
| **ウインク** | `wink.exp3.json` | 片目 `^` ウインク＋ほほ染め＋首傾げ |
| **大笑い** | `laugh.exp3.json` | 両目 `^ ^` 笑顔目＋濃い照れ＋大口 |

### 4-2. アクション・自動動作

- **ウインク**: 右目を一時的に `^` 笑顔目でウインクして戻します（約 0.6 秒）。
- **口パクテスト**: VOICEVOX 未再生時でも約 2.6 秒間テスト口パク波形を再生します。
- **リセット**: すべてのパラメータを初期値（`通常`）に戻します。
- **アイドル動作（呼吸・揺れ）**: 呼吸・体傾き・顔傾き・前髪/横髪/後髪の自然な揺れを ON/OFF します。
- **自動まばたき**: 約 2.6〜5.4 秒間隔の自動まばたきを ON/OFF します（笑顔目 `> 0.5` の間は自動的にスキップされます）。
- **マウス視線追従**: ブラウザ内のカーソル位置に合わせて瞳（`ParamEyeBallX/Y`）と顔の傾き（`ParamAngleZ`）が追従します。

### 4-3. パラメータスライダー（20本）

スライダーを動かすとリアルタイムに値へ反映され、プリセットの組み合わせ微調整ができます。

| グループ | スライダー | Live2D パラメータ ID | 範囲 |
|---|---|---|---|
| **目・視線** | 左目 開閉 / 右目 開閉 | `ParamEyeLOpen` / `ParamEyeROpen` | `0.00` 〜 `1.00` |
| | 視線 左右 / 視線 上下 | `ParamEyeBallX` / `ParamEyeBallY` | `-1.00` 〜 `+1.00` |
| | 左目 笑顔 / 右目 笑顔 | `ParamEyeLSmile` / `ParamEyeRSmile` | `0.00` 〜 `1.00` |
| | ジト目 | `ParamEyeJitome` | `0.00` 〜 `1.00` |
| **眉・照れ・口** | 左眉 上下 / 右眉 上下 | `ParamBrowLY` / `ParamBrowRY` | `-1.00` 〜 `+1.00` |
| | 左眉 角度 / 右眉 角度 | `ParamBrowLAngle` / `ParamBrowRAngle` | `-1.00`（怒り）〜 `+1.00`（困り） |
| | 照れ | `ParamCheek` | `0.00` 〜 `1.00` |
| | 口 開閉 | `ParamMouthOpenY` | `0.00` 〜 `1.00` |
| | 口 変形 | `ParamMouthForm` | `-1.00`（困り口）〜 `0.00`（通常）〜 `+1.00`（大口） |
| **顔・体・髪** | 顔 傾き / 体 傾き | `ParamAngleZ` / `ParamBodyAngleZ` | `-30`〜`+30` / `-10`〜`+10` |
| | 呼吸 | `ParamBreath` | `0.00` 〜 `1.00` |
| | 前髪揺れ / 横髪揺れ / 後髪揺れ | `ParamHairFront` / `ParamHairSide` / `ParamHairBack` | `-1.00` 〜 `+1.00` |

> `ParamMouthOpenY` はスライダー値・VOICEVOX 音量（SSE）・口パクテストの最大値が反映されます。

---

## 5. OBS Studio への組み込み

1. OBS のシーンに **「ブラウザ」** ソースを追加します。
2. 以下の設定を入力します。
   - **URL**: `http://127.0.0.1:5100/potofu-live2d.html?obs=1`
   - **幅**: `512`（高解像度表示したい場合は `1024` など縦横比 2:3 推奨）
   - **高さ**: `768`（同 `1536`）
   - **カスタム CSS**: 空欄のまま（背景は標準で完全透過です）
   - **OBS 経由で音声を制御する**: チェック不要（ブラウザソース自体は音声を再生しません）
3. VOICEVOX の出力先デバイスを OBS の音声ミキサー（デスクトップ音声またはアプリケーション音声キャプチャ）で取り込みます。
4. Studio（`http://127.0.0.1:5100`）からテストコメントを送信し、OBS 上でポトフの透過表示・口パク・音声が正しく同期することを確認します。

---

## 6. 表情プリセットを追加・調整したいとき

1. `ai-tuber-potofu/assets/live2d/expressions/` に新しい `.exp3.json` ファイルを追加します。

```json
{
  "Type": "Live2D Expression",
  "FadeInTime": 0.25,
  "FadeOutTime": 0.25,
  "Parameters": [
    { "Id": "ParamEyeJitome", "Value": 1.0, "Blend": "Overwrite" },
    { "Id": "ParamCheek", "Value": 0.6, "Blend": "Overwrite" }
  ]
}
```

2. `ai-tuber-potofu/assets/live2d/potofu.model3.json` の `FileReferences.Expressions` にエントリを追加します。

```json
{
  "Name": "my_expr",
  "File": "expressions/my_expr.exp3.json"
}
```

3. ブラウザを再読み込みすると、Studio の `/api/live2d/model/` がホワイトリストを自動更新し、操作パネルに新しい表情ボタンが表示されます。
   - 日本語ラベルを付けたい場合は [Studio/Live2DWeb/src/main.js](../Studio/Live2DWeb/src/main.js) の `EXPR_LABELS` に追記し、`Studio/Live2DWeb` で `npm run build` を実行してください。

> 口レイヤー（通常閉じ・困り口・開き口・大口）は不透明度クロスフェードで切り替えるため、`ParamMouthOpenY` は `0.0` / `1.0`、`ParamMouthForm` は `-1.0` / `0.0` / `1.0` の境界値を指定すると二重表示にならず最もくっきり描画されます。

---

## 7. 開発者向け情報

### 7-1. フロントエンドの再ビルド

`Studio/Live2DWeb/src/main.js` を編集した場合は esbuild でバンドルを再生成します。

```powershell
cd Studio\Live2DWeb
npm ci          # 初回のみ
npm run build   # ../wwwroot/potofu-live2d-runtime.js を生成
```

### 7-2. 自動テスト

```powershell
dotnet test Studio.Tests\Medoz.Studio.Tests.csproj
dotnet test Voicevox.Tests\Medoz.Voicevox.Tests.csproj
node --test Studio.Tests\potofu-live2d-mouth.test.mjs
```

### 7-3. ブラウザコンソールからのデバッグ API

`potofu-live2d.html` 読み込み完了後、`window.__potofuControl` でスクリプト操作・検証が可能です。

- `window.__potofuControl.applyExpression('happy')` — 表情プリセット適用
- `window.__potofuControl.setParam('ParamCheek', 1.0)` — 任意パラメータ即時設定
- `window.__potofuControl.setState('mouseTrack', false)` — 自動動作フラグ（`idle` / `blink` / `mouseTrack`）切替
- `window.__potofuControl.resetAll()` — 全パラメータを初期値へ戻す
- `window.__potofuControl.listExpressions()` / `listParams()` — 読み込み済み表情・パラメータ一覧

---

## 8. トラブルシューティング

| 症状 | 原因と対処 |
|---|---|
| **「ポトフのLive2Dモデルが見つかりません。」と表示される** | Studio のペルソナ設定が `potofu` になっているか、`ai-tuber-potofu/assets/live2d/potofu.model3.json` が存在するか確認してください。 |
| **「モデルファイルを読み込めません。」または Core 読み込みエラー** | `data/live2d.json` の `sdkDirectory`（または環境変数 `CUBISM_WEB_SDK_DIR`）配下に `Core/live2dcubismcore.min.js` があるか確認してください。 |
| **表情ボタンが3種類しか表示されない** | `potofu.model3.json` の `FileReferences.Expressions` が未設定か、参照先の `expressions/*.exp3.json` が不足しています。配置を確認のうえブラウザをスーパーリロード（`Ctrl+Shift+R`）してください。 |
| **VOICEVOX が喋っているのに口が動かない** | Studio 経由で発話しているか確認してください（Studio の音声再生から `audio-level` SSE が配信されます）。まず操作パネルの「口パクテスト」ボタンでモデル側の口開閉が動くか切り分けできます。 |
| **OBS 上に操作パネルが映ってしまう** | ブラウザソースの URL 末尾に `?obs=1` が付いているか確認してください（`http://127.0.0.1:5100/potofu-live2d.html?obs=1`）。 |
| **モデルを更新したのにブラウザの表示が古い** | ブラウザ側キャッシュの影響です。`Ctrl+Shift+R`（OBS はブラウザソースの「現在のページのキャッシュを更新」）を実行してください。 |
