using System.Diagnostics;
using System.Text.Json;
using Medoz.AiTuber.Core;
using Medoz.GameCommentary;
using Medoz.Live;
using Medoz.Studio;
using Medoz.Studio.Apps;
using Medoz.Studio.Commentary;
using Medoz.Studio.Events;
using Medoz.Studio.LiveHosting;
using Medoz.Studio.Observability;
using Medoz.Studio.Security;
using Medoz.Studio.Sessions;
using Medoz.Studio.Settings;
using Medoz.Studio.Unified;
using Medoz.Voicevox;

// AITuber Studio (配信コントロールパネル / ローカル Web UI)。設計: docs/studio-architecture.md
// - http://127.0.0.1:5100 固定 (localhost のみ・LAN 非公開)。ポートは STUDIO_PORT で変更可
// - 操作保護: Host / Origin の許可リストと、状態変更要求の操作トークン (StudioRequestGuard)
// - 会話ログ閲覧 (SSE)・設定変更 (data/studio.json)・VOICEVOX / PuruPuruPNGTuber の起動・配信の開始/停止
// - 外部投稿はしない (発話・プロセス起動のみ)
//
// 実行:
//   dotnet run --project Studio            # ブラウザで http://127.0.0.1:5100 を開く
//   dotnet run --project Studio -- --open  # 既定ブラウザを自動で開く

int port = 5100;
if (Environment.GetEnvironmentVariable("STUDIO_PORT") is { Length: > 0 } portText &&
    (!int.TryParse(portText, out port) || port is < 1 or > 65535))
{
    Console.Error.WriteLine("STUDIO_PORT は 1〜65535 の整数で指定してください。");
    Environment.ExitCode = 1;
    return;
}
string listenUrl = $"http://127.0.0.1:{port}";

// wwwroot は出力ディレクトリへコピーされたものを使う (作業ディレクトリはリポジトリルート想定のため)
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});
builder.WebHost.UseUrls(listenUrl);
builder.Logging.SetMinimumLevel(LogLevel.Warning); // コンソールは会話ログ主体にする

// --- サービス構築 (ハンドラは薄く、ロジックはサービスクラスに置く) ---
var dataRoot = AppConfig.LoadFromEnvironment().DataDir;
var settingsStore = new StudioSettingsStore(Path.Combine(dataRoot, "studio.json"));
var broker = new EventBroker();
var guard = new StudioRequestGuard(port);
// 配信と実況の発話資源を1つの調停役で排他する (別プロセスとも data/locks/speech.lock で排他)
var coordinator = SessionCoordinator.WithSpeechLock(dataRoot);

bool localVision = args.Contains("--local-vision");
var audioDependencies = new SessionDependencies(broker.PublishLevel, speechEvent =>
{
    if (SseEventMapper.Map(speechEvent, synced: true) is { } sse) broker.Publish(sse);
})
{
    CreateLocalVisionClient = localVision
        ? () => Environment.GetEnvironmentVariable("LLAMA_API_KEY") is { Length: > 0 } key
            ? new LocalVisionClient(key)
            : throw new LiveSessionHostException(400, "ローカル画像AIの起動スクリプトから Studio を起動してください。")
        : null
};

// LiveEvent → SSE。SessionStateChanged は state イベントとして別経路で合成して流す
StudioStateNotifier? notifier = null;
LiveSessionHost? liveHostRef = null;
var liveHost = new LiveSessionHost(settingsStore, liveEvent =>
{
    bool synced = liveHostRef?.IsSyncedSpeech == true;
    var sseEvent = SseEventMapper.Map(liveEvent, synced);
    if (sseEvent is not null)
    {
        broker.Publish(sseEvent);
    }
    else if (liveEvent is SessionStateChanged)
    {
        notifier?.PublishIfChanged();
    }
}, coordinator, audioDependencies);
liveHostRef = liveHost;
// ゲーム実況イベント → SSE (字幕・表情は subtitle/subtitle-end、発話ログは synced commentary)
var commentaryHost = new CommentarySessionHost(settingsStore, commentaryEvent =>
{
    switch (commentaryEvent)
    {
        case CommentarySpoken spoken:
            broker.Publish(SseEventMapper.Commentary(spoken.At, spoken.Text, synced: true));
            break;
        case CommentaryLogMessage log:
            broker.Publish(SseEventMapper.Log(log.At, log.Level, log.Message));
            break;
        case CommentaryStateChanged:
            notifier?.PublishIfChanged();
            break;
    }
}, coordinator, audioDependencies);
// 統合セッション (コメント + 画面を単一の発話経路で話す)。字幕は実際の再生開始に合わせた subtitle イベント
var unifiedHost = new UnifiedSessionHost(settingsStore, unifiedEvent =>
{
    var sseEvent = SseEventMapper.Map(unifiedEvent, synced: true);
    if (sseEvent is not null)
    {
        broker.Publish(sseEvent);
    }
    else if (unifiedEvent is SessionStateChanged)
    {
        notifier?.PublishIfChanged();
    }
}, coordinator, audioDependencies);
var launcher = new AppLauncher(new ProcessRunner(), AppConfig.LoadFromEnvironment);
notifier = new StudioStateNotifier(broker, launcher, liveHost, commentaryHost, unifiedHost);

