using Medoz.AiTuber.Core;
using Medoz.Studio.Settings;

namespace Medoz.Studio;

/// <summary>Continues memory expiry while Studio runs, including when speech sessions are stopped.</summary>
public sealed class MemoryMaintenanceService(StudioSettingsStore settings) : IHostedService, IAsyncDisposable
{
    private MemoryMaintenance? _maintenance;
    public MemoryMaintenanceStatus? Status => _maintenance?.Status;
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _maintenance = new(() => StudioActivityRuntime.Load(AppConfig.LoadFromEnvironment(),
            settings.Current(), "live_system.md").Runtime.CreateMemory().Store);
        return Task.CompletedTask;
    }
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_maintenance is not null) await _maintenance.DisposeAsync();
    }
    public async ValueTask DisposeAsync()
    {
        if (_maintenance is not null) await _maintenance.DisposeAsync();
    }
}
