using Medoz.AiTuber.Core;
using Medoz.Live;
using Medoz.MultiLLMClient;
using Medoz.Voicevox;

// AITuber 配信本体 (Python版 live_aituber.py 相当)
// コメント取得 → LLM(人格)応答 → フィルタ → VOICEVOX → 仮想オーディオデバイス → PuruPuruPNGTuber口パク
//
// 実行 (ローカルテスト):
//   dotnet run --project Live -- --console
//   dotnet run --project Live -- --console --provider gemini
//   dotnet run --project Live -- --youtube <videoId|URL>           # YouTube Live のコメントを取得
//   dotnet run --project Live -- --twitch <channel|URL>            # Twitch チャットを取得 (APIキー不要)
//   dotnet run --project Live -- --list-devices                    # 出力デバイス一覧
//   dotnet run --project Live -- --console --device "VoiceMeeter"  # デバイス指定
//   dotnet run --project Live -- --console --select-device         # 起動時に対話で選ぶ
//   dotnet run --project Live -- --console --no-stream             # 旧経路 (一括生成) で発話する
//   dotnet run --project Live -- --console --low-latency           # 低遅延発話 (文ごとに即発話・撤回不可)
//   dotnet run --project Live -- --console --record                # 評価用の記録を data/<slug>/sessions/ に保存 (SESSION_RECORD=1 と同じ)
//
// 発話は既定で「応答全体を審査してから発話」(安全優先)。--low-latency / LIVE_LOW_LATENCY_SPEECH=1 で
// 文単位の即発話になるが、既に流れた音声は撤回できず、文をまたぐ違反は検出できない。

// --list-devices は他の設定検証より前に処理する (環境変数なしでも動くようにする)
if (args.Contains("--list-devices"))
{
    var deviceNames = AudioPlayer.GetOutputDeviceNames();
    Console.WriteLine("利用可能な出力デバイス:");
    for (int i = 0; i < deviceNames.Count; i++)
    {
        Console.WriteLine($"  {i + 1}. {deviceNames[i]}");
    }
    return 0;
}

bool consoleMode = args.Contains("--console");
bool selectDevice = args.Contains("--select-device");
bool noStream = args.Contains("--no-stream"); // 旧経路 (一括生成) に切り替える
string[] positional = args.Where(a => !a.StartsWith("--")).ToArray();

var config = AppConfig.LoadFromEnvironment();
if (noStream)
{
    config = config with { UseStreaming = false };
}
if (args.Contains("--low-latency"))
{
    config = config with { LowLatencySpeech = true };
}

// --provider <claude|gemini|openai> で環境変数 LLM_PROVIDER を上書きできる
int providerIndex = Array.IndexOf(args, "--provider");
if (providerIndex >= 0)
{
    if (providerIndex + 1 >= args.Length)
    {
        Console.WriteLine("--provider には claude / gemini / openai のいずれかを指定してください。");
        return 1;
    }
    config = config with { LlmProvider = args[providerIndex + 1] };
    positional = positional.Where(a => a != args[providerIndex + 1]).ToArray();
}

// --device <name> で VOICEVOX_OUTPUT_DEVICE を上書きできる (部分一致)
int deviceArgIndex = Array.IndexOf(args, "--device");
if (deviceArgIndex >= 0)
{
    if (deviceArgIndex + 1 >= args.Length)
    {
        Console.WriteLine("--device には出力デバイス名 (部分一致) を指定してください。");
        return 1;
    }
    config = config with { OutputDeviceName = args[deviceArgIndex + 1] };
    positional = positional.Where(a => a != args[deviceArgIndex + 1]).ToArray();
}

// --youtube <videoId|URL> で YouTube Live のコメントを取得する
string? youtubeVideoArg = null;
int youtubeArgIndex = Array.IndexOf(args, "--youtube");
if (youtubeArgIndex >= 0)
{
    if (youtubeArgIndex + 1 >= args.Length)
    {
        Console.WriteLine("--youtube には videoId または YouTube の URL を指定してください。");
        return 1;
    }
    youtubeVideoArg = args[youtubeArgIndex + 1];
    positional = positional.Where(a => a != youtubeVideoArg).ToArray();
}
bool youtubeMode = youtubeVideoArg is not null;