builder.Services.AddSingleton(settingsStore);
builder.Services.AddSingleton(coordinator);
builder.Services.AddSingleton<MemoryMaintenanceService>();
builder.Services.AddHostedService(services => services.GetRequiredService<MemoryMaintenanceService>());
builder.Services.AddSingleton(broker);
builder.Services.AddSingleton(liveHost);
builder.Services.AddSingleton(commentaryHost);
builder.Services.AddSingleton(unifiedHost);
builder.Services.AddSingleton(launcher);
builder.Services.AddSingleton(notifier);

var app = builder.Build();

// Host / Origin / 操作トークンの検証 (静的ファイルを含む全要求の前段)
app.Use((context, next) => guard.InvokeAsync(context, () => next(context)));

// Only the configured loopback avatar origin and Studio itself may be framed.
string? avatarOrigin = Uri.TryCreate(launcher.PurupuruUrl, UriKind.Absolute, out var avatarUri) &&
    avatarUri.Scheme is "http" or "https" && avatarUri.IsLoopback && avatarUri.UserInfo.Length == 0
    ? avatarUri.GetLeftPart(UriPartial.Authority) : null;
app.Use(async (context, next) =>
{
    context.Response.Headers.ContentSecurityPolicy =
        "default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'self'; " +
        "script-src 'self' 'wasm-unsafe-eval'; img-src 'self' data: blob:; worker-src 'self' blob:; " +
        $"frame-src 'self' {avatarOrigin};";
    await next(context);
});

static bool SafeAsset(string path, long maximum)
{
    if (!File.Exists(path) || new FileInfo(path).Length > maximum) return false;
    for (string? part = Path.GetFullPath(path); part is not null; part = Path.GetDirectoryName(part))
        if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;
    return true;
}

app.UseDefaultFiles();  // / → wwwroot/index.html
app.UseStaticFiles();
PersonaPackage CurrentPersona() => coordinator.ActiveRuntime?.Package ??
    PersonaPackage.Load(settingsStore.Current().PersonaDir ?? AppConfig.LoadFromEnvironment().PersonaDir, onWarning: _ => { });

string? ModelPath(PersonaPackage persona)
{
    string? relative = persona.Manifest.Avatar?.Live2DModel ??
        (persona.Manifest.Slug == "potofu" ? "assets/live2d/potofu.model3.json" : null);
    return relative is null ? null : Path.Combine(persona.DirectoryPath, relative);
}

string PngPath(PersonaPackage persona, string name) => Path.Combine(persona.DirectoryPath,
    persona.Manifest.Avatar?.PngPath(name) ?? Path.Combine("assets", "avatar", name));

IResult AvatarImage(string name)
{
    if (name is not ("base.png" or "eyes-closed-draft.png" or "mouth-open-reference.png")) return Results.NotFound();
    try
    {
        var path = PngPath(CurrentPersona(), name);
        return SafeAsset(path, 32 * 1024 * 1024) ? Results.File(path, "image/png") : Results.NotFound();
    }
    catch (Exception ex) when (ex is PersonaLoadException or IOException or UnauthorizedAccessException) { return Results.NotFound(); }
}
app.MapGet("/potofu/{name}", AvatarImage);
app.MapGet("/avatar/png/{name}", AvatarImage);
app.MapGet("/avatar/png", () => Results.File(Path.Combine(app.Environment.WebRootPath, "potofu.html"), "text/html; charset=utf-8"));
app.MapGet("/avatar/live2d", () => Results.File(Path.Combine(app.Environment.WebRootPath, "potofu-live2d.html"), "text/html; charset=utf-8"));

