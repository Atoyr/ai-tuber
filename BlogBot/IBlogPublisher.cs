using System.Diagnostics;
using Medoz.AiTuber.Core;

namespace Medoz.BlogBot;

/// <summary>公開先の抽象化。dry-run と実 publish (git push) を差し替えられるようにする。</summary>
public interface IBlogPublisher
{
    Task PublishAsync(BlogPost post, CancellationToken ct = default);
}

/// <summary>実 push せず、生成された markdown をコンソール表示するのみ (デフォルト挙動)</summary>
public sealed class DryRunBlogPublisher : IBlogPublisher
{
    public Task PublishAsync(BlogPost post, CancellationToken ct = default)
    {
        Console.WriteLine($"[DRY RUN] content/posts/{post.FileName}");
        Console.WriteLine("----------------------------------------");
        Console.WriteLine(BlogMessages.BuildMarkdown(post));
        Console.WriteLine("----------------------------------------");
        return Task.CompletedTask;
    }
}

/// <summary>
/// ai-tuber-blogs のローカルクローンに記事ファイルを書き込み、git commit → push する。
/// push の認証はユーザーの git 資格情報 (credential manager) に任せ、トークンをコードで扱わない。
/// <para>
/// 公開の安全条件: push より前に失敗・中止したときは、この呼び出しが作ったコミット・ステージ・記事ファイルを
/// 元に戻してから「公開されていない」確定 (<see cref="PublishRejectedException"/>) を返す。元に戻せなかったときは
/// 成否不明 (それ以外の例外) として伝え、公開ログを未解決のままにして次回の自動公開を止める。
/// また、開始時にリポジトリに未 push のコミット・ステージ済みの変更・記事ディレクトリの未コミット変更があれば
/// 何もせずに拒否する (以前の失敗の残骸が次の push で黙って公開されるのを防ぐ。運用者が確認して片付ける)。
/// </para>
/// </summary>
public sealed class GitBlogPublisher : IBlogPublisher
{
    private const string PostsDirectory = "content/posts";
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(60);
    private readonly string _repoPath;

