using System.Text.Json;
using System.Text.Json.Nodes;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Endpoints;

/// <summary>Start-up workspaces shown as cards on the home page, and each workspace's own data.
/// People only see the workspaces they have a role in (directly or through their company group); the administrator sees all.
/// Only the administrator adds a workspace (and picks its Owner); the Owner or the administrator changes or archives it.</summary>
public static class WorkspaceEndpoints
{
    public record WorkspaceRequest(string? Name, string? Icon, int? Color, JsonElement? Definition, string? Owner);

    private static object Dto(Workspace w, string? role, string ownerEmail, string ownerName, IEnumerable<string> mods) => new
    {
        id = w.Id, name = w.Name, icon = w.Icon, col = w.Color,
        owner = ownerName, ownerEmail, role, mods,
        createdBy = w.CreatedBy, createdAt = w.CreatedAt, updatedAt = w.UpdatedAt,
        definition = JsonSerializer.Deserialize<JsonElement>(string.IsNullOrWhiteSpace(w.Definition) ? "{}" : w.Definition),
    };

    private static string? Check(WorkspaceRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) return "Give the workspace a name";
        if (r.Name.Trim().Length > 200) return "The name is too long (200 characters at most)";
        if ((r.Icon ?? "").Length > 32) return "Unknown icon";
        if (r.Definition is { } d && d.ValueKind != JsonValueKind.Object) return "definition must be an object";
        if (r.Definition is { } d2 && d2.GetRawText().Length > 256 * 1024) return "Workspace set-up is too large";
        return null;
    }

    private static async Task<object> DtoAsync(AppDbContext db, Workspace w, string? role)
    {
        var owner = await db.Members.AsNoTracking().Where(x => x.WorkspaceId == w.Id && x.Role == WsRoles.Owner).Select(x => x.Email).FirstOrDefaultAsync() ?? "";
        var name = owner.Length == 0 ? "" : await db.Users.AsNoTracking().Where(x => x.Email == owner).Select(x => x.DisplayName).FirstOrDefaultAsync() ?? "";
        var mods = await db.Modules.AsNoTracking().Where(x => x.WorkspaceId == w.Id).Select(x => x.Module).ToListAsync();
        return Dto(w, role, owner, string.IsNullOrWhiteSpace(name) ? (owner.Length > 0 ? AccessEndpoints.NameFromEmail(owner) : w.CreatedByName) : name, mods);
    }

    public static void MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/workspaces").RequireAuthorization();

        /// Jetty 3 (id "j3") is included first when the person can see it, with name, role, Owner and modules.
        g.MapGet("", async (AppDbContext db, AccessService access, HttpContext http) =>
        {
            var roles = await access.RolesAsync(http.User);
            var list = await db.Workspaces.AsNoTracking().OrderBy(x => x.CreatedAt).ToListAsync();
            var res = new List<object>();
            foreach (var w in list.Where(x => roles.ContainsKey(x.Id))) res.Add(await DtoAsync(db, w, roles[w.Id]));
            return Results.Ok(res);
        });

        /// Jetty 3's card details (it lives in AppState, not in Workspaces).
        g.MapGet("/j3", async (AppDbContext db, AccessService access, HttpContext http) =>
        {
            var role = await access.RoleInAsync(http.User, Ws.Jetty3);
            if (role == null) return Results.NotFound();
            var w = new Workspace { Id = Ws.Jetty3, Name = await AccessEndpoints.Jetty3TitleAsync(db), Icon = "arm" };
            return Results.Ok(await DtoAsync(db, w, role));
        });

        g.MapPost("", async (WorkspaceRequest req, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator can add a workspace" }, statusCode: 403);
            if (Check(req) is { } bad) return Results.BadRequest(new { message = bad });
            var me = http.User.Email();
            var w = new Workspace
            {
                Name = req.Name!.Trim(), Icon = req.Icon ?? "", Color = req.Color ?? 0,
                Definition = req.Definition?.GetRawText() ?? "{}",
                CreatedBy = me, CreatedByName = http.User.DisplayName(), UpdatedBy = me,
            };
            db.Workspaces.Add(w);
            foreach (var m in Modules.NewDefault) db.Modules.Add(new WorkspaceModule { WorkspaceId = w.Id, Module = m });
            var owner = (req.Owner ?? "").Trim().ToLowerInvariant();
            if (owner.Contains('@') && owner.Length <= 256 && owner != me)
            {
                if (!await db.Users.AnyAsync(x => x.Email == owner)) db.Users.Add(new AppUser { Email = owner, Role = Roles.Viewer, CreatedBy = me });
                db.Members.Add(new WorkspaceMember { WorkspaceId = w.Id, Email = owner, Role = WsRoles.Owner, UpdatedBy = me });
            }
            db.Audit.Add(new AuditEntry { Actor = me, ActorName = http.User.DisplayName(), WorkspaceId = w.Id, Action = "workspace.add", Detail = $"Created the workspace {w.Name}" + (owner.Contains('@') && owner != me ? $" · Owner {owner}" : "") });
            await db.SaveChangesAsync();
            return Results.Ok(await DtoAsync(db, w, WsRoles.Admin));
        });

        g.MapPut("/{id}", async (string id, WorkspaceRequest req, AppDbContext db, AccessService access, HttpContext http) =>
        {
            var w = await db.Workspaces.FirstOrDefaultAsync(x => x.Id == id);
            if (w == null) return Results.NotFound();
            if (!await access.AllowedAsync(http.User, id, "ws.1")) return Results.Json(new { message = "Only the workspace Owner or the administrator can change it" }, statusCode: 403);
            if (Check(req) is { } bad) return Results.BadRequest(new { message = bad });
            var me = http.User.Email();
            if (w.Name != req.Name!.Trim()) db.Audit.Add(new AuditEntry { Actor = me, ActorName = http.User.DisplayName(), WorkspaceId = id, Action = "workspace.rename", Detail = $"{w.Name}: renamed to {req.Name.Trim()}" });
            w.Name = req.Name.Trim();
            if (req.Icon != null) w.Icon = req.Icon;
            if (req.Color != null) w.Color = req.Color.Value;
            if (req.Definition is { } d) w.Definition = d.GetRawText();
            w.UpdatedAt = DateTime.UtcNow; w.UpdatedBy = me;
            await db.SaveChangesAsync();
            return Results.Ok(await DtoAsync(db, w, await access.RoleInAsync(http.User, id)));
        });

        g.MapDelete("/{id}", async (string id, AppDbContext db, AccessService access, HttpContext http) =>
        {
            var w = await db.Workspaces.FirstOrDefaultAsync(x => x.Id == id);
            if (w == null) return Results.NoContent();
            if (!await access.AllowedAsync(http.User, id, "ws.3")) return Results.Json(new { message = "Only the workspace Owner or the administrator can archive it" }, statusCode: 403);
            db.Workspaces.Remove(w);
            await db.Members.Where(x => x.WorkspaceId == id).ExecuteDeleteAsync();
            await db.GroupRoles.Where(x => x.WorkspaceId == id).ExecuteDeleteAsync();
            await db.Modules.Where(x => x.WorkspaceId == id).ExecuteDeleteAsync();
            await db.Permissions.Where(x => x.Scope == id).ExecuteDeleteAsync();
            // the workspace's data and history are kept (WorkspaceStates) so it can be restored by IT if needed
            db.Audit.Add(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), WorkspaceId = id, Action = "workspace.archive", Detail = $"Archived the workspace {w.Name}" });
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        // ---------- each workspace's own data (same contract as /api/state) ----------
        g.MapGet("/{id}/state", async (string id, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (id == Ws.Jetty3) return Results.Redirect("/api/state");
            if (!await access.CanReadAsync(http.User, id)) return Results.Json(new { message = "You don't have access to this workspace" }, statusCode: 403);
            var s = await db.WsStates.AsNoTracking().FirstOrDefaultAsync(x => x.WorkspaceId == id);
            http.Response.Headers["Cache-Control"] = "no-store";
            // A new workspace has no data yet: the app starts it from the set-up and saves with baseVersion 0.
            if (s == null) return Results.Ok(new { version = 0, updatedAt = (DateTime?)null, updatedBy = "", data = (object?)null });
            return Results.Ok(new { version = s.Version, updatedAt = s.UpdatedAt, updatedBy = s.UpdatedBy, data = AccessEndpoints.Raw(s.Json) });
        });

        g.MapGet("/{id}/state/version", async (string id, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.CanReadAsync(http.User, id)) return Results.Json(new { message = "Not allowed" }, statusCode: 403);
            var s = await db.WsStates.AsNoTracking().Where(x => x.WorkspaceId == id).Select(x => new { version = x.Version, updatedAt = x.UpdatedAt, updatedBy = x.UpdatedBy }).FirstOrDefaultAsync();
            return Results.Ok(s ?? new { version = 0, updatedAt = DateTime.MinValue, updatedBy = "" });
        });

        g.MapPut("/{id}/state", async (string id, SaveRequest req, bool? force, AppDbContext db, AccessService access, HttpContext http, IConfiguration cfg, NotifyQueue notify) =>
        {
            if (!await db.Workspaces.AnyAsync(x => x.Id == id)) return Results.NotFound();
            if (!await access.CanEditAsync(http.User, id)) return Results.Json(new { message = "View only" }, statusCode: 403);
            if (force == true && !await access.CanManageAsync(http.User, id)) return Results.Json(new { message = "Owner only" }, statusCode: 403);
            if (req.Data.ValueKind != JsonValueKind.Object) return Results.BadRequest(new { message = "Not a workspace document" });
            var node = JsonNode.Parse(req.Data.GetRawText())!.AsObject();
            node.Remove("access"); node.Remove("dirty");
            var json = node.ToJsonString();
            var maxMb = cfg.GetValue("State:MaxDocumentMB", 25);
            if (json.Length > maxMb * 1024L * 1024L) return Results.BadRequest(new { message = $"Document larger than {maxMb} MB" });
            var me = http.User.Email();
            var s = await db.WsStates.FirstOrDefaultAsync(x => x.WorkspaceId == id);
            var before = s?.Json ?? "{}";
            if (s == null)
            {
                if (req.BaseVersion != 0 && force != true) return Results.Json(new { version = 0, data = (object?)null }, statusCode: 409);
                s = new WorkspaceState { WorkspaceId = id, Json = json, Version = 1, UpdatedAt = DateTime.UtcNow, UpdatedBy = me };
                db.WsStates.Add(s);
            }
            else
            {
                if (force != true && req.BaseVersion != s.Version)
                    return Results.Json(new { version = s.Version, updatedAt = s.UpdatedAt, updatedBy = s.UpdatedBy, data = AccessEndpoints.Raw(s.Json) }, statusCode: 409);
                db.WsHistory.Add(new WorkspaceStateHistory { WorkspaceId = id, Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
                s.Json = json; s.Version++; s.UpdatedAt = DateTime.UtcNow; s.UpdatedBy = me;
            }
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                var latest = await db.WsStates.AsNoTracking().FirstOrDefaultAsync(x => x.WorkspaceId == id);
                return Results.Json(new { version = latest?.Version ?? 0, updatedAt = latest?.UpdatedAt, updatedBy = latest?.UpdatedBy, data = latest == null ? (object?)null : AccessEndpoints.Raw(latest.Json) }, statusCode: 409);
            }
            var keep = cfg.GetValue("State:KeepVersions", 500);
            var count = await db.WsHistory.CountAsync(x => x.WorkspaceId == id);
            if (count > keep)
            {
                var cutoff = await db.WsHistory.Where(x => x.WorkspaceId == id).OrderByDescending(x => x.Id).Skip(keep).Select(x => x.Id).FirstOrDefaultAsync();
                if (cutoff > 0) await db.WsHistory.Where(x => x.WorkspaceId == id && x.Id <= cutoff).ExecuteDeleteAsync();
            }
            notify.Enqueue(id, before, json, me); // "assigned to me" / "marked done" emails
            return Results.Ok(new { version = s.Version, updatedAt = s.UpdatedAt });
        });

        g.MapGet("/{id}/state/history", async (string id, int? take, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.AllowedAsync(http.User, id, "data.2")) return Results.Json(new { message = "Not allowed" }, statusCode: 403);
            return Results.Ok(await db.WsHistory.AsNoTracking().Where(x => x.WorkspaceId == id).OrderByDescending(x => x.Id).Take(Math.Clamp(take ?? 30, 1, 200))
                .Select(x => new { id = x.Id, version = x.Version, updatedAt = x.UpdatedAt, updatedBy = x.UpdatedBy, size = x.Json.Length }).ToListAsync());
        });

        g.MapPost("/{id}/state/history/{hid:long}/restore", async (string id, long hid, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.AllowedAsync(http.User, id, "ws.2")) return Results.Json(new { message = "Owner only" }, statusCode: 403);
            var h = await db.WsHistory.AsNoTracking().FirstOrDefaultAsync(x => x.Id == hid && x.WorkspaceId == id);
            var s = await db.WsStates.FirstOrDefaultAsync(x => x.WorkspaceId == id);
            if (h == null || s == null) return Results.NotFound();
            db.WsHistory.Add(new WorkspaceStateHistory { WorkspaceId = id, Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
            s.Json = h.Json; s.Version++; s.UpdatedAt = DateTime.UtcNow; s.UpdatedBy = http.User.Email();
            db.Audit.Add(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), WorkspaceId = id, Action = "state.restore", Detail = $"Restored version {h.Version}" });
            await db.SaveChangesAsync();
            return Results.Ok(new { version = s.Version });
        });
    }
}