// Expose only files listed in the model manifest.
app.MapGet("/api/live2d/manifest", () =>
{
    try
    {
        var persona = CurrentPersona();
        string? path = ModelPath(persona);
        if (path is null || !File.Exists(path)) return Results.NotFound();
        var assets = Medoz.Studio.Live2D.Live2DAssets.Load(path);
        return Results.Json(new { model = "/api/live2d/model/" + Uri.EscapeDataString(assets.ManifestName),
            expressionMap = persona.Manifest.Avatar?.ExpressionMap?.ToDictionary(k => k.Key.ToLowerInvariant(), v => v.Value) });
    }
    catch (Exception e) when (e is PersonaLoadException or InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
    {
        return Results.Problem("Live2D model assets could not be loaded.", statusCode: 503);
    }
});
string? SdkPath()
{
    try
    {
        string? sdk = Environment.GetEnvironmentVariable("CUBISM_WEB_SDK_DIR");
        string sdkConfig = Path.Combine(dataRoot, "live2d.json");
        if (string.IsNullOrWhiteSpace(sdk) && File.Exists(sdkConfig))
        {
            if (!SafeAsset(sdkConfig, 65536)) return null;
            using var config = JsonDocument.Parse(File.ReadAllText(sdkConfig));
            if (config.RootElement.TryGetProperty("sdkDirectory", out var value) && value.ValueKind == JsonValueKind.String)
                sdk = value.GetString();
        }
        if (string.IsNullOrWhiteSpace(sdk)) return null;
        string path = Path.GetFullPath(Path.Combine(sdk, "Core", "live2dcubismcore.min.js"), dataRoot);
        if (!SafeAsset(path, 20 * 1024 * 1024)) return null;
        return path;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
    {
        return null;
    }
}
app.MapGet("/api/live2d/core.js", () => SdkPath() is { } path
    ? Results.File(path, "text/javascript; charset=utf-8") : Results.NotFound());
app.MapGet("/api/live2d/model/{**resource}", (string? resource) =>
{
    if (string.IsNullOrEmpty(resource)) return Results.NotFound();
    try
    {
        var persona = CurrentPersona();
        string? path = ModelPath(persona);
        if (path is null || !File.Exists(path)) return Results.NotFound();
        string? file = Medoz.Studio.Live2D.Live2DAssets.Load(path).Resolve(resource);
        if (file is null) return Results.NotFound();
        string type = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".json" => "application/json", ".png" => "image/png", ".wav" => "audio/wav",
            ".mp3" => "audio/mpeg", ".ogg" => "audio/ogg", _ => "application/octet-stream"
        };
        return Results.File(file, type);
    }
    catch (Exception e) when (e is PersonaLoadException or InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
    {
        return Results.NotFound();
    }
});
app.MapMemoryEndpoints();
var farm = new FarmGame();
farm.MapFarm(app, broker, coordinator, settingsStore, audioDependencies);

var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

// AppLauncher の操作を包む共通ハンドラ (成功: 200 + status、失敗: 400 + {"error": ...})
async Task<IResult> RunAppAction(Func<Task> action)
{
    try
    {
        await action();
        notifier?.PublishIfChanged();
        return Results.Json(await BuildStatusAsync(), jsonOptions);
    }
    catch (Exception ex)
    {
        notifier?.PublishIfChanged();
        broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "error", ex.Message));
        return Results.Json(new { error = ex.Message }, jsonOptions, statusCode: 400);
    }
}

// トークン使用量 (プロバイダが応答で報告した値の累計)。料金は運用者が LLM_PRICE_* で単価を設定したときだけ推定する。
// supported=false は「使用量を通知しないクライアント」で、0 トークンという意味ではない
static object? UsageJson(Medoz.MultiLLMClient.LlmUsageTotals? usage) => usage is null ? null : new
{
    supported = usage.Supported,
    responses = usage.Responses,
    responsesWithoutUsage = usage.ResponsesWithoutUsage,
    incompleteStreams = usage.IncompleteStreams,
    inputTokens = usage.InputTokens,
    outputTokens = usage.OutputTokens,
    cachedInputTokens = usage.CachedInputTokens,
    reasoningTokens = usage.ReasoningTokens,
    // null = 単価・上限が未設定。estimatedCost null = 単価なし (トークン上限のみ)。lowerBound = 実際はこれ以上の可能性
    budget = usage.Cost is not { } cost ? null : new
    {
        currency = cost.Currency,
        estimatedCost = cost.EstimatedCost,
        lowerBound = cost.LowerBound,
        unpricedResponses = cost.UnpricedResponses,
        costLimit = cost.CostLimit,
        tokenLimit = cost.TokenLimit,
        costLevel = cost.CostLevel.ToString(),
        tokenLevel = cost.TokenLevel.ToString(),
    },
};