// --twitch <channel|URL> で Twitch チャットのコメントを取得する (匿名接続・APIキー不要)
string? twitchChannelArg = null;
int twitchArgIndex = Array.IndexOf(args, "--twitch");
if (twitchArgIndex >= 0)
{
    if (twitchArgIndex + 1 >= args.Length)
    {
        Console.WriteLine("--twitch にはチャンネル名または twitch.tv の URL を指定してください。");
        return 1;
    }
    twitchChannelArg = args[twitchArgIndex + 1];
    positional = positional.Where(a => a != twitchChannelArg).ToArray();
}
bool twitchMode = twitchChannelArg is not null;

if (!new[] { "claude", "gemini", "openai" }.Contains(config.LlmProvider.ToLower()))
{
    Console.WriteLine($"未知の LLM プロバイダです: {config.LlmProvider} (claude / gemini / openai のいずれかを指定してください)");
    return 1;
}

// videoId は --youtube の値 → 位置引数 → 環境変数 YT_VIDEO_ID の順で解決する
string videoId = youtubeVideoArg
    ?? (positional.Length > 0 ? positional[0] : config.YouTubeVideoId);

if (!consoleMode && !youtubeMode && !twitchMode && string.IsNullOrEmpty(videoId))
{
    Console.WriteLine("YT_VIDEO_ID が未設定です。--console でローカルテスト、--youtube <videoId|URL>、または --twitch <channel|URL> を指定してください。");
    return 1;
}
// videoId が環境変数から取れていれば --youtube 省略でも YouTube モードにする (Twitch/コンソール指定時は除く)
if (!consoleMode && !twitchMode && !string.IsNullOrEmpty(videoId))
{
    youtubeMode = true;
}
if (!consoleMode && !youtubeMode && !twitchMode)
{
    Console.WriteLine("--console でローカルテスト、--youtube <videoId|URL>、または --twitch <channel|URL> を指定してください。");
    return 1;
}
if (youtubeMode && string.IsNullOrEmpty(config.YouTubeApiKey))
{
    Console.WriteLine("環境変数 YOUTUBE_API_KEY が未設定です (YouTube Data API v3 のキーが必要です)。");
    return 1;
}

if (string.IsNullOrEmpty(config.LlmApiKey))
{
    Console.WriteLine($"環境変数 {config.LlmApiKeyEnvName} が未設定です (LLM_PROVIDER={config.LlmProvider})");
    return 1;
}

// ペルソナパッケージ (人格・声・追加禁止ワード) をロードする。不足があればここで fail fast
ActivityRuntime runtime;
try
{
    runtime = ActivityRuntime.Load(config, "live_system.md");
}
catch (PersonaLoadException ex)
{
    Console.WriteLine(ex.Message);
    return 1;
}
config = runtime.Config;
var personaPackage = runtime.Package;
Console.WriteLine($"ペルソナ: {personaPackage.Manifest.Name} ({config.PersonaDir})");

// キャラの表示名は persona.json の name (環境変数 CHARACTER_NAME で上書き可)
string displayName = Environment.GetEnvironmentVariable("CHARACTER_NAME") is { Length: > 0 } name ? name : personaPackage.Manifest.Name;

IChatClient chatClient = runtime.CreateChatClient();
// 運用者が設定した単価・上限 (LLM_PRICE_* / LLM_BUDGET_*) があれば推定料金と上限アラート (通知のみ。docs/llm-budget.md)
LlmBudgetSettings llmBudget;
try { llmBudget = LlmBudgetSettings.FromEnvironment(config.LlmProvider, config.LlmModel); }
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"LLM の単価・予算設定が不正です: {ex.Message}");
    return 1;
}
using var llmUsage = LlmUsageMeter.Attach(chatClient, llmBudget);
llmUsage.BudgetAlert += alert => Console.Error.WriteLine(alert.Describe());
Console.WriteLine($"LLM: {config.LlmProvider} ({config.LlmModel})");
var persona = runtime.CreatePersona(chatClient);
var filter = runtime.CreateFilter();
var memory = runtime.CreateMemory();
await using var memoryMaintenance = new MemoryMaintenance(() => memory.Store);
var voicevox = new VoicevoxClient(config.VoicevoxUrl);

