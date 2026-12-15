using Medoz.AiTuber.Core;
using Medoz.Studio.Settings;
using Medoz.Studio.Sessions;

namespace Medoz.Studio;

/// <summary>Continues memory expiry while Studio runs, including when speech sessions are stopped.</summary>
public sealed class MemoryMaintenanceService(StudioSettingsStore settings, SessionCoordinator coordinator) : IHostedService, IAsyncDisposable
{
    private MemoryMaintenance? _maintenance;
    public MemoryMaintenanceStatus? Status => _maintenance?.Status;
    public SharedMemory Current()
    {
        if (coordinator.ActiveRuntime is { } active) return active.CreateMemory();
        var config = AppConfig.LoadFromEnvironment();
        var package = PersonaPackage.Load(settings.Current().PersonaDir ?? config.PersonaDir);
        config = config.ApplyPersona(package.Manifest);
        return new SharedMemory(config.MemoryPathFor(package.Manifest.Slug), config.RecentTweetsKeep,
            package.Manifest.Slug, config.Memory, new ModerationFilter(config.BannedWords));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _maintenance = new(() => Current().Store);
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
