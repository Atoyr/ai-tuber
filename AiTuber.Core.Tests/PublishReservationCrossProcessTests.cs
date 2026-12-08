using System.Diagnostics;

namespace Medoz.AiTuber.Core.Tests;

/// <summary>
/// Cross-process reservation: a separate OS process (Windows PowerShell, local only) takes the publish-log lock the
/// same way <see cref="SafeFile"/> does, records its own Pending operation and holds the lock. This process must wait
/// for the lock, then see that operation and refuse to reserve. If the other process dies while holding the lock,
/// the OS releases it and nothing stays wedged.
/// </summary>
public sealed class PublishReservationCrossProcessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aituber-publish-xproc-" + Guid.NewGuid().ToString("N"));
    private string LogPath => Path.Combine(_dir, "publish-log.jsonl");

    public PublishReservationCrossProcessTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private const string HolderScript = """
        param([string]$LockPath, [string]$LogPath, [string]$Line, [string]$Ready, [string]$Release)
        $lock = [System.IO.File]::Open($LockPath, 'OpenOrCreate', 'ReadWrite', 'None')
        try {
            if ($Line) { [System.IO.File]::AppendAllText($LogPath, $Line + "`n", (New-Object System.Text.UTF8Encoding($false))) }
            [System.IO.File]::WriteAllText($Ready, 'ready')
            $deadline = (Get-Date).AddSeconds(180)
            while (-not (Test-Path $Release) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 50 }
        } finally { $lock.Dispose() }
        """;

    private Process StartHolder(string? pendingLine, string ready, string release)
    {
        string script = Path.Combine(_dir, "holder.ps1");
        File.WriteAllText(script, HolderScript);
        var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (string a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                     "-LockPath", LogPath + ".lock", "-LogPath", LogPath, "-Ready", ready, "-Release", release })
            info.ArgumentList.Add(a);
        // Windows PowerShell's -File argument parser can discard empty arguments, consuming the
        // following parameter as the value. Omit the optional parameter entirely when absent.
        if (pendingLine is not null)
        {
            info.ArgumentList.Add("-Line");
            info.ArgumentList.Add(pendingLine);
        }
        return Process.Start(info)!;
    }

    private string SerializedPending(string operationId)
    {
        // Produce the exact on-disk line format through PublishLog itself (written to a scratch log).
        var scratch = new PublishLog(Path.Combine(_dir, "scratch.jsonl"));
        scratch.Append(scratch.NewEntry(operationId, "tweet", PublishStatus.Pending, "other process", null));
        return File.ReadAllLines(scratch.FilePath).Single();
    }

    private static async Task WaitForFileAsync(string path, Process process)
    {
        // Windows hosted runners can be heavily loaded while the full solution tests run.
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (!File.Exists(path))
        {
            Assert.False(process.HasExited, "holder process exited early");
            Assert.True(DateTime.UtcNow < deadline, "holder process did not start");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task ReservationWaitsForTheOtherProcessAndSeesItsPendingOperation()
    {
        if (!OperatingSystem.IsWindows()) return;
        string ready = Path.Combine(_dir, "ready"), release = Path.Combine(_dir, "release");
        using var holder = StartHolder(SerializedPending("tweet-other-process"), ready, release);
        try
        {
            await WaitForFileAsync(ready, holder);
            var log = new PublishLog(LogPath);
            var reserve = Task.Run(() => log.TryReserve(log.NewEntry("tweet-this-process", "tweet", PublishStatus.Pending, "mine", null)));

            await Task.Delay(500);
            Assert.False(reserve.IsCompleted); // blocked on the other process's lock, not racing past the check

            File.WriteAllText(release, "go");
            var unresolved = await reserve;

            Assert.Equal("tweet-other-process", Assert.Single(unresolved).OperationId);
            Assert.Equal(new[] { "tweet-other-process" }, log.ReadAll().Select(e => e.OperationId)); // nothing written
        }
        finally
        {
            File.WriteAllText(release, "go");
            if (!holder.WaitForExit(10000)) holder.Kill(true);
        }
    }

    [Fact]
    public async Task OtherProcessDyingWhileHoldingTheLockDoesNotWedgePublishing()
    {
        if (!OperatingSystem.IsWindows()) return;
        string ready = Path.Combine(_dir, "ready"), release = Path.Combine(_dir, "release");
        using var holder = StartHolder(null, ready, release);
        try
        {
            await WaitForFileAsync(ready, holder);

            holder.Kill(entireProcessTree: true);
            holder.WaitForExit();

            var log = new PublishLog(LogPath);
            Assert.Empty(log.TryReserve(log.NewEntry("tweet-after-crash", "tweet", PublishStatus.Pending, "mine", null)));
            Assert.Equal(PublishStatus.Pending, Assert.Single(log.ReadAll()).Status);
        }
        finally
        {
            if (!holder.HasExited)
            {
                holder.Kill(entireProcessTree: true);
                holder.WaitForExit();
            }
        }
    }
}