string? resolvedDeviceName = ResolveOutputDevice(config.OutputDeviceName, selectDevice);
if (resolvedDeviceName is null)
{
    return 1;
}
// 音声出力は GameCommentary / Studio と同時に使わない (発話が重なるため)。プロセス間ロックで排他する
using var speechLock = SpeechResourceLock.TryAcquire(SpeechResourceLock.DefaultPath(config.DataDir), "Live CLI", out _);
if (speechLock is null)
{
    Console.WriteLine("別のプロセス (Studio / GameCommentary / 別の Live) が音声出力を使用中です。そちらを停止してから起動してください。");
    return 1;
}
using var audioPlayer = new AudioPlayer(resolvedDeviceName);
Console.WriteLine($"出力デバイス: {audioPlayer.DeviceName}");

// Phase H: 文単位ストリーミング + 2キューTTS + 感情タグ + コメント選択
Console.WriteLine(!config.UseStreaming ? "発話: 一括生成 (--no-stream)"
    : config.LowLatencySpeech ? "発話: 低遅延 (文単位で即発話。⚠ 流れた音声は撤回できません)"
    : "発話: 安全優先 (応答全体を審査してから文単位・2キューTTSで発話)");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // 即時終了せず、ループを抜けて配信メモを保存する
    cts.Cancel();
};

ICommentSource commentSource = twitchMode
    ? new TwitchCommentSource(twitchChannelArg!)
    : youtubeMode
        ? new YouTubeCommentSource(videoId, config.YouTubeApiKey)
        : new ConsoleCommentSource();

// 配信ループ本体は LiveSession に集約 (CLI と Studio で共用)。
// ここは「イベント → コンソール出力」の薄い CLI として従来の表示・体験を維持する。
var options = new LiveSessionOptions
{
    CommentBatchSec = config.CommentBatchSec,
    FreetalkAfterSec = config.FreetalkAfterSec,
    SpeakerId = config.SpeakerId,
    StyleSpeakerId = config.SpeakerId,
    AllowedEmotions = config.AllowedEmotions,
    EmotionStyleIds = config.EmotionStyleIds,
};
await using var session = new LiveSession(
    options, commentSource, persona, filter, memory, voicevox, audioPlayer,
    config.HistoryTurns, config.UseStreaming, config.LowLatencySpeech,
    speculativeTts: config.SpeculativeTts);

// 評価用の観測 (TODO.md 第5段階)。記録ファイルは --record / SESSION_RECORD=1 のときだけ保存する。
// 視聴者の名前・本文は記録しない。終了時に観測値の要約を表示し、Evaluate で評価記録の下書きを作れる
var observationHeader = Medoz.Live.Evaluation.SessionObservation.CreateHeader(
    "live", "cli", personaPackage, config, config.LlmModel,
    config.LowLatencySpeech ? "lowLatency" : "safe",
    twitchMode ? "twitch" : youtubeMode ? "youtube" : "console",
    new Dictionary<string, string>
    {
        ["commentBatchSec"] = config.CommentBatchSec.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["freetalkAfterSec"] = config.FreetalkAfterSec.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["historyTurns"] = config.HistoryTurns.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["streaming"] = config.UseStreaming ? "true" : "false",
    },
    "live_system.md");
bool record = args.Contains("--record") || Medoz.Live.Evaluation.SessionObservation.RecordingEnabledFromEnvironment();
using var observation = new Medoz.Live.Evaluation.SessionObservation(observationHeader,
    record ? Medoz.Live.Evaluation.SessionObservation.DefaultRecordPath(config.DataDir, observationHeader) : null);
if (observation.RecordError is { } recordError)
{
    Console.WriteLine($"[warn] 評価用の記録を開始できませんでした (配信は続行): {recordError}");
}
else if (observation.RecordPath is { } recordPath)
{
    Console.WriteLine($"評価用の記録: {recordPath} (視聴者の名前・本文は記録しません)");
}
session.EventRaised += observation.Observe;

