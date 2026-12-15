using Medoz.AiTuber.Core;
using Medoz.MultiLLMClient;
using Medoz.TwitterBot;

// Twitter(X) 自律投稿ボット (Python版 twitter_bot.py 相当)
// キャラクター人格でツイートを生成し、ランダムな間隔で投稿する。
//
// 安全設計:
// - デフォルトは dry-run (実投稿せずコンソール表示のみ)。TWEET_DRY_RUN=0 で本番化
// - 直近ツイート履歴をコンテキストに渡して重複を回避
// - 140字・禁止ワード・完全重複を検証し、失敗したら再生成 (最大3回)、ダメなら投稿スキップ
// - 投稿時間帯 (9〜24時) と間隔 (180〜360分) を制限
//
// 実行:
//   dotnet run --project TwitterBot                 # 常駐してスケジュール投稿
//   dotnet run --project TwitterBot -- --once       # 1回だけ生成・投稿して終了 (動作確認用・時間帯チェックなし)
//   dotnet run --project TwitterBot -- --scheduled  # 時間帯 (9〜24時) 内なら1回投稿して終了 (systemd timer 用)
//   dotnet run --project TwitterBot -- --provider gemini
//   dotnet run --project TwitterBot -- --publish-status                        # 成否不明の投稿を一覧
//   dotnet run --project TwitterBot -- --resolve-publish <操作ID> succeeded    # X 上で確認した結果で確定
//
// 公開の状態管理: 投稿前に操作 ID を data/<slug>/publish-log.jsonl に記録し、成功・失敗・成否不明を追記する。
// 成否不明 (タイムアウト等) の操作があると、運用者が確定させるまで自動投稿しない (重複投稿の防止)。

// Exercise native SQLite from the published directory without loading credentials or user data.
if (args.Contains("--check-sqlite"))
{
    if (args.Length != 1) return 2;
    using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
    db.Open();
    using var check = db.CreateCommand();
    check.CommandText = "SELECT sqlite_version()";
    Console.WriteLine($"SQLite {check.ExecuteScalar()}");
    return 0;
}

string? topic = null;
int topicIndex = Array.IndexOf(args, "--topic");
if (topicIndex >= 0)
{
    if (topicIndex + 1 >= args.Length || string.IsNullOrWhiteSpace(args[topicIndex + 1]) || args[topicIndex + 1].StartsWith("--"))
    {
        Console.WriteLine("--topic には検索する話題を指定してください。");
        return 1;
    }
    topic = args[topicIndex + 1];
}
AppConfig config;
try { config = AppConfig.LoadFromEnvironment(); }
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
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
}

if (!new[] { "claude", "gemini", "openai" }.Contains(config.LlmProvider.ToLower()))
{
    Console.WriteLine($"未知の LLM プロバイダです: {config.LlmProvider} (claude / gemini / openai のいずれかを指定してください)");
    return 1;
}

// ペルソナパッケージ (人格・追加禁止ワード) をロードする。不足があればここで fail fast
ActivityRuntime runtime;
try
{
    runtime = ActivityRuntime.Load(config, "tweet_system.md");
}
catch (PersonaLoadException ex)
{
    Console.WriteLine(ex.Message);
    return 1;
}
config = runtime.Config;
var personaPackage = runtime.Package;
Console.WriteLine($"ペルソナ: {personaPackage.Manifest.Name} ({config.PersonaDir})");

var memory = runtime.CreateMemory();
var publishLog = new PublishLog(PublishLog.PathFor(config, personaPackage.Manifest.Slug));
if (PublishCli.Handle(args, publishLog, TweetPublishService.Kind, Console.Out, memory) is int publishCliExit)
{
    return publishCliExit;
}

if (string.IsNullOrEmpty(config.LlmApiKey))
{
    Console.WriteLine($"環境変数 {config.LlmApiKeyEnvName} が未設定です (LLM_PROVIDER={config.LlmProvider})");
    return 1;
}

IChatClient chatClient = runtime.CreateChatClient();
Console.WriteLine($"LLM: {config.LlmProvider} ({config.LlmModel})");

var persona = runtime.CreatePersona(chatClient);
var filter = runtime.CreateFilter();
var generator = new TweetGenerator(persona, filter, memory, topic: topic);
await using var memoryMaintenance = config.TweetDryRun ? null : new MemoryMaintenance(() => memory.Store);

ITweetPoster poster;
if (config.TweetDryRun)
{
    poster = new DryRunTweetPoster();
}
else
{
    if (string.IsNullOrWhiteSpace(config.XAccessToken))
    {
        Console.WriteLine("実投稿には投稿権限のある OAuth 2.0 ユーザートークン X_ACCESS_TOKEN が必要です。");
        return 1;
    }
    poster = XTweetPoster.FromConfig(config);
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // 即時終了せず、待機ループを抜ける
    cts.Cancel();
};

if (args.Contains("--once"))
{
    return await PostOnceAsync();
}

// systemd timer からの起動用: 時間帯内なら1回投稿、時間外なら何もせず正常終了
// (常駐ループの1イテレーションと同じ挙動。docs/twitterbot-linux-deployment.md 参照)
if (args.Contains("--scheduled"))
{
    if (TweetScheduler.InActiveHours(DateTime.Now, config.TweetActiveHourStart, config.TweetActiveHourEnd))
    {
        return await PostOnceAsync();
    }
    else
    {
        Console.WriteLine($"[{DateTime.Now:HH:mm}] 投稿時間外のためスキップ");
    }
    return 0;
}

Console.WriteLine("=== Twitter自律投稿ボット起動 (Ctrl+Cで終了) ===");
Console.WriteLine($"DRY RUN: {config.TweetDryRun} / 間隔: {config.TweetMinIntervalMin}〜{config.TweetMaxIntervalMin}分");

var random = new Random();
try
{
    while (!cts.Token.IsCancellationRequested)
    {
        if (TweetScheduler.InActiveHours(DateTime.Now, config.TweetActiveHourStart, config.TweetActiveHourEnd))
        {
            await PostOnceAsync();
        }
        else
        {
            Console.WriteLine($"[{DateTime.Now:HH:mm}] 投稿時間外のためスキップ");
        }

        int waitMin = TweetScheduler.NextIntervalMinutes(random, config.TweetMinIntervalMin, config.TweetMaxIntervalMin);
        Console.WriteLine($"次の投稿まで約{waitMin}分待機...");
        await Task.Delay(TimeSpan.FromMinutes(waitMin), cts.Token);
    }
}
catch (OperationCanceledException)
{
    // Ctrl+C による正常終了
}
Console.WriteLine("Twitter自律投稿ボット終了");
return 0;

// 1回だけ生成して投稿する (Python版 post_once 相当)。生成に3回失敗したらスキップ。
// 公開結果は publish-log.jsonl に記録し、確定成功のときだけ直近ツイートに記録する。
async Task<int> PostOnceAsync()
{
    var service = new TweetPublishService(generator, poster, memory, publishLog, config.TweetDryRun);
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
    deadline.CancelAfter(TimeSpan.FromMinutes(4));
    PublishOutcome? outcome;
    try { outcome = await service.PostOnceAsync(DateTime.Now, deadline.Token); }
    catch (OperationCanceledException) { Console.Error.WriteLine("生成を中止しました。"); return 1; }
    if (outcome is null)
    {
        Console.WriteLine("生成に3回失敗したため今回はスキップ");
        return 1;
    }
    Console.WriteLine($"[{outcome.Status}] {outcome.Message}{(outcome.OperationId is null ? "" : $" (操作ID: {outcome.OperationId})")}");
    return outcome.ExitCode;
}
