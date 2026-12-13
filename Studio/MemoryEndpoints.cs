using Medoz.AiTuber.Core;
using Microsoft.Data.Sqlite;

namespace Medoz.Studio;

/// <summary>Operator-only endpoints under the same loopback Host/Origin/token guard as other Studio mutations.</summary>
public static class MemoryEndpoints
{
    public static void MapMemoryEndpoints(this WebApplication app)
    {
        var service = app.Services.GetRequiredService<MemoryMaintenanceService>();
        IResult Handle(HttpContext? mutation, Func<SharedMemory, IResult> action)
        {
            try
            {
                var memory = service.Current();
                if (mutation is not null && mutation.Request.Headers["X-Studio-Persona"].ToString() != memory.Store.PersonaId)
                    return Results.Conflict(new { error = "対象の人格が変わりました。記憶を再読み込みしてください。" });
                return action(memory);
            }
            catch (PersonaLoadException) { return Results.BadRequest(new { error = "選択中の人格を読み込めません。" }); }
            catch (MemoryConflictException) { return Results.Conflict(new { error = "記憶が変更されました。再読み込みしてください。" }); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "記憶が見つかりません。" }); }
            catch (ArgumentException) { return Results.BadRequest(new { error = "記憶の形式・公開範囲・保持期限・個人情報の検査に通りませんでした。" }); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException or TimeoutException or InvalidOperationException)
            { return Results.Json(new { error = "記憶ストアを利用できません。原本とバックアップを確認してください。" }, statusCode: 503); }
        }
        app.MapGet("/api/memory", (HttpContext context, int? offset, MemoryMaintenanceService maintenance) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Handle(null, m => Results.Ok(new { persona = m.Store.PersonaId, initialized = File.Exists(m.Store.DatabasePath), records = m.Store.ReviewList(offset ?? 0), policy = m.Store.Policy,
                legacySourcePreserved = File.Exists(m.FilePath), backups = m.Store.BackupStatus(), maintenance = maintenance.Status }));
        });
        app.MapPost("/api/memory/candidates", (HttpContext context, MemoryCandidateRequest request) => Handle(context, m => Results.Ok(m.Store.AddCandidate(
            request.Summary, "operator", "manual", request.Audience, request.Viewer, request.FactKey, request.Certainty,
            expiresAt: request.ExpiresAt))));
        app.MapPut("/api/memory/{id}", (HttpContext context, string id, MemoryReviewRequest request) => Handle(context, m => Results.Ok(m.Store.Review(
            id, request.Revision, request.Summary, request.Audience, request.Certainty, request.Approve))));
        app.MapDelete("/api/memory/{id}", (HttpContext context, string id, int revision) => Handle(context, m =>
        {
            m.Store.Delete(id, revision);
            return Results.Ok(new { ok = true });
        }));
        app.MapPost("/api/memory/delete-viewer", (HttpContext context, ViewerIdentity viewer) => Handle(context, m => Results.Ok(new { deleted = m.Store.DeleteViewer(viewer) })));
        app.MapPost("/api/memory/retention", (HttpContext context) => Handle(context, m => Results.Ok(new { deleted = m.Store.ApplyRetention() })));
        app.MapPost("/api/memory/purge-backup", (HttpContext context) => Handle(context, m => Results.Ok(new { removed = m.Store.PurgeMigrationBackup(),
            note = "移行元JSON・利用者のコピー・外部バックアップ・配信ログは保持されています。別途運用者が確認してください。" })));
    }
}

public sealed record MemoryCandidateRequest(string Summary, MemoryAudience Audience, MemoryCertainty Certainty,
                                            string? FactKey = null, ViewerIdentity? Viewer = null, DateTimeOffset? ExpiresAt = null);
public sealed record MemoryReviewRequest(int Revision, string Summary, MemoryAudience Audience, MemoryCertainty Certainty, bool Approve);
