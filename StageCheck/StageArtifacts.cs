namespace Medoz.StageCheck;

/// <summary>Create-only local evidence. Existing files are never replaced.</summary>
public static class StageArtifacts
{
    public static async Task WriteAsync(string path, byte[] bytes, CancellationToken ct = default)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(bytes, ct);
        await file.FlushAsync(ct);
    }

    public static async Task WaitForPlaybackAsync(Task playback, Task started, CancellationToken ct = default)
    {
        await Task.WhenAny(started, playback).WaitAsync(TimeSpan.FromSeconds(10), ct);
        if (playback.IsFaulted || playback.IsCanceled) await playback;
        if (!started.IsCompletedSuccessfully) throw new InvalidOperationException("再生開始を観測できませんでした。");
    }

    public static LipsyncVerdict JudgeComplete(IReadOnlyList<byte[]> silent, IReadOnlyList<byte[]> speaking, int requestedFrames)
        => requestedFrames < 2 || silent.Count != requestedFrames || speaking.Count != requestedFrames
            ? new(0, 0, null, false, "指定した枚数のフレームが揃いませんでした (発話が短すぎる可能性)")
            : MotionMetrics.Judge(MotionMetrics.ConsecutiveDiffs(silent), MotionMetrics.ConsecutiveDiffs(speaking));
}