    public GitBlogPublisher(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Path.Exists(Path.Combine(repoPath, ".git")))
        {
            throw new ArgumentException(
                $"BLOG_REPO_PATH が git リポジトリではありません: '{repoPath}' (ai-tuber-blogs をクローンしたパスを指定してください)",
                nameof(repoPath));
        }
        _repoPath = repoPath;
    }

    private sealed record Destination(string Branch, string Remote, string Url);
    private Destination? _expected;

    private async Task<Destination> DestinationAsync(CancellationToken ct)
    {
        string branch = (await RunGitAsync(ct, "symbolic-ref", "--short", "HEAD")).Trim();
        string remote = (await RunGitAsync(ct, "config", "--get", $"branch.{branch}.remote")).Trim();
        string merge = (await RunGitAsync(ct, "config", "--get", $"branch.{branch}.merge")).Trim();
        string url = (await RunGitAsync(ct, "remote", "get-url", "--push", "--all", remote)).Trim();
        if (merge != $"refs/heads/{branch}" || remote.StartsWith('-') || url.Length == 0 || url.Contains('\n'))
            throw new InvalidOperationException("公開ブランチまたは送信先が不明です。");
        return new(branch, remote, url);
    }

    public async Task PreflightAsync(CancellationToken ct)
    {
        await RequireCleanAsync(ct);
        _expected = await DestinationAsync(ct);
    }

    public Task PublishAsync(BlogPost post, CancellationToken ct = default) => PublishWithIdAsync(post, ct);

    public async Task<string?> PublishWithIdAsync(BlogPost post, CancellationToken ct = default)
    {
        string relative;
        string commit;
        Destination target;
        string? path = null;
        string? headBefore = null;
        bool staged = false;
        bool commitStarted = false;
        try
        {
            target = await DestinationAsync(ct);
            if (_expected is not null && target != _expected)
                throw new PublishRejectedException("生成中に送信先が変わりました。");
            await RequireCleanAsync(ct);
            // リモートの先行変更 (手動記事追加など) と衝突しないよう、書き込む前に最新化する
            await RunGitAsync(ct, "pull", "--ff-only");
            await RequireCleanAsync(ct);
            headBefore = (await RunGitAsync(ct, "rev-parse", "--verify", "HEAD")).Trim();

            string postsDir = Path.Combine(_repoPath, "content", "posts");
            Directory.CreateDirectory(postsDir);
            string candidate = ResolveUniquePath(postsDir, post.FileName);
            using (var file = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                path = candidate; // CreateNew が成功した = この呼び出しが作ったファイル (後始末で消してよい)
                using var writer = new StreamWriter(file, new System.Text.UTF8Encoding(false));
                writer.Write(BlogMessages.BuildMarkdown(post));
            }

            relative = Path.GetRelativePath(_repoPath, path).Replace('\\', '/');
            staged = true;
            await RunGitAsync(ct, "add", "--", relative);
            commitStarted = true;
            // 記事ファイルだけをコミットする (他のステージ内容を巻き込まない)
            await RunGitAsync(ct, "commit", "-m", $"post: {post.Title}", "--", relative);
            ct.ThrowIfCancellationRequested();
            commit = (await RunGitAsync(ct, "rev-parse", "HEAD")).Trim();
            if ((await RunGitAsync(ct, "rev-parse", commit + "^")).Trim() != headBefore ||
                (await RunGitAsync(ct, "diff", "--name-only", headBefore, commit)).Trim() != relative ||
                (await RunGitAsync(ct, "diff", "--cached", "--name-only")).Trim().Length != 0 ||
                await DestinationAsync(ct) != target)
                throw new InvalidOperationException("コミットまたは送信先が変更されました。");
        }
        catch (PublishRejectedException)
        {
            throw; // 開始前検査での拒否。まだ何も作っていない
        }
        catch (Exception ex)
        {
            // push 前の失敗・中止: リモートには何も送っていない。ただしローカルに残った成果物は次回の push で
            // 公開されてしまうため、元に戻せたときだけ「公開されていない」と確定する
            try
            {
                if (path is not null)
                {
                    await RollBackLocalAsync(path, headBefore, staged, commitStarted);
                }
            }
            catch (Exception cleanup)
            {
                throw new InvalidOperationException(
                    $"push 前に失敗しましたが、ローカルの記事コミット/ファイルを元に戻せませんでした (次回の push で公開される可能性があるため成否不明として扱います)。" +
                    $" {_repoPath} を確認してください: {ex.Message} / 後始末: {cleanup.Message}", ex);
            }
            throw new PublishRejectedException($"push 前に失敗しました (公開されていません。ローカルの変更は元に戻しました): {ex.Message}", ex);
        }

        // push の失敗・中断・タイムアウトはリモートに反映されたか分からない = 成否不明として伝播する
        await RunGitAsync(ct, "push", "--no-follow-tags", "--", target.Remote, $"{commit}:refs/heads/{target.Branch}");
        return commit;
    }

    /// <summary>以前の失敗の残骸 (未 push コミット・ステージ・記事ディレクトリの変更) があれば拒否する。</summary>
    private async Task RequireCleanAsync(CancellationToken ct)
    {
        string ahead = (await RunGitAsync(ct, "rev-list", "--count", "@{upstream}..HEAD")).Trim();
        if (ahead != "0")
        {
            throw new PublishRejectedException(
                $"ブログリポジトリに未 push のコミットが {ahead} 件あります。次の push で一緒に公開されるため中止しました (公開されていません)。" +
                $" {_repoPath} を確認し、公開してよいか運用者が判断してください。");
        }
        string stagedFiles = (await RunGitAsync(ct, "diff", "--cached", "--name-only")).Trim();
        string posts = (await RunGitAsync(ct, "status", "--porcelain", "--untracked-files=all", "--", PostsDirectory)).Trim();
        if (stagedFiles.Length > 0 || posts.Length > 0)
        {
            throw new PublishRejectedException(
                $"ブログリポジトリにステージ済み、または記事ディレクトリに未コミットの変更があります。巻き込んで公開しないよう中止しました (公開されていません)。" +
                $" {_repoPath} を確認してください。");
        }
    }

    /// <summary>この呼び出しが作った記事ファイル・ステージ・コミットだけを元に戻す (他の作業内容には触れない)。</summary>
    private async Task RollBackLocalAsync(string? path, string? headBefore, bool staged, bool commitStarted)
    {
        using var cts = new CancellationTokenSource(CleanupTimeout); // 後始末は呼び出し元の中止要求に従わない
        if (commitStarted && headBefore is not null)
        {
            string head = (await RunGitAsync(cts.Token, "rev-parse", "--verify", "HEAD")).Trim();
            if (head != headBefore)
            {
                string parent = (await RunGitAsync(cts.Token, "rev-parse", "--verify", "HEAD~1")).Trim();
                string changed = (await RunGitAsync(cts.Token, "diff", "--name-only", headBefore, head)).Trim();
                string expected = path is null ? "" : Path.GetRelativePath(_repoPath, path).Replace('\\', '/');
                if (parent != headBefore || changed != expected)
                {
                    throw new InvalidOperationException("HEAD がこの公開処理のコミット以外で進んでいます");
                }
                // 作業ツリーは触らずにコミットだけ取り消す
                await RunGitAsync(cts.Token, "reset", "--soft", headBefore);
            }
        }
        if (staged && path is not null)
        {
            string relative = Path.GetRelativePath(_repoPath, path).Replace('\\', '/');
            // 開始前検査でインデックスは空だったので、記事ファイルのステージだけを外す
            await RunGitAsync(cts.Token, "reset", "-q", "--", relative);
        }
        if (path is not null && File.Exists(path))
        {
            File.Delete(path); // CreateNew で作った、この呼び出しの記事ファイルだけ
        }
        string remaining = (await RunGitAsync(cts.Token, "status", "--porcelain", "--untracked-files=all", "--", PostsDirectory)).Trim();
        string ahead = (await RunGitAsync(cts.Token, "rev-list", "--count", "@{upstream}..HEAD")).Trim();
        if (remaining.Length > 0 || ahead != "0")
        {
            throw new InvalidOperationException("後始末の後も未 push のコミットまたは記事の変更が残っています");
        }
    }

    /// <summary>同名ファイルが既にある場合は上書きせず "-2", "-3" と連番を付ける</summary>
    public static string ResolveUniquePath(string dir, string fileName)
    {
        string path = Path.Combine(dir, fileName);
        if (!File.Exists(path))
        {
            return path;
        }
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 2; ; i++)
        {
            path = Path.Combine(dir, $"{stem}-{i}{ext}");
            if (!File.Exists(path))
            {
                return path;
            }
        }
    }

    /// <summary>
    /// git を実行する。中止要求時は git のプロセスツリーを終了させ、終了を待ってから例外にする
    /// (中止後に git がコミット等を続けて、呼び出し側の判断と食い違うのを防ぐ)。
    /// </summary>
    private async Task<string> RunGitAsync(CancellationToken ct, params string[] args)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repoPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GCM_INTERACTIVE"] = "never";
        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("git を起動できませんでした");
        process.StandardInput.Close();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        // stdout と stderr を並行して読む (片方のバッファが詰まってのデッドロックを防ぐ)
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // 既に終了している
            }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        string stdout = await stdoutTask;
        await stderrTask;

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {args[0]} が失敗しました (exit {process.ExitCode})");
        }
        return stdout;
    }
}