// GET /api/status 用の合成ステータス
async Task<object> BuildStatusAsync()
{
    await launcher.RefreshAllAsync(CancellationToken.None);
    var vv = launcher.Voicevox.Current();
    var pp = launcher.Purupuru.Current();
    var live = liveHost.Status();
    var commentary = commentaryHost.Status();
    var unified = unifiedHost.Status();

    return new
    {
        voicevox = new { state = vv.State.ToString(), version = vv.Version },
        purupuru = new { state = pp.State.ToString(), url = launcher.PurupuruUrl },
        live = new
        {
            state = live.State,
            source = live.Source,
            persona = live.PersonaName,
            startedAt = live.StartedAt,
            // 停止中も次回の発話モードを表示する (低遅延モードは撤回不可の注意を UI に出す)
            speechMode = live.SpeechMode ?? (AppConfig.LoadFromEnvironment().LowLatencySpeech ? "lowLatency" : "safe"),
            droppedComments = live.DroppedComments,
            llmUsage = UsageJson(liveHost.LlmUsage),
        },
        commentary = new
        {
            state = commentary.State,
            localVision,
            window = commentary.Window,
            startedAt = commentary.StartedAt,
            llmUsage = UsageJson(commentaryHost.LlmUsage),
        },
        unified = new
        {
            state = unified.State,
            farm = unified.Farm,
            source = unified.Source,
            window = unified.Window,
            persona = unified.PersonaName,
            startedAt = unified.StartedAt,
            avatar = unified.Avatar is { } avatar
                ? new { state = avatar.State.ToString(), adapter = avatar.Adapter, detail = avatar.Detail, expression = avatar.Expression }
                : null,
            screenAvailable = unified.Stats?.ScreenAvailable,
            screenStatus = unified.Stats?.ScreenStatus,
            lastScreenAt = unified.Stats?.LastScreenAt,
            pendingComments = unified.Stats?.Topics.Pending ?? 0,
            expiredComments = unified.Stats?.Topics.Expired ?? 0,
            duplicateComments = unified.Stats?.Topics.Duplicates ?? 0,
            droppedComments = (unified.Stats?.DroppedComments ?? 0) + (unified.Stats?.Topics.Overflow ?? 0),
            staleScreens = unified.Stats?.Topics.StaleScreens ?? 0,
            turns = unified.Stats?.Turns ?? 0,
            llmCalls = unified.Stats?.LlmCalls ?? 0,
            llmErrors = unified.Stats?.LlmErrors,
            llmUsage = UsageJson(unifiedHost.LlmUsage),
        },
        // 運用状態の観測値 (遅延・沈黙・審査・失敗・破棄)。視聴者情報・本文・パス・認証情報は含めない
        observability = new
        {
            live = StudioObservation.Summary(liveHost.Observation),
            unified = StudioObservation.Summary(unifiedHost.Observation),
            commentary = StudioObservation.Summary(commentaryHost.Observation),
        },
        events = new { dropped = broker.DroppedCount, subscribers = broker.SubscriberCount },
        settings = new { loadError = settingsStore.LoadError, warnings = settingsStore.LoadWarnings },
    };
}

// --- 操作トークン (同一オリジンの画面だけが読める。Host / Origin 検証の後段) ---
app.MapGet("/api/session", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.Json(new { token = guard.Token, header = StudioRequestGuard.TokenHeader }, jsonOptions);
});

// --- ステータス ---
app.MapGet("/api/status", async () =>
{
    var status = await BuildStatusAsync();
    notifier?.PublishIfChanged();
    return Results.Json(status, jsonOptions);
});

// --- 観測値の詳細 (評価記録の下書きと同じ算出。発話本文はキャラクターの発話のみ・伏せ字済み) ---
app.MapGet("/api/observability", () =>
{
    object? Detail(Medoz.Live.Evaluation.SessionObservation? observation) => observation is null ? null : new
    {
        header = observation.Header,
        recordFile = observation.RecordPath is { } path ? Path.GetFileName(path) : null,
        recordError = observation.RecordError,
        metrics = observation.Metrics(),
    };
    return Results.Json(new { live = Detail(liveHost.Observation), unified = Detail(unifiedHost.Observation),
                               commentary = Detail(commentaryHost.Observation) }, jsonOptions);
});

// --- 外部アプリの起動・停止 ---
app.MapPost("/api/apps/{name}/start", (string name) =>
    name is "voicevox" or "purupuru"
        ? RunAppAction(() => launcher.Get(name).StartAsync(CancellationToken.None))
        : Task.FromResult(Results.Json(new { error = $"未知のアプリです: {name}" }, jsonOptions, statusCode: 404)));

app.MapPost("/api/apps/{name}/stop", (string name) =>
    name is "voicevox" or "purupuru"
        ? RunAppAction(() => launcher.Get(name).StopAsync())
        : Task.FromResult(Results.Json(new { error = $"未知のアプリです: {name}" }, jsonOptions, statusCode: 404)));

