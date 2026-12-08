using System.Diagnostics;
using Medoz.AiTuber.Core;

namespace Medoz.BlogBot.Tests;

/// <summary>
/// GitBlogPublisher の失敗分類: push 前の失敗は「公開されていない」確定 (PublishRejectedException)、
/// push の失敗は成否不明 (それ以外の例外) として伝わること。ローカルの一時リポジトリのみ使う (外部へは送らない)。
/// </summary>
public class GitBlogPublisherClassificationTests : IDisposable
{
    private readonly string _dir;
    private static readonly BlogPost Post = new("テスト記事", "test-post", "説明", "diary",
        Array.Empty<string>(), new string('あ', 300), new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.FromHours(9)));

    public GitBlogPublisherClassificationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "blogbot-git-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_dir))
        {
            return;
        }
        // .git 配下の読み取り専用属性を外してから消す
        foreach (string file in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task pullに失敗したらpushせず公開されていない確定として扱う()
    {
        string work = Path.Combine(_dir, "work");
        Git(_dir, "init", "-q", work); // upstream が無いので pull --ff-only が失敗する
        var publisher = new GitBlogPublisher(work);

        var ex = await Assert.ThrowsAsync<PublishRejectedException>(() => publisher.PublishAsync(Post));

        Assert.Contains("push 前", ex.Message);
    }

    [Fact]
    public async Task pushの失敗は成否不明として伝わる()
    {
        string remote = Path.Combine(_dir, "remote.git");
        string work = Path.Combine(_dir, "work");
        Git(_dir, "init", "-q", "--bare", remote);
        Git(_dir, "clone", "-q", remote, work);
        ConfigureIdentity(work);
        File.WriteAllText(Path.Combine(work, "README.md"), "init");
        Git(work, "add", "README.md");
        Git(work, "commit", "-q", "-m", "init");
        Git(work, "push", "-q", "origin", "HEAD");
        Git(work, "branch", "-q", "--set-upstream-to", "origin/" + Git(work, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        // リモートで push を拒否するフック (到達性や認証の失敗の代わり)
        File.WriteAllText(Path.Combine(remote, "hooks", "pre-receive"), "#!/bin/sh\nexit 1\n");

        var publisher = new GitBlogPublisher(work);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => publisher.PublishAsync(Post));

        Assert.IsNotType<PublishRejectedException>(ex);
        Assert.Contains("push", ex.Message);
    }

    private static void ConfigureIdentity(string repo)
    {
        Git(repo, "config", "user.name", "test");
        Git(repo, "config", "user.email", "test@example.invalid");
        Git(repo, "config", "commit.gpgsign", "false");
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
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
        }
        return stdout;
    }
}
