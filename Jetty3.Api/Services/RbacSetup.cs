using Jetty3.Api.Data;
using MongoDB.Driver;

namespace Jetty3.Api.Services;

/// <summary>Role-based access per workspace. Safe to run repeatedly against MongoDB.</summary>
public static class RbacSetup
{
    public static HashSet<string> AdminEmails(IConfiguration cfg)
    {
        var raw = (cfg["Access:Admin"] ?? "").Trim();
        if (raw.Length == 0) raw = (cfg["Access:InitialOwner"] ?? "").Trim();
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant()).Where(x => x.Contains('@')).ToHashSet();
    }

    public static HashSet<string> Listed(IConfiguration cfg)
    {
        var admins = AdminEmails(cfg);
        return (cfg["Access:RemoveUsers"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant()).Where(x => x.Contains('@') && !admins.Contains(x)).ToHashSet();
    }

    public static async Task RemoveListedAsync(MongoStore db, IConfiguration cfg, ILogger log)
    {
        var remove = Listed(cfg);
        if (remove.Count == 0) return;
        var users = await db.Users.Find(x => remove.Contains(x.Email)).ToListAsync();
        var members = await db.Members.Find(x => remove.Contains(x.Email)).ToListAsync();
        var prefs = await db.Prefs.Find(x => remove.Contains(x.Email)).ToListAsync();
        if (users.Count + members.Count + prefs.Count == 0) return;
        if (users.Count > 0) await db.Users.DeleteManyAsync(x => remove.Contains(x.Email));
        if (members.Count > 0) await db.Members.DeleteManyAsync(x => remove.Contains(x.Email));
        if (prefs.Count > 0) await db.Prefs.DeleteManyAsync(x => remove.Contains(x.Email));
        foreach (var e in users.Select(x => x.Email).Union(members.Select(x => x.Email)).Distinct())
            await db.InsertAuditAsync(new AuditEntry { Actor = "system", ActorName = "System", Action = "person.remove", Detail = $"Removed {e} (listed in Access:RemoveUsers)" });
        log.LogWarning("Removed {N} listed account(s) from the directory", users.Count);
    }

    public static async Task SyncConfiguredAdminAsync(MongoStore db, IConfiguration cfg, ILogger log)
    {
        var admins = AdminEmails(cfg);
        if (admins.Count == 0) return;
        var remove = Listed(cfg);
        foreach (var admin in admins)
        {
            if (remove.Contains(admin)) continue;
            var u = await db.Users.Find(x => x.Email == admin).FirstOrDefaultAsync();
            if (u is { IsAdmin: true }) continue;
            if (u != null)
            {
                u.IsAdmin = true;
                await db.UpsertUserAsync(u);
            }
            else
                await db.UpsertUserAsync(new AppUser { Email = admin, IsAdmin = true, Role = Roles.Owner, CreatedBy = "system" });
            log.LogWarning("Synced Access:Admin → IsAdmin for {Admin}", admin);
        }
    }

    /// <summary>Always ensure the default company groups exist (safe if already present).</summary>
    public static async Task EnsureDefaultGroupsAsync(MongoStore db, IConfiguration cfg)
    {
        var staff = cfg["Access:StaffDomains"] ?? "nlng.com,nsml.com";
        var contractors = cfg["Access:ContractorDomains"] ?? "";
        await db.Groups.ReplaceOneAsync(x => x.Id == "g-staff", new AccessGroup { Id = "g-staff", Name = "All Staff", Domains = staff, SortOrder = 0 }, new ReplaceOptions { IsUpsert = true });
        await db.Groups.ReplaceOneAsync(x => x.Id == "g-contractors", new AccessGroup { Id = "g-contractors", Name = "All contractors", Domains = contractors, SortOrder = 1 }, new ReplaceOptions { IsUpsert = true });
        var gr = new GroupRole { GroupId = "g-staff", WorkspaceId = Ws.Jetty3, Role = WsRoles.Viewer };
        gr.EnsureId();
        await db.GroupRoles.ReplaceOneAsync(x => x.Id == gr.Id, gr, new ReplaceOptions { IsUpsert = true });
    }

    /// <summary>
    /// Dry Run is on for Jetty 3 from the start. This switches it on once for a Jetty 3 that was set up before the module
    /// existed; the audit entry marks it done, so if an admin later switches Dry Run off it stays off.
    /// </summary>
    public static async Task EnableDryRunOnceAsync(MongoStore db, ILogger log)
    {
        const string done = "module.default.dry";
        if (await db.Audit.Find(x => x.Action == done).AnyAsync()) return;
        var id = WorkspaceModule.Key(Ws.Jetty3, "dry");
        await db.Modules.ReplaceOneAsync(x => x.Id == id,
            new WorkspaceModule { WorkspaceId = Ws.Jetty3, Module = "dry", Id = id }, new ReplaceOptions { IsUpsert = true });
        await db.InsertAuditAsync(new AuditEntry { Actor = "system", ActorName = "System", WorkspaceId = Ws.Jetty3, Action = done, Detail = "Dry Run switched on for Jetty 3 (on by default)" });
        log.LogInformation("Dry Run module switched on for Jetty 3");
    }

    /// <summary>
    /// Procedures is on by default. This switches it on once for every workspace that existed before that; the audit entry
    /// marks it done, so a workspace whose administrator later switches Procedures off keeps it off.
    /// </summary>
    public static async Task EnableProceduresOnceAsync(MongoStore db, ILogger log)
    {
        const string done = "module.default.proc";
        if (await db.Audit.Find(x => x.Action == done).AnyAsync()) return;
        var ids = (await db.Workspaces.Find(FilterDefinition<Workspace>.Empty).Project(x => x.Id).ToListAsync()).Prepend(Ws.Jetty3).Distinct().ToList();
        foreach (var ws in ids)
        {
            var id = WorkspaceModule.Key(ws, "proc");
            await db.Modules.ReplaceOneAsync(x => x.Id == id,
                new WorkspaceModule { WorkspaceId = ws, Module = "proc", Id = id }, new ReplaceOptions { IsUpsert = true });
        }
        await db.InsertAuditAsync(new AuditEntry { Actor = "system", ActorName = "System", WorkspaceId = Ws.Jetty3, Action = done, Detail = $"Procedures switched on for {ids.Count} workspace(s) (on by default)" });
        log.LogInformation("Procedures module switched on for {N} workspace(s)", ids.Count);
    }

    public static async Task InitAsync(MongoStore db, IConfiguration cfg, ILogger log)
    {
        if (await db.Groups.Find(FilterDefinition<AccessGroup>.Empty).AnyAsync())
        {
            await EnsureDefaultGroupsAsync(db, cfg);
            return;
        }
        var now = DateTime.UtcNow;
        var admins = AdminEmails(cfg);
        var remove = Listed(cfg);
        var users = (await db.Users.Find(FilterDefinition<AppUser>.Empty).ToListAsync()).Where(u => !remove.Contains(u.Email)).ToList();
        foreach (var u in users)
        {
            var makeAdmin = admins.Count > 0 ? admins.Contains(u.Email) : u.Role == Roles.Owner;
            if (makeAdmin)
            {
                u.IsAdmin = true;
                await db.UpsertUserAsync(u);
            }
            else
                await db.UpsertMemberAsync(new WorkspaceMember
                {
                    WorkspaceId = Ws.Jetty3,
                    Email = u.Email,
                    Role = u.Role is Roles.Owner or Roles.Editor ? WsRoles.Editor : WsRoles.Viewer,
                    UpdatedAt = now,
                    UpdatedBy = "migration",
                });
        }
        foreach (var admin in admins)
            if (users.All(x => x.Email != admin) && !await db.Users.Find(x => x.Email == admin).AnyAsync())
                await db.UpsertUserAsync(new AppUser { Email = admin, IsAdmin = true, Role = Roles.Owner, CreatedBy = "migration" });

        var owners = cfg.GetSection("Access:WorkspaceOwners").GetChildren()
            .ToDictionary(x => x.Key, x => (x.Value ?? "").Trim().ToLowerInvariant());
        var wss = await db.Workspaces.Find(FilterDefinition<Workspace>.Empty).ToListAsync();

        async Task Own(string ws, string email)
        {
            if (email.Length == 0) return;
            await db.UpsertMemberAsync(new WorkspaceMember { WorkspaceId = ws, Email = email, Role = WsRoles.Owner, UpdatedAt = now, UpdatedBy = "migration" });
            if (!await db.Users.Find(x => x.Email == email).AnyAsync())
                await db.UpsertUserAsync(new AppUser { Email = email, Role = Roles.Viewer, CreatedBy = "migration" });
        }
        await Own(Ws.Jetty3, owners.GetValueOrDefault(Ws.Jetty3, ""));
        foreach (var w in wss) await Own(w.Id, owners.GetValueOrDefault(w.Id, w.CreatedBy));

        foreach (var m in Modules.Jetty3Default)
            await db.Modules.ReplaceOneAsync(
                x => x.Id == WorkspaceModule.Key(Ws.Jetty3, m),
                new WorkspaceModule { WorkspaceId = Ws.Jetty3, Module = m, Id = WorkspaceModule.Key(Ws.Jetty3, m) },
                new ReplaceOptions { IsUpsert = true });
        foreach (var w in wss)
            foreach (var m in Modules.NewDefault)
                await db.Modules.ReplaceOneAsync(
                    x => x.Id == WorkspaceModule.Key(w.Id, m),
                    new WorkspaceModule { WorkspaceId = w.Id, Module = m, Id = WorkspaceModule.Key(w.Id, m) },
                    new ReplaceOptions { IsUpsert = true });

        await EnsureDefaultGroupsAsync(db, cfg);
        await db.InsertAuditAsync(new AuditEntry { Actor = "system", ActorName = "System", Action = "rbac.init", Detail = $"Per-workspace access set up from the existing editors list ({users.Count} people)" });
        log.LogWarning("Per-workspace access initialised: {N} people carried over", users.Count);
    }
}
