using System.Text.Json;
using System.Text.Json.Nodes;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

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
        owner = ownerName, ownerEmail, mods,
        // a custom role is sent as what it works like, with its own name beside it for display
        role = WsRoles.Effective(role) ?? role, roleName = WsRoles.NameOf(role),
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

    private static async Task<object> DtoAsync(MongoStore db, Workspace w, string? role)
    {
        var wsId = w.Id;
        var owner = (await db.Members.Find(x => x.WorkspaceId == wsId && x.Role == WsRoles.Owner).FirstOrDefaultAsync())?.Email ?? "";
        var name = owner.Length == 0 ? "" : PersonName.Clean((await db.Users.Find(x => x.Email == owner).FirstOrDefaultAsync())?.DisplayName);
        var mods = (await db.Modules.Find(x => x.WorkspaceId == wsId).ToListAsync()).Select(x => x.Module).ToList();
        return Dto(w, role, owner, string.IsNullOrWhiteSpace(name) ? (owner.Length > 0 ? AccessEndpoints.NameFromEmail(owner) : w.CreatedByName) : name, mods);
    }

    private static Task SaveModuleAsync(MongoStore db, WorkspaceModule m)
    {
        m.EnsureId();
        return db.Modules.ReplaceOneAsync(x => x.Id == m.Id, m, new ReplaceOptions { IsUpsert = true });
    }

    public static void MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/workspaces").RequireAuthorization();

        /// Jetty 3 (id "j3") is included first when the person can see it, with name, role, Owner and modules.
        g.MapGet("", async (MongoStore db, AccessService access, HttpContext http) =>
        {
            var roles = await access.RolesAsync(http.User);
            var list = await db.Workspaces.Find(FilterDefinition<Workspace>.Empty).SortBy(x => x.CreatedAt).ToListAsync();
            var res = new List<object>();
            foreach (var w in list.Where(x => roles.ContainsKey(x.Id))) res.Add(await DtoAsync(db, w, roles[w.Id]));
            return Results.Ok(res);
        });

        /// Jetty 3's card details (it lives in AppState, not in Workspaces).
        g.MapGet("/j3", async (MongoStore db, AccessService access, HttpContext http) =>
        {
            var role = await access.RoleInAsync(http.User, Ws.Jetty3);
            if (role == null) return Results.NotFound();
            var w = new Workspace { Id = Ws.Jetty3, Name = await AccessEndpoints.Jetty3TitleAsync(db), Icon = "arm" };
            return Results.Ok(await DtoAsync(db, w, role));
        });

        g.MapPost("", async (WorkspaceRequest req, MongoStore db, AccessService access, HttpContext http) =>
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
            await db.Workspaces.InsertOneAsync(w);
            foreach (var m in Modules.NewDefault) await SaveModuleAsync(db, new WorkspaceModule { WorkspaceId = w.Id, Module = m });
            var owner = (req.Owner ?? "").Trim().ToLowerInvariant();
            if (owner.Contains('@') && owner.Length <= 256 && owner != me)
            {
                if (!await db.Users.Find(x => x.Email == owner).AnyAsync()) await db.UpsertUserAsync(new AppUser { Email = owner, Role = Roles.Viewer, CreatedBy = me });
                await db.UpsertMemberAsync(new WorkspaceMember { WorkspaceId = w.Id, Email = owner, Role = WsRoles.Owner, UpdatedBy = me });
            }
            await db.InsertAuditAsync(new AuditEntry { Actor = me, ActorName = http.User.DisplayName(), WorkspaceId = w.Id, Action = "workspace.add", Detail = $"Created the workspace {w.Name}" + (owner.Contains('@') && owner != me ? $" · Owner {owner}" : "") });
            return Results.Ok(await DtoAsync(db, w, WsRoles.Admin));
        });

        g.MapPut("/{id}", async (string id, WorkspaceRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var w = await db.Workspaces.Find(x => x.Id == id).FirstOrDefaultAsync();
            if (w == null) return Results.NotFound();
            if (!await access.AllowedAsync(http.User, id, "ws.1")) return Results.Json(new { message = "Only the workspace Owner or the administrator can change it" }, statusCode: 403);
            if (Check(req) is { } bad) return Results.BadRequest(new { message = bad });
            var me = http.User.Email();
            if (w.Name != req.Name!.Trim()) await db.InsertAuditAsync(new AuditEntry { Actor = me, ActorName = http.User.DisplayName(), WorkspaceId = id, Action = "workspace.rename", Detail = $"{w.Name}: renamed to {req.Name.Trim()}" });
            w.Name = req.Name.Trim();
            if (req.Icon != null) w.Icon = req.Icon;
            if (req.Color != null) w.Color = req.Color.Value;
            if (req.Definition is { } d) w.Definition = d.GetRawText();
            w.UpdatedAt = DateTime.UtcNow; w.UpdatedBy = me;
            await db.Workspaces.ReplaceOneAsync(x => x.Id == id, w);
            return Results.Ok(await DtoAsync(db, w, await access.RoleInAsync(http.User, id)));
        });

        g.MapDelete("/{id}", async (string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            var w = await db.Workspaces.Find(x => x.Id == id).FirstOrDefaultAsync();
            if (w == null) return Results.NoContent();
            if (!await access.AllowedAsync(http.User, id, "ws.3")) return Results.Json(new { message = "Only the workspace Owner or the administrator can archive it" }, statusCode: 403);
            await db.Workspaces.DeleteOneAsync(x => x.Id == id);
            await db.Members.DeleteManyAsync(x => x.WorkspaceId == id);
            await db.GroupRoles.DeleteManyAsync(x => x.WorkspaceId == id);
            await db.Modules.DeleteManyAsync(x => x.WorkspaceId == id);
            await db.Permissions.DeleteManyAsync(x => x.Scope == id);
            // the workspace's data and history are kept (WorkspaceStates) so it can be restored by IT if needed
            await db.InsertAuditAsync(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), WorkspaceId = id, Action = "workspace.archive", Detail = $"Archived the workspace {w.Name}" });
            return Results.NoContent();
        });

        // ---------- each workspace's own data (same contract as /api/state) ----------
        g.MapGet("/{id}/state", async (string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (id == Ws.Jetty3) return Results.Redirect("/api/state");
            if (!await access.CanReadAsync(http.User, id)) return Results.Json(new { message = "You don't have access to this workspace" }, statusCode: 403);
            var s = await db.WsStates.Find(x => x.WorkspaceId == id).FirstOrDefaultAsync();
            http.Response.Headers["Cache-Control"] = "no-store";
            // A new workspace has no data yet: the app starts it from the set-up and saves with baseVersion 0.
            if (s == null) return Results.Ok(new { version = 0, updatedAt = (DateTime?)null, updatedBy = "", data = (object?)null });
            return Results.Ok(new { version = s.Version, updatedAt = s.UpdatedAt, updatedBy = s.UpdatedBy, data = AccessEndpoints.Raw(s.Json) });
        });

        // the people directory for the app's people pickers: everyone with an account (not suspended), for anyone who can open
        // the workspace. Tidy name ("Oliver Arinze"), position code and department only, no emails.
        g.MapGet("/{id}/directory", async (string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.CanReadAsync(http.User, id)) return Results.Json(new { message = "You don't have access to this workspace" }, statusCode: 403);
            var users = await db.Users.Find(x => x.Status != "suspended").Project(x => new { x.RefInd, x.DisplayName, x.Email, x.Department }).ToListAsync();
            users.RemoveAll(x => TestAccounts.IsTest(x.Email)); // the Procedures test accounts (§6) aren't in the people pickers
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(users
                .Select(p => { var (n, r) = PersonName.Tidy(p.DisplayName); var code = (p.RefInd ?? "").Trim().ToUpperInvariant();
                    return new { n = n.Length > 0 ? n : AccessEndpoints.NameFromEmail(p.Email ?? ""), @ref = code.Length > 0 ? code : r, d = p.Department ?? "" }; })
                .Where(p => p.n.Length > 0)
                .GroupBy(p => System.Text.RegularExpressions.Regex.Replace(p.n, @"\s+", " ").ToUpperInvariant()).Select(x => x.First())
                .OrderBy(p => p.n, StringComparer.OrdinalIgnoreCase));
        });

        g.MapGet("/{id}/state/version", async (string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.CanReadAsync(http.User, id)) return Results.Json(new { message = "Not allowed" }, statusCode: 403);
            var s = await db.WsStates.Find(x => x.WorkspaceId == id).Project(x => new { x.Version, x.UpdatedAt, x.UpdatedBy }).FirstOrDefaultAsync(); // not the document
            return Results.Ok(s == null ? new { version = 0, updatedAt = DateTime.MinValue, updatedBy = "" } : new { version = s.Version, updatedAt = s.UpdatedAt, updatedBy = s.UpdatedBy });
        });

        g.MapPut("/{id}/state", async (string id, SaveRequest req, bool? force, MongoStore db, AccessService access, HttpContext http, IConfiguration cfg, NotifyQueue notify, ILoggerFactory lf) =>
        {
            if (!await db.Workspaces.Find(x => x.Id == id).AnyAsync()) return Results.NotFound();
            if (!await access.CanEditAsync(http.User, id)) return Results.Json(new { message = "View only" }, statusCode: 403);
            if (force == true && !await access.CanManageAsync(http.User, id)) return Results.Json(new { message = "Owner only" }, statusCode: 403);
            if (req.Data.ValueKind != JsonValueKind.Object) return Results.BadRequest(new { message = "Not a workspace document" });
            var node = JsonNode.Parse(req.Data.GetRawText())!.AsObject();
            node.Remove("access"); node.Remove("dirty");
            var json = node.ToJsonString();
            var maxMb = cfg.GetValue("State:MaxDocumentMB", 25);
            if (json.Length > maxMb * 1024L * 1024L) return Results.BadRequest(new { message = $"Document larger than {maxMb} MB" });
            var me = http.User.Email();
            var s = await db.WsStates.Find(x => x.WorkspaceId == id).FirstOrDefaultAsync();
            var before = s?.Json ?? "{}";
            WorkspaceState? saved;
            if (s == null)
            {
                if (req.BaseVersion != 0 && force != true) return Results.Json(new { version = 0, data = (object?)null }, statusCode: 409);
                saved = new WorkspaceState { WorkspaceId = id, Json = json, Version = 1, UpdatedAt = DateTime.UtcNow, UpdatedBy = me };
                try { await db.WsStates.InsertOneAsync(saved); }
                catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey) { saved = null; }
            }
            else
            {
                if (force != true && req.BaseVersion != s.Version)
                    return Results.Json(new { version = s.Version, updatedAt = s.UpdatedAt, updatedBy = s.UpdatedBy, data = AccessEndpoints.Raw(s.Json) }, statusCode: 409);
                saved = await db.SaveWsStateIfVersionAsync(id, s.Version, json, me);
                if (saved != null) await db.InsertWsHistoryAsync(new WorkspaceStateHistory { WorkspaceId = id, Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
            }
            if (saved == null)
            {
                // someone else saved first
                var latest = await db.WsStates.Find(x => x.WorkspaceId == id).FirstOrDefaultAsync();
                return Results.Json(new { version = latest?.Version ?? 0, updatedAt = latest?.UpdatedAt, updatedBy = latest?.UpdatedBy, data = latest == null ? (object?)null : AccessEndpoints.Raw(latest.Json) }, statusCode: 409);
            }
            var keep = cfg.GetValue("State:KeepVersions", 500);
            var count = await db.WsHistory.CountDocumentsAsync(x => x.WorkspaceId == id);
            if (count > keep)
            {
                var cutoff = await db.WsHistory.Find(x => x.WorkspaceId == id).SortByDescending(x => x.Id).Skip(keep).Project(x => x.Id).FirstOrDefaultAsync();
                if (cutoff > 0) await db.WsHistory.DeleteManyAsync(x => x.WorkspaceId == id && x.Id <= cutoff);
            }
            // log only: did a Contributor change something their role doesn't allow? (see EditAudit)
            await EditAudit.CheckAsync(id, before, json, http.User, access, lf.CreateLogger("EditAudit"));
            notify.Enqueue(id, before, json, me); // "assigned to me" / "marked done" emails
            return Results.Ok(new { version = saved.Version, updatedAt = saved.UpdatedAt });
        });

        g.MapGet("/{id}/state/history", async (string id, int? take, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.AllowedAsync(http.User, id, "data.2")) return Results.Json(new { message = "Not allowed" }, statusCode: 403);
            return Results.Ok(await db.WsHistory.Find(x => x.WorkspaceId == id).SortByDescending(x => x.Id).Limit(Math.Clamp(take ?? 30, 1, 200))
                .Project(x => new { id = x.Id, version = x.Version, updatedAt = x.UpdatedAt, updatedBy = x.UpdatedBy, size = x.Json.Length }).ToListAsync());
        });

        g.MapPost("/{id}/state/history/{hid:long}/restore", async (string id, long hid, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.AllowedAsync(http.User, id, "ws.2")) return Results.Json(new { message = "Owner only" }, statusCode: 403);
            var h = await db.WsHistory.Find(x => x.Id == hid && x.WorkspaceId == id).FirstOrDefaultAsync();
            var s = await db.WsStates.Find(x => x.WorkspaceId == id).FirstOrDefaultAsync();
            if (h == null || s == null) return Results.NotFound();
            var saved = await db.SaveWsStateIfVersionAsync(id, s.Version, h.Json, http.User.Email());
            if (saved == null) return Results.Conflict(new { message = "The workspace changed while restoring; try again" });
            await db.InsertWsHistoryAsync(new WorkspaceStateHistory { WorkspaceId = id, Version = s.Version, Json = s.Json, UpdatedAt = s.UpdatedAt, UpdatedBy = s.UpdatedBy });
            await db.InsertAuditAsync(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), WorkspaceId = id, Action = "state.restore", Detail = $"Restored version {h.Version}" });
            return Results.Ok(new { version = saved.Version });
        });
    }
}
