using System.Text.Json;
using System.Text.Json.Nodes;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Endpoints;

public record SaveRequest(int BaseVersion, JsonElement Data);

/// <summary>The shared document. GET returns it with its version; PUT saves only if nobody else saved since (else 409 + latest).</summary>
public static class StateEndpoints
{
    public static void MapStateEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/state").RequireAuthorization();

        g.MapGet("", async (AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.CanReadAsync(http.User, Ws.Jetty3)) return Results.Json(new { message = "You don't have access to Jetty 3" }, statusCode: 403);
            var s = await db.States.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1);
            if (s == null) return Results.NotFound();
            http.Response.Headers["ETag"] = $"\"{s.Version}\"";
            http.Response.Headers["Cache-Control"] = "no-store";
            return Envelope(s);
        });

        g.MapGet("/version", async (AppDbContext db) =>
        {
            var s = await db.States.AsNoTracking().Where(x => x.Id == 1)
                .Select(x => new { version = x.Version, updatedAt = x.UpdatedAt, updatedBy = x.UpdatedBy }).FirstOrDefaultAsync();
            return s == null ? Results.NotFound() : Results.Ok(s);
        });

        g.MapPut("", async (SaveRequest req, bool? force, AppDbContext db, AccessService access, HttpContext http, IConfiguration cfg, NotifyQueue notify) =>
        {
            if (!await access.CanEditAsync(http.User)) return Results.Json(new { message = "View only" }, statusCode: 403);
            if (force == true && !await access.IsOwnerAsync(http.User)) return Results.Json(new { message = "Owner only" }, statusCode: 403);
            if (req.Data.ValueKind != JsonValueKind.Object || !req.Data.TryGetProperty("gates", out var gates) || gates.ValueKind != JsonValueKind.Array)
                return Results.BadRequest(new { message = "Not a Jetty 3 document" });

            var node = JsonNode.Parse(req.Data.GetRawText())!.AsObject();
            node.Remove("access"); node.Remove("dirty");   // access lives in AppUsers; dirty is a client flag
            var json = node.ToJsonString();
            var maxMb = cfg.GetValue("State:MaxDocumentMB", 25);
            if (json.Length > maxMb * 1024L * 1024L) return Results.BadRequest(new { message = $"Document larger than {maxMb} MB" });

            var s = await db.States.FirstOrDefaultAsync(x => x.Id == 1);
            if (s == null) return Results.NotFound();
            if (force != true && req.BaseVersion != s.Version) return Results.Json(EnvelopeObj(s), statusCode: 409);

            db.History.Add(new StateHistory { Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
            var before = s.Json;
            s.Json = json; s.Version++; s.UpdatedAt = DateTime.UtcNow; s.UpdatedBy = http.User.Email();
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException)
            {
                var latest = await db.States.AsNoTracking().FirstAsync(x => x.Id == 1);
                return Results.Json(EnvelopeObj(latest), statusCode: 409);
            }
            await PruneAsync(db, cfg.GetValue("State:KeepVersions", 500));
            notify.Enqueue(Ws.Jetty3, before, json, http.User.Email()); // "assigned to me" / "marked done" emails
            return Results.Ok(new { version = s.Version, updatedAt = s.UpdatedAt });
        });

        g.MapGet("/history", async (int? take, AppDbContext db, AccessService access, HttpContext http) =>
            !await access.AllowedAsync(http.User, Ws.Jetty3, "data.2") ? Results.Json(new { message = "Not allowed" }, statusCode: 403) : Results.Ok(await db.History.AsNoTracking().OrderByDescending(x => x.Id).Take(Math.Clamp(take ?? 30, 1, 200))
                .Select(x => new { id = x.Id, version = x.Version, updatedAt = x.UpdatedAt, updatedBy = x.UpdatedBy, size = x.Json.Length }).ToListAsync()));

        g.MapPost("/history/{id:long}/restore", async (long id, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.AllowedAsync(http.User, Ws.Jetty3, "ws.2")) return Results.Json(new { message = "Owner only" }, statusCode: 403);
            var h = await db.History.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            var s = await db.States.FirstOrDefaultAsync(x => x.Id == 1);
            if (h == null || s == null) return Results.NotFound();
            db.History.Add(new StateHistory { Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
            s.Json = h.Json; s.Version++; s.UpdatedAt = DateTime.UtcNow; s.UpdatedBy = http.User.Email();
            await db.SaveChangesAsync();
            return Results.Ok(new { version = s.Version });
        });
    }

    // The document is stored as text; send it back as raw JSON (no re-serialising).
    private static object EnvelopeObj(AppState s) => new
    {
        version = s.Version, updatedAt = s.UpdatedAt, updatedBy = s.UpdatedBy,
        data = Raw(s.Json),
    };
    private static JsonElement Raw(string json) { using var d = JsonDocument.Parse(json); return d.RootElement.Clone(); }
    private static IResult Envelope(AppState s) => Results.Ok(EnvelopeObj(s));

    private static async Task PruneAsync(AppDbContext db, int keep)
    {
        var count = await db.History.CountAsync();
        if (count <= keep) return;
        var cutoff = await db.History.OrderByDescending(x => x.Id).Skip(keep).Select(x => x.Id).FirstOrDefaultAsync();
        if (cutoff > 0) await db.History.Where(x => x.Id <= cutoff).ExecuteDeleteAsync();
    }
}
