namespace Medoz.Studio.Sessions;

/// <summary>The HTTP deadline must never release a device or speech lease owned by a running worker.</summary>
internal static class StopResponse
{
    internal static async Task<T> WaitAsync<T>(Task<T> cleanup, TimeSpan timeout, Func<T> stopping)
    {
        try { return await cleanup.WaitAsync(timeout); }
        catch (TimeoutException)
        {
            if (cleanup.IsCompleted) return await cleanup;
            _ = cleanup.ContinueWith(t => { _ = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return stopping();
        }
    }
}
