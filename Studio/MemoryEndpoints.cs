using Medoz.AiTuber.Core;
using Medoz.Studio.Settings;
using Microsoft.Data.Sqlite;

namespace Medoz.Studio;

/// <summary>Operator-only endpoints under the same loopback Host/Origin/token guard as other Studio mutations.</summary>
public static class MemoryEndpoints
{
    public static void MapMemoryEndpoints(this WebApplication app, StudioSettingsStore settings)
    {
        SharedMemory Current() => StudioActivityRuntime.Load(AppConfig.LoadFromEnvironment(), settings.Current(), "live_system.md").Runtime.CreateMemory();
        IResult Handle(Func<SharedMemory, IResult> action)
        {
            try { return action(Current()); }
            catch (MemoryConflictException) { return Results.Conflict(new { error = "記憶が変更されました。再読み込みしてください。" }); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "記憶が見つかりません。" }); }
            catch (ArgumentException) { return Results.BadRequest(new { error = "記憶の形式・公開範囲・保持期限・個人情報の検査に通りませんでした。" }); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException or TimeoutException or InvalidOperationException)
            { return Results.Json(new { error = "記憶ストアを利用できません。原本とバックアップを確認してください。" }, statusCode: 503); }
        }
        app.MapGet("/api/memory", (HttpContext context, int? offset, MemoryMaintenanceService maintenance) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Handle(m => Results.Ok(new { persona = m.Store.PersonaId, records = m.Store.ReviewList(offset ?? 0), policy = m.Store.Policy,
                legacySourcePreserved = File.Exists(m.FilePath), backups = m.Store.BackupStatus(), maintenance = maintenance.Status }));
        });
        app.MapPost("/api/memory/candidates", (MemoryCandidateRequest request) => Handle(m => Results.Ok(m.Store.AddCandidate(
            request.Summary, "operator", "manual", request.Audience, request.Viewer, request.FactKey, request.Certainty,
            expiresAt: request.ExpiresAt))));
        app.MapPut("/api/memory/{id}", (string id, MemoryReviewRequest request) => Handle(m => Results.Ok(m.Store.Review(
            id, request.Revision, request.Summary, request.Audience, request.Certainty, request.Approve))));
        app.MapDelete("/api/memory/{id}", (string id, int revision) => Handle(m =>
        {
            m.Store.Delete(id, revision);
            return Results.Ok(new { ok = true });
        }));
        app.MapPost("/api/memory/delete-viewer", (ViewerIdentity viewer) => Handle(m => Results.Ok(new { deleted = m.Store.DeleteViewer(viewer) })));
        app.MapPost("/api/memory/retention", () => Handle(m => Results.Ok(new { deleted = m.Store.ApplyRetention() })));
        app.MapPost("/api/memory/purge-backup", () => Handle(m => Results.Ok(new { removed = m.Store.PurgeMigrationBackup(),
            note = "移行元JSON・利用者のコピー・外部バックアップ・配信ログは保持されています。別途運用者が確認してください。" })));
    }
}

public sealed record MemoryCandidateRequest(string Summary, MemoryAudience Audience, MemoryCertainty Certainty,
                                            string? FactKey = null, ViewerIdentity? Viewer = null, DateTimeOffset? ExpiresAt = null);
public sealed record MemoryReviewRequest(int Revision, string Summary, MemoryAudience Audience, MemoryCertainty Certainty, bool Approve);
