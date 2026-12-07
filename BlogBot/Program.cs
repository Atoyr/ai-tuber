using Medoz.AiTuber.Core;
using Medoz.BlogBot;
using Medoz.MultiLLMClient;

// ブログ自律投稿ボット
// キャラクター人格でブログ記事 (markdown) を生成し、ai-tuber-blogs リポジトリの
// content/posts/ に commit & push する。main に push されると GitHub Actions が
// GitHub Pages へ自動公開する (設計: docs/blog-architecture.md)。
//
// 安全設計:
// - デフォルトは dry-run (push せず markdown をコンソール表示のみ)。BLOG_DRY_RUN=0 で本番化
// - タイトル40字・本文200〜2000字・禁止ワード・直近記事とのタイトル重複を検証し、
//   失敗したら再生成 (最大3回)、ダメなら投稿スキップ
//
// 実行 (1回生成して終了。定期実行はタスクスケジューラ等に任せる):
//   dotnet run --project BlogBot
//   dotnet run --project BlogBot -- --provider gemini
//   dotnet run --project BlogBot -- --publish-status                        # 成否不明の公開を一覧
//   dotnet run --project BlogBot -- --resolve-publish <操作ID> succeeded    # リモートで確認した結果で確定
//
// 公開の状態管理: push 前に操作 ID を data/<slug>/publish-log.jsonl に記録し、成功・失敗・成否不明を追記する。
// 成否不明 (push の中断等) の操作があると、運用者が確定させるまで自動公開しない (重複記事の防止)。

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
var config = AppConfig.LoadFromEnvironment();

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

if (string.IsNullOrEmpty(config.LlmApiKey))
{
    Console.WriteLine($"環境変数 {config.LlmApiKeyEnvName} が未設定です (LLM_PROVIDER={config.LlmProvider})");
    return 1;
}

// ペルソナパッケージ (人格・追加禁止ワード) をロードする。不足があればここで fail fast
ActivityRuntime runtime;
try
{
    runtime = ActivityRuntime.Load(config, "blog_system.md");
}
catch (PersonaLoadException ex)
{
    Console.WriteLine(ex.Message);
    return 1;
}
config = runtime.Config;
var personaPackage = runtime.Package;
Console.WriteLine($"ペルソナ: {personaPackage.Manifest.Name} ({config.PersonaDir})");

IChatClient chatClient = runtime.CreateChatClient();
Console.WriteLine($"LLM: {config.LlmProvider} ({config.LlmModel})");

var persona = runtime.CreatePersona(chatClient);
var filter = runtime.CreateFilter();
var memory = runtime.CreateMemory();
await using var memoryMaintenance = new MemoryMaintenance(() => memory.Store);
var generator = new BlogGenerator(persona, filter, memory, topic: topic);
var publishLog = new PublishLog(PublishLog.PathFor(config, personaPackage.Manifest.Slug));
const string publishKind = "blog";
if (PublishCli.Handle(args, publishLog, publishKind, Console.Out) is int publishCliExit)
{
    return publishCliExit;
}
if (!config.BlogDryRun && publishLog.Unresolved(publishKind).Count > 0)
{
    Console.WriteLine("成否不明の公開操作があるため中止しました (自動再送しません)。--publish-status で確認し、--resolve-publish で確定してください。");
    return 1;
}

IBlogPublisher publisher;
if (config.BlogDryRun)
{
    publisher = new DryRunBlogPublisher();
    Console.WriteLine("DRY RUN: 実 push しません (BLOG_DRY_RUN=0 で本番化)");
}
else
{
    publisher = new GitBlogPublisher(config.BlogRepoPath);
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

BlogPost? post = await generator.GenerateAsync(DateTimeOffset.Now, cts.Token);
if (post is null)
{
    Console.WriteLine("生成に3回失敗したため今回はスキップ");
    return 1;
}

var coordinator = new PublishCoordinator(publishLog, publishKind);
PublishOutcome outcome = await coordinator.PublishAsync(
    BlogMessages.BuildMarkdown(post), config.BlogDryRun, ct => publisher.PublishAsync(post, ct), cts.Token);
Console.WriteLine($"[{outcome.Status}] {outcome.Message}{(outcome.OperationId is null ? "" : $" (操作ID: {outcome.OperationId})")}");
if (outcome.Status is PublishStatus.Succeeded or PublishStatus.DryRun)
{
    // 確定成功 (と従来どおり dry-run) のときだけ直近記事に記録する
    memory.AddPost(post.Title);
    return 0;
}
return 1;