app.MapPost("/api/apps/start-all", () =>
    RunAppAction(() => launcher.StartAllAsync(CancellationToken.None)));

// --- 配信セッション ---
app.MapPost("/api/live/start", (LiveStartRequest request) =>
{
    if (string.IsNullOrWhiteSpace(request?.Source))
    {
        return Results.Json(new { error = "source (manual / twitch / youtube) を指定してください。" }, jsonOptions, statusCode: 400);
    }
    // 実況との排他は SessionCoordinator が原子的に判定する (同時開始でも片方だけが成功し、もう片方は 409)
    try
    {
        var status = liveHost.Start(request.Source, request.Target);
        notifier?.PublishIfChanged();
        broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "info", $"配信セッションを開始しました (source: {status.Source})"));
        return Results.Json(new { state = status.State, source = status.Source, startedAt = status.StartedAt }, jsonOptions);
    }
    catch (LiveSessionHostException ex)
    {
        broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "error", ex.Message));
        return Results.Json(new { error = ex.Message }, jsonOptions, statusCode: ex.StatusCode);
    }
});

app.MapPost("/api/live/stop", async () =>
{
    try
    {
        var status = await liveHost.StopAsync(); // 配信メモ保存まで待つ (Ctrl+C 相当)
        notifier?.PublishIfChanged();
        broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "info", "配信セッションを停止しました"));
        return Results.Json(new { state = status.State }, jsonOptions);
    }
    catch (LiveSessionHostException ex)
    {
        return Results.Json(new { error = ex.Message }, jsonOptions, statusCode: ex.StatusCode);
    }
});

app.MapPost("/api/live/comment", (CommentRequest request, bool? farmOnly) =>
{
    if (string.IsNullOrWhiteSpace(request?.Text))
    {
        return Results.Json(new { error = "text を指定してください。" }, jsonOptions, statusCode: 400);
    }
    // 入力上限 (超過は切り詰めず拒否して、UI に分かるようにする)
    if (request.Text.Length > CommentLimits.MaxMessageLength || (request.Author?.Length ?? 0) > CommentLimits.MaxAuthorLength)
    {
        return Results.Json(new { error = $"コメントは {CommentLimits.MaxMessageLength} 文字、名前は {CommentLimits.MaxAuthorLength} 文字までです。" },
                            jsonOptions, statusCode: 400);
    }
    try
    {
        string author = string.IsNullOrWhiteSpace(request.Author) ? "テスト" : request.Author;
        // 統合セッション実行中はそちらへ (配信セッションとは排他なので同時に両方は動かない)
        if (farmOnly == true || unifiedHost.IsRunning)
        {
            unifiedHost.InjectComment(author, request.Text, farmOnly == true);
        }
        else
        {
            liveHost.InjectComment(author, request.Text);
        }
        return Results.Json(new { ok = true }, jsonOptions);
    }
    catch (LiveSessionHostException ex)
    {
        return Results.Json(new { error = ex.Message }, jsonOptions, statusCode: ex.StatusCode);
    }
});

// --- ゲーム実況セッション (ウィンドウキャプチャ → Vision実況 → 発話) ---
app.MapGet("/api/windows", () =>
{
    try
    {
        return Results.Json(new { windows = WindowCapture.GetVisibleWindowTitles() }, jsonOptions);
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message, windows = Array.Empty<string>() }, jsonOptions, statusCode: 500);
    }
});

app.MapPost("/api/commentary/start", (CommentaryStartRequest request) =>
{
    // 配信セッションとの排他は SessionCoordinator が原子的に判定する (発話が重なるため)
    try
    {
        if (request?.LocalVision == true && !localVision)
            throw new LiveSessionHostException(409, "ローカル画像AIが有効ではありません。画面を更新してください。");
        var status = commentaryHost.Start(request?.Window, request?.Game);
        notifier?.PublishIfChanged();
        broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "info", $"ゲーム実況を開始しました (対象: {status.Window})"));
        return Results.Json(new { state = status.State, window = status.Window, startedAt = status.StartedAt }, jsonOptions);
    }
    catch (LiveSessionHostException ex)
    {
        broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "error", ex.Message));
        return Results.Json(new { error = ex.Message }, jsonOptions, statusCode: ex.StatusCode);
    }
});

app.MapPost("/api/commentary/stop", async () =>
{
    try
    {
        var status = await commentaryHost.StopAsync();
        notifier?.PublishIfChanged();
        broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "info", "ゲーム実況を停止しました"));
        return Results.Json(new { state = status.State }, jsonOptions);
    }
    catch (LiveSessionHostException ex)
    {
        return Results.Json(new { error = ex.Message }, jsonOptions, statusCode: ex.StatusCode);
    }
});