session.EventRaised += liveEvent =>
{
    switch (liveEvent)
    {
        case SessionStateChanged { State: SessionState.Running }:
            Console.WriteLine("=== 配信ループ開始 (Ctrl+Cで終了) ===");
            break;
        case ReplySpoken spoken:
            Console.WriteLine($"{displayName}: {spoken.Text}");
            break;
        case ReplySkipped skipped:
            Console.WriteLine($"[skip] {skipped.Reason}");
            break;
        case StreamNoteSaved note:
            Console.WriteLine($"配信メモ候補を保存 (承認待ち): {note.Summary}");
            break;
        case SessionNotice notice:
            Console.WriteLine($"[{notice.Level}] {notice.Message}");
            break;
        case SessionStateChanged { State: SessionState.Stopped or SessionState.Faulted }:
            Console.WriteLine("配信ループ終了");
            break;
    }
};

await session.RunAsync(cts.Token);

Console.WriteLine(FormatLlmUsage(llmUsage.Snapshot()));

var observed = observation.Metrics();
Console.WriteLine($"観測値: 初回発話 {observed.FirstSpeechSec?.ToString("0.0") ?? "-"}秒 / 応答 (選択→発話終了) 中央 {observed.ResponseLatency.P50?.ToString("0.0") ?? "-"}秒" +
                  $" / 最長沈黙 {observed.LongestSilenceSec?.ToString("0.0") ?? "-"}秒 / 繰り返し候補 {observed.Repetitions.Count} / 審査不許可 {observed.ModerationRejects}" +
                  $" / 期限切れ {observed.Timeouts} / 失敗 {observed.Failures}");
if (observation.RecordPath is not null && observation.RecordError is null)
{
    Console.WriteLine($"評価記録の下書き: dotnet run --project Evaluate -- --report \"{observation.RecordPath}\"");
}

return 0;

// 出力デバイスを解決する。
// - forceSelect が true、または configuredFragment に一致するデバイスが無い場合、対話で選ばせる
// - null を返した場合は起動中止 (ユーザーが選ばなかった)
static string? ResolveOutputDevice(string configuredFragment, bool forceSelect)
{
    var names = AudioPlayer.GetOutputDeviceNames();
    if (names.Count == 0)
    {
        Console.WriteLine("利用可能な出力デバイスがありません。");
        return null;
    }

    bool found = names.Any(n => n.Contains(configuredFragment, StringComparison.OrdinalIgnoreCase));
    if (!forceSelect && found)
    {
        return configuredFragment;
    }

    if (!found)
    {
        Console.WriteLine($"'{configuredFragment}' を含む出力デバイスが見つかりません。デバイスを選択してください。");
    }
    else
    {
        Console.WriteLine("出力デバイスを選択してください。");
    }
    for (int i = 0; i < names.Count; i++)
    {
        Console.WriteLine($"  {i + 1}. {names[i]}");
    }
    Console.Write($"番号を入力 (Enter で '{configuredFragment}' を使用): ");
    string? choice = Console.ReadLine();

    if (string.IsNullOrWhiteSpace(choice))
    {
        if (found)
        {
            return configuredFragment;
        }
        Console.WriteLine("デバイスが選択されなかったため中止します。");
        return null;
    }

    if (!int.TryParse(choice, out int number) || number < 1 || number > names.Count)
    {
        Console.WriteLine($"無効な番号です: {choice}");
        return null;
    }
    return names[number - 1];
}

// トークン使用量の表示 (料金は運用者が単価を設定したときだけ推定)
static string FormatLlmUsage(LlmUsageTotals usage) => !usage.Supported
    ? "トークン使用量: 不明 (使用量を通知しないクライアント)"
    : $"トークン使用量 (プロバイダ報告値): 入力 {usage.InputTokens} (キャッシュ {usage.CachedInputTokens}) / 出力 {usage.OutputTokens}" +
      $" / 応答 {usage.Responses}件 (使用量なし {usage.ResponsesWithoutUsage}件 / 途中終了 {usage.IncompleteStreams}件)" +
      (usage.Cost is { } cost && cost.Describe() is { Length: > 0 } costText ? $" / {costText}" : "");
