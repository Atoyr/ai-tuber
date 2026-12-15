using Medoz.AiTuber.Core;
using Medoz.X;

try
{
    DotNetEnv.Env.NoClobber().Load();
    var config = AppConfig.LoadFromEnvironment();
    var package = PersonaPackage.Load(config.PersonaDir);
    config = config.ApplyPersona(package.Manifest);
    var memory = new SharedMemory(config.MemoryPathFor(package.Manifest.Slug), config.RecentTweetsKeep,
        package.Manifest.Slug, config.Memory, new ModerationFilter(config.BannedWords));
    var log = new PublishLog(PublishLog.PathFor(config, package.Manifest.Slug));
    if (PublishCli.Handle(args, log, "tweet", Console.Out, memory) is int exit) return exit;
    if (args.Length != 0) return 1;
    Console.WriteLine(config.TweetDryRun ? "プレビュー用の本文を入力してください。" : "X に実投稿する本文を入力してください。");
    var message = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(message) || !new ModerationFilter(config.BannedWords)
        .Check(message, ModerationPurpose.Tweet).Allowed)
    {
        Console.Error.WriteLine("本文が投稿条件を満たしていません。");
        return 1;
    }
    if (config.TweetDryRun)
    {
        Console.WriteLine($"[DRY RUN] {message}");
        return 0;
    }
    var id = Environment.GetEnvironmentVariable("X_CLIENT_ID");
    var secret = Environment.GetEnvironmentVariable("X_CLIENT_SECRET");
    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret))
    {
        Console.Error.WriteLine("対話認可には X_CLIENT_ID と X_CLIENT_SECRET が必要です。");
        return 1;
    }
    var context = memory.ForTopic(MemoryAudience.Tweet, readOnly: false);
    if (!context.HistoryAvailable || !context.RecallAvailable || context.History.RecentTweets.Contains(message)) return 1;
    if (log.Unresolved("tweet").Count != 0) return 3;
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    var client = new XClient(id, secret);
    await client.AuthzAsync(Console.WriteLine, deadline.Token);
    var outcome = await new PublishCoordinator(log, "tweet").PublishWithIdAsync(message, false, async token =>
    {
        var result = await client.PostTweetAsync(message, token);
        if (result.IsSuccess) return result.Content!.Id;
        if (result.StatusCode is >= 400 and < 500) throw new PublishRejectedException("投稿拒否");
        throw new InvalidOperationException("公開結果不明");
    }, deadline.Token, memory, message);
    Console.WriteLine($"{outcome.Message} {outcome.OperationId}");
    return outcome.ExitCode;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"処理を中止しました ({ex.GetType().Name})。本番では --publish-status を確認してください。");
    return 1;
}