// --- 統合セッション (コメント + 画面。音声は1経路) ---
app.MapGet("/api/farm/ai", () =>
{
    var status = unifiedHost.Status();
    return new { status.Farm, status.State, status.Source, errors = status.Stats?.LlmErrors.Values.Sum() ?? 0 };
});

app.MapPost("/api/unified/start", async (UnifiedStartRequest request, CancellationToken ct) =>
{
    try
    {
        bool localFarm = request?.Farm == true;
        if (localFarm && !await FarmAiClient.ReadyAsync(ct))
            return Results.BadRequest(new { error = "ローカル AI が未接続です。起動手順を確認してください。" });
        var status = unifiedHost.Start(request?.Source, request?.Target, request?.Window, request?.Game,
                                       request?.Avatar ?? true, localFarm ? farm.Snapshot : null);
        notifier?.PublishIfChanged();
        broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "info",
            localFarm ? "牧場のローカル AI 実況を開始しました" :
            status.Window is null ? "統合セッションを開始しました (画面なし・コメントのみ)"
                                  : $"統合セッションを開始しました (画面: {status.Window})"));
        return Results.Json(new { state = status.State, source = status.Source, window = status.Window, startedAt = status.StartedAt }, jsonOptions);
    }
    catch (LiveSessionHostException ex)
    {
        broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "error", ex.Message));
        return Results.Json(new { error = ex.Message }, jsonOptions, statusCode: ex.StatusCode);
    }
});

app.MapPost("/api/unified/stop", async (bool? farmOnly) =>
{
    try
    {
        var status = await unifiedHost.StopAsync(farmOnly == true);
        notifier?.PublishIfChanged();
        broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "info", "統合セッションを停止しました"));
        return Results.Json(new { state = status.State }, jsonOptions);
    }
    catch (LiveSessionHostException ex)
    {
        return Results.Json(new { error = ex.Message }, jsonOptions, statusCode: ex.StatusCode);
    }
});

// --- 設定 ---
// AppConfig が参照するシークレット環境変数。値は絶対に返さない ("set"/"unset" のみ)
string[] secretEnvNames =
[
    "ANTHROPIC_API_KEY", "GEMINI_API_KEY", "OPENAI_API_KEY", "YOUTUBE_API_KEY",
    "X_ACCESS_TOKEN",
];

var settingsFields = typeof(StudioSettingsData).GetProperties()
    .Where(field => field.CanWrite).ToDictionary(field => JsonNamingPolicy.CamelCase.ConvertName(field.Name));

app.MapGet("/api/settings", () =>
{
    var effective = liveHost.EffectiveSettings();
    var saved = settingsStore.Current();
    string Origin(string field)
    {
        if (settingsFields[field].GetValue(saved) is not null) return "studio.json";
        var env = field switch
        {
            "speakerId" => "VOICEVOX_SPEAKER_ID", "personaDir" => "PERSONA_DIR",
            "outputDevice" => "VOICEVOX_OUTPUT_DEVICE", "llmProvider" => "LLM_PROVIDER",
            "llmModel" => effective.LlmProvider.ToUpperInvariant() + "_MODEL",
            "captureIntervalSec" => "CAPTURE_INTERVAL_SEC", _ => null,
        };
        if (env is not null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(env))) return env;
        return field == "speakerId" ? "persona.json" : "既定値";
    }
    var secrets = secretEnvNames.ToDictionary(
        name => name,
        name => Environment.GetEnvironmentVariable(name) is { Length: > 0 } ? "set" : "unset");

    return Results.Json(new
    {
        immediate = new
        {
            commentBatchSec = effective.CommentBatchSec,
            freetalkAfterSec = effective.FreetalkAfterSec,
            freetalkEnabled = effective.FreetalkEnabled,
            speakerId = effective.SpeakerId,
            paused = effective.Paused,
            captureIntervalSec = effective.CaptureIntervalSec,
            commentaryTimingMode = effective.CommentaryTimingMode,
            commentaryAfterSpeechSec = effective.CommentaryAfterSpeechSec,
        },
        nextSession = new
        {
            source = effective.Source,
            target = effective.Target,
            outputDevice = effective.OutputDevice,
            llmProvider = effective.LlmProvider,
            llmModel = effective.LlmModel,
            personaDir = effective.PersonaDir,
        },
        secrets,
        origins = settingsFields.Keys.ToDictionary(name => name, Origin),
    }, jsonOptions);
});

