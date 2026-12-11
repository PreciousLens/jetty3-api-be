using System.Text.Json.Nodes;
using Jetty3.Api.Data;
using MongoDB.Driver;

namespace Jetty3.Api.Services;

/// <summary>Server-side changes to a workspace's document (Jetty 3 = appState, others = workspaceStates).</summary>
public static class WorkspaceDocs
{
    public sealed record Doc(string Ws, JsonObject Data, int Version);

    public static async Task<List<string>> IdsAsync(MongoStore db)
    {
        var ids = new List<string>();
        if (await db.States.Find(x => x.Id == 1).AnyAsync()) ids.Add(Ws.Jetty3);
        ids.AddRange(await db.WsStates.Find(FilterDefinition<WorkspaceState>.Empty).Project(x => x.WorkspaceId).ToListAsync());
        return ids;
    }

    public static async Task<Doc?> ReadAsync(MongoStore db, string ws)
    {
        string? json; int v;
        if (ws == Ws.Jetty3)
        {
            var s = await db.GetAppStateAsync();
            json = s?.Json; v = s?.Version ?? 0;
        }
        else
        {
            var s = await db.WsStates.Find(x => x.WorkspaceId == ws).FirstOrDefaultAsync();
            json = s?.Json; v = s?.Version ?? 0;
        }
        if (json == null) return null;
        return JsonNode.Parse(json) is JsonObject o ? new Doc(ws, o, v) : null;
    }

    public static async Task<(string Before, string After)?> ChangeAsync(MongoStore db, string ws, Func<JsonObject, bool> change, string by)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (ws == Ws.Jetty3)
            {
                var s = await db.GetAppStateAsync();
                if (s == null || JsonNode.Parse(s.Json) is not JsonObject o || !change(o)) return null;
                var before = s.Json;
                var next = o.ToJsonString();
                await db.InsertHistoryAsync(new StateHistory { Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
                var saved = await db.SaveAppStateIfVersionAsync(s.Version, next, by);
                if (saved != null) return (before, saved.Json);
            }
            else
            {
                var s = await db.WsStates.Find(x => x.WorkspaceId == ws).FirstOrDefaultAsync();
                if (s == null || JsonNode.Parse(s.Json) is not JsonObject o || !change(o)) return null;
                var before = s.Json;
                var next = o.ToJsonString();
                await db.InsertWsHistoryAsync(new WorkspaceStateHistory { WorkspaceId = ws, Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
                var saved = await db.SaveWsStateIfVersionAsync(ws, s.Version, next, by);
                if (saved != null) return (before, saved.Json);
            }
            await Task.Delay(150 * (attempt + 1));
        }
        throw new InvalidOperationException("The board kept changing while saving; try again");
    }
}
