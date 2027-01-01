using System.Text.Json;
using System.Text.Json.Nodes;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

public record SaveRequest(int BaseVersion, JsonElement Data);

public static class StateEndpoints
{
    public static void MapStateEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/state").RequireAuthorization();

        g.MapGet("", async (MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.CanReadAsync(http.User, Ws.Jetty3)) return Results.Json(new { message = "You don't have access to Jetty 3" }, statusCode: 403);
            var s = await db.GetAppStateAsync();
            if (s == null) return Results.NotFound();
            http.Response.Headers["ETag"] = $"\"{s.Version}\"";
            http.Response.Headers["Cache-Control"] = "no-store";
            return Envelope(s);
        });

        g.MapGet("/version", async (MongoStore db) =>
        {
            var s = await db.GetAppStateVersionAsync(); // the version only, not the whole document (1 Jan, speed)
            return s is not { } v ? Results.NotFound() : Results.Ok(new { version = v.Version, updatedAt = v.UpdatedAt, updatedBy = v.UpdatedBy });
        });

        g.MapPut("", async (SaveRequest req, bool? force, MongoStore db, AccessService access, HttpContext http, IConfiguration cfg, NotifyQueue notify, ILoggerFactory lf) =>
        {
            if (!await access.CanEditAsync(http.User)) return Results.Json(new { message = "View only" }, statusCode: 403);
            if (force == true && !await access.IsOwnerAsync(http.User)) return Results.Json(new { message = "Owner only" }, statusCode: 403);
            if (req.Data.ValueKind != JsonValueKind.Object || !req.Data.TryGetProperty("gates", out var gates) || gates.ValueKind != JsonValueKind.Array)
                return Results.BadRequest(new { message = "Not a Jetty 3 document" });

            var node = JsonNode.Parse(req.Data.GetRawText())!.AsObject();
            node.Remove("access"); node.Remove("dirty");
            var json = node.ToJsonString();
            var maxMb = cfg.GetValue("State:MaxDocumentMB", 25);
            if (json.Length > maxMb * 1024L * 1024L) return Results.BadRequest(new { message = $"Document larger than {maxMb} MB" });

            var s = await db.GetAppStateAsync();
            if (s == null) return Results.NotFound();
            if (force != true && req.BaseVersion != s.Version) return Results.Json(EnvelopeObj(s), statusCode: 409);

            await db.InsertHistoryAsync(new StateHistory { Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
            var before = s.Json;
            var by = http.User.Email();
            AppState? saved;
            if (force == true)
            {
                s.Json = json; s.Version++; s.UpdatedAt = DateTime.UtcNow; s.UpdatedBy = by;
                await db.ReplaceAppStateAsync(s, expectedVersion: null);
                saved = s;
            }
            else
            {
                saved = await db.SaveAppStateIfVersionAsync(req.BaseVersion, json, by);
                if (saved == null)
                {
                    var latest = await db.GetAppStateAsync();
                    return Results.Json(EnvelopeObj(latest!), statusCode: 409);
                }
            }
            await PruneAsync(db, cfg.GetValue("State:KeepVersions", 500));
            // log only: did a Contributor change something their role doesn't allow? (see EditAudit)
            await EditAudit.CheckAsync(Ws.Jetty3, before, saved.Json, http.User, access, lf.CreateLogger("EditAudit"));
            notify.Enqueue(Ws.Jetty3, before, saved.Json, by);
            return Results.Ok(new { version = saved.Version, updatedAt = saved.UpdatedAt });
        });

        g.MapGet("/history", async (int? take, MongoStore db, AccessService access, HttpContext http) =>
            !await access.AllowedAsync(http.User, Ws.Jetty3, "data.2")
                ? Results.Json(new { message = "Not allowed" }, statusCode: 403)
                : Results.Ok(await db.History.Find(FilterDefinition<StateHistory>.Empty)
                    .SortByDescending(x => x.Id).Limit(Math.Clamp(take ?? 30, 1, 200))
                    .Project(x => new { id = x.Id, version = x.Version, updatedAt = x.UpdatedAt, updatedBy = x.UpdatedBy, size = x.Json.Length })
                    .ToListAsync()));

        g.MapPost("/history/{id:long}/restore", async (long id, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.AllowedAsync(http.User, Ws.Jetty3, "ws.2")) return Results.Json(new { message = "Owner only" }, statusCode: 403);
            var h = await db.History.Find(x => x.Id == id).FirstOrDefaultAsync();
            var s = await db.GetAppStateAsync();
            if (h == null || s == null) return Results.NotFound();
            await db.InsertHistoryAsync(new StateHistory { Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
            s.Json = h.Json; s.Version++; s.UpdatedAt = DateTime.UtcNow; s.UpdatedBy = http.User.Email();
            await db.ReplaceAppStateAsync(s, expectedVersion: null);
            return Results.Ok(new { version = s.Version });
        });
    }

    private static object EnvelopeObj(AppState s) => new
    {
        version = s.Version, updatedAt = s.UpdatedAt, updatedBy = s.UpdatedBy,
        data = Raw(s.Json),
    };
    private static JsonElement Raw(string json) { using var d = JsonDocument.Parse(json); return d.RootElement.Clone(); }
    private static IResult Envelope(AppState s) => Results.Ok(EnvelopeObj(s));

    private static async Task PruneAsync(MongoStore db, int keep)
    {
        var count = await db.History.CountDocumentsAsync(FilterDefinition<StateHistory>.Empty);
        if (count <= keep) return;
        var cutoff = await db.History.Find(FilterDefinition<StateHistory>.Empty).SortByDescending(x => x.Id).Skip(keep).Project(x => x.Id).FirstOrDefaultAsync();
        if (cutoff > 0) await db.History.DeleteManyAsync(x => x.Id <= cutoff);
    }
}