app.MapDelete("/api/settings/{name}", (string name) =>
{
    if (!settingsFields.TryGetValue(name, out var field)) return Results.BadRequest();
    try
    {
        settingsStore.Update(data => field.SetValue(data, null));
        var effective = coordinator.ActiveRuntime is { } active
            ? SettingsMerger.Merge(active.Config, settingsStore.Current()) : liveHost.EffectiveSettings();
        var patch = name switch
        {
            "speakerId" => new ImmediatePatch { SpeakerId = effective.SpeakerId },
            "paused" => new ImmediatePatch { Paused = effective.Paused },
            "freetalkEnabled" => new ImmediatePatch { FreetalkEnabled = effective.FreetalkEnabled },
            "freetalkAfterSec" => new ImmediatePatch { FreetalkAfterSec = effective.FreetalkAfterSec },
            "commentBatchSec" => new ImmediatePatch { CommentBatchSec = effective.CommentBatchSec },
            "captureIntervalSec" => new ImmediatePatch { CaptureIntervalSec = effective.CaptureIntervalSec },
            _ => null,
        };
        if (patch is not null) { liveHost.ApplyImmediate(patch); unifiedHost.ApplyImmediate(patch); }
        return Results.Ok(new { ok = true });
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    { return Results.Problem("設定を保存できません。", statusCode: 503); }
});

app.MapPut("/api/settings", (SettingsPatch patch) =>
{
    if (patch is null || (patch.Immediate is null && patch.NextSession is null))
    {
        return Results.Json(new { error = "変更する項目を immediate / nextSession のいずれかに指定してください。" }, jsonOptions, statusCode: 400);
    }
    var validationErrors = StudioSettingsValidator.Validate(patch);
    if (validationErrors.Count > 0)
    {
        // 1件でも不正なら何も保存しない
        return Results.Json(new { error = string.Join(" / ", validationErrors), errors = validationErrors }, jsonOptions, statusCode: 400);
    }

    // UI で触った項目だけを studio.json に保存する (null は未変更 = 保存しない)
    try
    {
        settingsStore.Update(data =>
        {
            if (patch.Immediate is { } im)
            {
                if (im.CommentBatchSec is double batch) { data.CommentBatchSec = batch; }
                if (im.FreetalkAfterSec is double freetalk) { data.FreetalkAfterSec = freetalk; }
                if (im.FreetalkEnabled is bool enabled) { data.FreetalkEnabled = enabled; }
                if (im.SpeakerId is int speakerId) { data.SpeakerId = speakerId; }
                if (im.Paused is bool paused) { data.Paused = paused; }
                // 実況の間隔設定。実行中の実況ループは待ち時間の計算ごとに studio.json を読み直すため
                // ApplyImmediate のような push は不要 (保存だけで次の待ちから反映される)
                if (im.CaptureIntervalSec is double captureInterval) { data.CaptureIntervalSec = captureInterval; }
                if (im.CommentaryTimingMode is not null) { data.CommentaryTimingMode = CommentaryTiming.Normalize(im.CommentaryTimingMode); }
                if (im.CommentaryAfterSpeechSec is double afterSpeech) { data.CommentaryAfterSpeechSec = afterSpeech; }
            }
            if (patch.NextSession is { } next)
            {
                if (next.Source is not null) { data.Source = next.Source; }
                if (next.Target is not null) { data.Target = next.Target; }
                if (next.OutputDevice is not null) { data.OutputDevice = next.OutputDevice; }
                if (next.LlmProvider is not null) { data.LlmProvider = next.LlmProvider; }
                if (next.LlmModel is not null) { data.LlmModel = next.LlmModel; }
                if (next.PersonaDir is not null) { data.PersonaDir = next.PersonaDir; }
            }
        });
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Json(new { error = $"studio.json を保存できませんでした: {ex.Message}" }, jsonOptions, statusCode: 500);
    }

    // 即時反映系は実行中セッションへも反映
    if (patch.Immediate is { } immediate)
    {
        liveHost.ApplyImmediate(immediate);
        unifiedHost.ApplyImmediate(immediate);
    }
    return Results.Json(new { ok = true }, jsonOptions);
});

// --- 出力デバイス一覧 ---
app.MapGet("/api/devices", () =>
{
    try
    {
        return Results.Json(new { devices = AudioPlayer.GetOutputDeviceNames() }, jsonOptions);
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message, devices = Array.Empty<string>() }, jsonOptions, statusCode: 500);
    }
});

