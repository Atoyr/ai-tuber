using System.Diagnostics;
using Medoz.AiTuber.Core;

namespace Medoz.BlogBot.Tests;

/// <summary>
/// push 前の失敗・中止で残ったローカルの記事コミット/ファイルが、次回の公開で黙って push されないこと。
/// ローカルの一時リポジトリ (bare remote) とローカルフックだけを使う (外部へは送らない)。
/// </summary>
public class GitBlogPublisherSafetyTests : IDisposable
{
    private readonly string _dir;
    private readonly string _remote;
    private readonly string _work;

    private static BlogPost Post(string slug) => new("テスト記事", slug, "説明", "diary",
        Array.Empty<string>(), new string('あ', 300), new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.FromHours(9)));

    public GitBlogPublisherSafetyTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "blogbot-safety-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _remote = Path.Combine(_dir, "remote.git");
        _work = Path.Combine(_dir, "work");
        Git(_dir, "init", "-q", "--bare", _remote);
        Git(_dir, "clone", "-q", _remote, _work);
        Git(_work, "config", "user.name", "test");
        Git(_work, "config", "user.email", "test@example.invalid");
        Git(_work, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_work, "README.md"), "init");
        Git(_work, "add", "README.md");
        Git(_work, "commit", "-q", "-m", "init");
        Git(_work, "push", "-q", "origin", "HEAD");
        Git(_work, "branch", "-q", "--set-upstream-to", "origin/" + Git(_work, "rev-parse", "--abbrev-ref", "HEAD").Trim());
    }

    public void Dispose()
    {
        if (!Directory.Exists(_dir))
        {
            return;
        }
        foreach (string file in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task コミット失敗はローカルを元に戻して公開されていない確定になり_次回は今回の記事だけ公開される()
    {
        string head = Head();
        WriteHook("pre-commit", "exit 1");

        await Assert.ThrowsAsync<PublishRejectedException>(() => new GitBlogPublisher(_work).PublishAsync(Post("first-post")));

        Assert.Equal(head, Head());
        Assert.Equal("", Git(_work, "status", "--porcelain", "--untracked-files=all").Trim());
        Assert.Empty(RemotePosts());

        File.Delete(Path.Combine(_work, ".git", "hooks", "pre-commit"));
        await new GitBlogPublisher(_work).PublishAsync(Post("second-post"));

        Assert.Equal(new[] { "content/posts/2026-12-08-second-post.md" }, RemotePosts());
    }

    [Fact]
    public async Task コミット後の中止はコミットを取り消して公開されていない確定になり_次回に混ざらない()
    {
        string head = Head();
        string marker = Path.Combine(_dir, "hook-started");
        WriteHook("post-commit", $"touch '{ShPath(marker)}'\nsleep 30");
        using var cts = new CancellationTokenSource();
        var publish = new GitBlogPublisher(_work).PublishAsync(Post("cancelled-post"), cts.Token);
        await WaitForAsync(() => File.Exists(marker) || publish.IsCompleted);
        Assert.NotEqual(head, Head()); // 記事コミットは作られている (中止前)
        cts.Cancel();

        var ex = await Assert.ThrowsAsync<PublishRejectedException>(() => publish);

        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
        Assert.Equal(head, Head());
        Assert.Equal("0", Git(_work, "rev-list", "--count", "@{upstream}..HEAD").Trim());
        Assert.False(File.Exists(Path.Combine(_work, "content", "posts", "2026-12-08-cancelled-post.md")));
        Assert.Empty(RemotePosts());

        File.Delete(Path.Combine(_work, ".git", "hooks", "post-commit"));
        await new GitBlogPublisher(_work).PublishAsync(Post("next-post"));
        Assert.Equal(new[] { "content/posts/2026-12-08-next-post.md" }, RemotePosts());
    }

    [Fact]
    public async Task 元に戻せないときは成否不明として伝わり_他人のファイルは残す()
    {
        string marker = Path.Combine(_dir, "hook-started");
        string stray = Path.Combine(_work, "content", "posts", "operator-draft.md");
        WriteHook("post-commit", $"echo draft > '{ShPath(stray)}'\ntouch '{ShPath(marker)}'\nsleep 30");
        using var cts = new CancellationTokenSource();
        var publish = new GitBlogPublisher(_work).PublishAsync(Post("cancelled-post"), cts.Token);
        await WaitForAsync(() => File.Exists(marker) || publish.IsCompleted);
        cts.Cancel();

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => publish);

        Assert.IsNotType<PublishRejectedException>(ex); // 次回の公開を止める (公開ログが未解決のまま残る)
        Assert.True(File.Exists(stray));
        Assert.Empty(RemotePosts());
    }

    [Fact]
    public async Task 未pushのコミットやステージ済みの変更があれば何も送らずに拒否し_それらを残す()
    {
        Directory.CreateDirectory(Path.Combine(_work, "content", "posts"));
        File.WriteAllText(Path.Combine(_work, "content", "posts", "leftover.md"), "old");
        Git(_work, "add", "content/posts/leftover.md");
        Git(_work, "commit", "-q", "-m", "leftover from an earlier attempt");
        string head = Head();

        var ahead = await Assert.ThrowsAsync<PublishRejectedException>(() => new GitBlogPublisher(_work).PublishAsync(Post("new-post")));
        Assert.Contains("未 push", ahead.Message);
        Assert.Equal(head, Head());
        Assert.Empty(RemotePosts());

        Git(_work, "reset", "-q", "--soft", "HEAD~1"); // コミットを外し、ステージだけ残す
        await Assert.ThrowsAsync<PublishRejectedException>(() => new GitBlogPublisher(_work).PublishAsync(Post("new-post")));
        Assert.Contains("content/posts/leftover.md", Git(_work, "diff", "--cached", "--name-only"));
        Assert.False(File.Exists(Path.Combine(_work, "content", "posts", "2026-12-08-new-post.md")));
        Assert.Empty(RemotePosts());
    }

    [Fact]
    public async Task 公開ログと組み合わせても_失敗の記事は後で公開されない()
    {
        var log = new PublishLog(Path.Combine(_dir, "publish-log.jsonl"));
        var coordinator = new PublishCoordinator(log, "blog");
        WriteHook("pre-commit", "exit 1");

        var failed = await coordinator.PublishAsync("first", dryRun: false, c => new GitBlogPublisher(_work).PublishAsync(Post("first-post"), c));
        Assert.Equal(PublishStatus.Failed, failed.Status);

        File.Delete(Path.Combine(_work, ".git", "hooks", "pre-commit"));
        var ok = await coordinator.PublishAsync("second", dryRun: false, c => new GitBlogPublisher(_work).PublishAsync(Post("second-post"), c));
        Assert.Equal(PublishStatus.Succeeded, ok.Status);
        Assert.Equal(new[] { "content/posts/2026-12-08-second-post.md" }, RemotePosts());
    }

    private string Head() => Git(_work, "rev-parse", "HEAD").Trim();

    private string[] RemotePosts()
        => Git(_remote, "ls-tree", "-r", "--name-only", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.StartsWith("content/posts/", StringComparison.Ordinal)).ToArray();

    private void WriteHook(string name, string body)
        => File.WriteAllText(Path.Combine(_work, ".git", "hooks", name), "#!/bin/sh\n" + body + "\n");

    private static string ShPath(string path) => path.Replace('\\', '/');

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting for the git hook");
            await Task.Delay(50);
        }
    }

    private static string Git(string workingDir, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string a in args)
        {
            info.ArgumentList.Add(a);
        }
        using var p = Process.Start(info)!;
        var stderr = p.StandardError.ReadToEndAsync();
        string stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr.Result}");
        }
        return stdout;
    }
}
