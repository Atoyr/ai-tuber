namespace Medoz.AiTuber.Core;

public sealed record MemoryMaintenanceStatus(DateTimeOffset? LastSucceededAt, string? Error,
    int IntervalSeconds, string StoppedBehavior = "Process stopped: no timer; expiry is enforced on recall and next store access.");

/// <summary>Result of a read-only retention preview (counts only; no summaries, IDs or paths).</summary>
public sealed record RetentionPreview(bool DatabaseExists, int ActiveRecords, int WouldExpire, int RetentionDays, DateTimeOffset EvaluatedAt);

/// <summary>One sequential maintenance loop per application owner. No overlap, retries after failure,
/// cancellation waits for the current SQLite operation, and diagnostics contain no payload/path.</summary>
public sealed class MemoryMaintenance : IAsyncDisposable
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private MemoryMaintenanceStatus _status;
    public MemoryMaintenanceStatus Status => Volatile.Read(ref _status);

    public MemoryMaintenance(Func<SqliteMemoryStore?> currentStore, TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(currentStore);
        var period = interval ?? DefaultInterval;
        if (period <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        _status = new(null, null, (int)Math.Ceiling(period.TotalSeconds));
        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(period);
            try
            {
                do
                {
                    try
                    {
                        var store = currentStore();
                        // Background maintenance does not create or migrate an unused database.
                        if (store is not null && File.Exists(store.DatabasePath))
                        {
                            store.ApplyRetention(); // Open also maintains registered snapshots.
                            Volatile.Write(ref _status, Status with { LastSucceededAt = DateTimeOffset.UtcNow, Error = null });
                        }
                        else if (store is { Encrypted: true } && File.Exists(store.PlaintextDatabasePath))
                        {
                            // Encryption was enabled before migration: nothing is processed, so say so instead of looking idle.
                            Volatile.Write(ref _status, Status with { Error = "Memory encryption is enabled but the database has not been migrated (MemoryTool encryption migrate)." });
                        }
                    }
                    catch (Exception ex)
                    {
                        Volatile.Write(ref _status, Status with { Error = $"Memory maintenance failed ({ex.GetType().Name}); retrying next interval." });
                    }
                } while (await timer.WaitForNextTickAsync(_stop.Token));
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        });
    }

    private readonly object _gate = new();
    private Task? _disposeTask;
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposeTask ??= StopAsync());
    }

    private async Task StopAsync()
    {
        try { await _stop.CancelAsync(); await _loop; }
        finally { _stop.Dispose(); }
    }
}