// --- 配信画面 (OBS ブラウザソース用オーバーレイ) ---
// http://127.0.0.1:5100/overlay を OBS のブラウザソースに指定する。
// アバターは PuruPuruPNGTuber の OBS モード (mode=obs&transparent=1) を iframe で埋め込む。
app.MapGet("/overlay", () =>
    Results.File(Path.Combine(app.Environment.WebRootPath, "overlay.html"), "text/html; charset=utf-8"));

app.MapGet("/api/overlay/config", () =>
{
    // PuruPuru の OBS モード URL。control ページの「OBS用URL」と同じ形式にする
    string? avatarUrl = avatarOrigin is null ? null : $"{launcher.PurupuruUrl}/?mode=obs&transparent=1";
    bool sdkReady = SdkPath() is not null, modelReady = false, pngReady = false;
    string? mode = null;
    try
    {
        var persona = CurrentPersona();
        mode = persona.Manifest.Avatar?.Type;
        pngReady = SafeAsset(PngPath(persona, "base.png"), 32 * 1024 * 1024);
        if (ModelPath(persona) is { } path && File.Exists(path))
        {
            Medoz.Studio.Live2D.Live2DAssets.Load(path);
            modelReady = true;
        }
    }
    catch (Exception e) when (e is PersonaLoadException or InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
    { /* Missing optional assets must not interrupt the overlay. */ }
    string? selected = mode switch
    {
        "none" => null, "live2d" when sdkReady && modelReady => "/avatar/live2d?obs=1",
        "png" or "live2d" when pngReady => "/avatar/png?obs=1", _ => avatarUrl
    };
    return Results.Json(new { avatarUrl, selected, mode, sdkReady, modelReady, pngReady, overlayUrl = $"{listenUrl}/overlay" }, jsonOptions);
});

// --- SSE (直近200件リプレイ + 追記配信。?replay=0 でリプレイ無し) ---
app.MapGet("/api/events", async (HttpContext context) =>
{
    context.Response.Headers.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    context.Response.Headers.Connection = "keep-alive";

    // 配信画面は過去ログを画面に出したくないので replay=0 で接続する
    bool replay = context.Request.Query["replay"] != "0";

    async Task Connected()
    {
        await context.Response.WriteAsync(": connected\n\n", context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
    }
    try
    {
        await foreach (var sseEvent in broker.SubscribeAsync(context.RequestAborted, replay, Connected))
        {
            if (!replay && sseEvent.Name is not ("comments" or "subtitle" or "subtitle-end" or "reply" or "commentary" or "audio-level" or "farm"))
                continue;
            await context.Response.WriteAsync(sseEvent.ToWireFormat(), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }
    }
    catch (InvalidOperationException) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = 503;
        await context.Response.WriteAsJsonAsync(new { error = "SSE の同時接続数が上限に達しています。" });
    }
    catch (OperationCanceledException)
    {
        // クライアント切断で綺麗に外れる
    }
});

// --- 起動 ---
broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "info", $"Studio を起動しました: {listenUrl}"));
if (settingsStore.LoadError is { } settingsError)
{
    broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "error", settingsError + " (次の保存前に原本を .corrupt-* に退避します)"));
}
foreach (string warning in settingsStore.LoadWarnings)
{
    broker.Publish(SseEventMapper.Log(DateTimeOffset.Now, "warn", warning));
}
Console.WriteLine($"AITuber Studio: {listenUrl} (Ctrl+C で終了)");

if (args.Contains("--open"))
{
    // 既定ブラウザで開く (Windows)
    try
    {
        Process.Start(new ProcessStartInfo { FileName = listenUrl, UseShellExecute = true });
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ブラウザを開けませんでした: {ex.Message}");
    }
}

// 終了時は配信セッション (配信メモ保存まで) とゲーム実況を止める
try { await app.RunAsync(); }
finally
{
    await Task.WhenAll(liveHost.DisposeAsync().AsTask(), commentaryHost.DisposeAsync().AsTask(),
        unifiedHost.DisposeAsync().AsTask());
}

/// <summary>POST /api/live/start の body。</summary>
public sealed record LiveStartRequest(string? Source, string? Target);

/// <summary>POST /api/live/comment の body。</summary>
public sealed record CommentRequest(string? Author, string? Text);

/// <summary>POST /api/commentary/start の body。</summary>
/// <summary>Game はペルソナの knowledge/&lt;name&gt;.md を実況コンテキストに使う任意指定。</summary>
public sealed record CommentaryStartRequest(string? Window, string? Game, bool LocalVision = false);

/// <summary>POST /api/unified/start の body。Window が空ならコメントのみ。Avatar=false で表情連携を無効化。</summary>
public sealed record UnifiedStartRequest(string? Source, string? Target, string? Window, string? Game, bool? Avatar,
                                         bool Farm = false);
