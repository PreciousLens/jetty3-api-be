using System.Text.Json.Nodes;
using Jetty3.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Services;

/// <summary>Server-side changes to a workspace's document (Jetty 3 = AppState row 1, others = WorkspaceStates): an owner's
/// response from the follow-up email, a recorded follow-up run. Each change is a new version with the previous one in history,
/// exactly like a save from the app, so open pages pick it up and nobody's edits are lost (retries on a concurrent save).</summary>
public static class WorkspaceDocs
{
    public sealed record Doc(string Ws, JsonObject Data, int Version);

    public static async Task<List<string>> IdsAsync(AppDbContext db)
    {
        var ids = new List<string>();
        if (await db.States.AnyAsync(x => x.Id == 1)) ids.Add(Ws.Jetty3);
        ids.AddRange(await db.WsStates.AsNoTracking().Select(x => x.WorkspaceId).ToListAsync());
        return ids;
    }

    public static async Task<Doc?> ReadAsync(AppDbContext db, string ws)
    {
        string? json; int v;
        if (ws == Ws.Jetty3) { var s = await db.States.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1); json = s?.Json; v = s?.Version ?? 0; }
        else { var s = await db.WsStates.AsNoTracking().FirstOrDefaultAsync(x => x.WorkspaceId == ws); json = s?.Json; v = s?.Version ?? 0; }
        if (json == null) return null;
        return JsonNode.Parse(json) is JsonObject o ? new Doc(ws, o, v) : null;
    }

    /// <summary>Apply <paramref name="change"/> to the latest document and save it as a new version. change returns false to save nothing.
    /// Returns the document before and after (null when nothing was saved).</summary>
    public static async Task<(string Before, string After)?> ChangeAsync(AppDbContext db, string ws, Func<JsonObject, bool> change, string by)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            db.ChangeTracker.Clear();
            try
            {
                if (ws == Ws.Jetty3)
                {
                    var s = await db.States.FirstOrDefaultAsync(x => x.Id == 1);
                    if (s == null || JsonNode.Parse(s.Json) is not JsonObject o || !change(o)) return null;
                    var before = s.Json;
                    db.History.Add(new StateHistory { Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
                    s.Json = o.ToJsonString(); s.Version++; s.UpdatedAt = DateTime.UtcNow; s.UpdatedBy = by;
                    await db.SaveChangesAsync();
                    return (before, s.Json);
                }
                else
                {
                    var s = await db.WsStates.FirstOrDefaultAsync(x => x.WorkspaceId == ws);
                    if (s == null || JsonNode.Parse(s.Json) is not JsonObject o || !change(o)) return null;
                    var before = s.Json;
                    db.WsHistory.Add(new WorkspaceStateHistory { WorkspaceId = ws, Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
                    s.Json = o.ToJsonString(); s.Version++; s.UpdatedAt = DateTime.UtcNow; s.UpdatedBy = by;
                    await db.SaveChangesAsync();
                    return (before, s.Json);
                }
            }
            catch (DbUpdateConcurrencyException) { await Task.Delay(150 * (attempt + 1)); }
        }
        throw new InvalidOperationException("The board kept changing while saving; try again");
    }
}
