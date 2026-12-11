using System.Security.Claims;
using Jetty3.Api.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Services;

/// <summary>Built-in permission defaults, in the same order as Settings › Roles &amp; permissions.
/// Values are for Owner, Editor, Contributor, Viewer, Signatory. Changes are stored in RolePermissions.</summary>
public static class PermissionCatalog
{
    public record Perm(string Key, string Group, string Label, bool[] Defaults);
    private static bool[] B(params int[] v) => v.Select(x => x == 1).ToArray();
    public static readonly Perm[] All =
    {
        new("cadence.0", "Cadence board", "See the board", B(1,1,1,1,1)),
        new("cadence.1", "Cadence board", "Add actions", B(1,1,1,0,0)),
        new("cadence.2", "Cadence board", "Update actions assigned to them", B(1,1,1,1,1)),
        new("cadence.3", "Cadence board", "Edit actions they created", B(1,1,1,0,0)),
        new("cadence.4", "Cadence board", "Edit or move anyone's actions", B(1,1,0,0,0)),
        new("cadence.5", "Cadence board", "Delete actions", B(1,1,0,0,0)),
        new("risk.0", "Risk", "See the register", B(1,1,1,1,1)),
        new("risk.1", "Risk", "Add risks", B(1,1,1,0,0)),
        new("risk.2", "Risk", "Update risks assigned to them", B(1,1,1,1,1)),
        new("risk.3", "Risk", "Edit risks they created", B(1,1,1,0,0)),
        new("risk.4", "Risk", "Edit anyone's risks", B(1,1,0,0,0)),
        new("schedule.0", "Schedule", "See", B(1,1,1,1,1)),
        new("schedule.1", "Schedule", "Edit activities and links", B(1,1,0,0,0)),
        new("cool.0", "Cooldown", "See temperatures and trends", B(1,1,1,1,1)),
        new("cool.1", "Cooldown", "Enter readings", B(1,1,1,0,0)),
        new("cool.2", "Cooldown", "Edit limits and history", B(1,1,0,0,0)),
        new("org.0", "Organization, Strategy, WEFS, Documents", "See", B(1,1,1,1,1)),
        new("org.1", "Organization, Strategy, WEFS, Documents", "Edit", B(1,1,0,0,0)),
        new("cert.0", "ORA certificates", "See certificates", B(1,1,1,1,1)),
        new("cert.1", "ORA certificates", "Prepare and submit", B(1,1,1,0,0)),
        new("cert.2", "ORA certificates", "Sign", B(0,0,0,0,1)),
        new("cert.3", "ORA certificates", "Reject or return", B(1,0,0,0,1)),
        new("data.0", "Data", "Export to Excel or PDF", B(1,1,1,1,0)),
        new("data.1", "Data", "Import data", B(1,1,0,0,0)),
        new("data.2", "Data", "See version history", B(1,1,0,0,0)),
        new("ws.0", "Manage the workspace", "Add and remove people, set their roles", B(1,0,0,0,0)),
        new("ws.1", "Manage the workspace", "Switch modules on or off, workspace settings", B(1,0,0,0,0)),
        new("ws.2", "Manage the workspace", "Restore an earlier version", B(1,0,0,0,0)),
        new("ws.3", "Manage the workspace", "Archive the workspace", B(1,0,0,0,0)),
    };
    public static readonly Dictionary<string, Perm> ByKey = All.ToDictionary(x => x.Key);
    /// <summary>Owners always manage their own workspace: these can't be switched off for the Owner.</summary>
    public static bool Locked(string key, string role) => role == WsRoles.Owner && key.StartsWith("ws.");
    public static bool Default(string key, string role)
    {
        if (!ByKey.TryGetValue(key, out var p)) return false;
        var i = Array.IndexOf(WsRoles.All, role);
        return i >= 0 && p.Defaults[i];
    }
}

public static class Modules
{
    public static readonly string[] All = { "cadence", "org", "strategy", "wefs", "schedule", "risk", "docs", "cool", "cert" };
    public static readonly string[] Jetty3Default = { "cadence", "org", "strategy", "wefs", "schedule", "risk", "docs", "cool" };
    public static readonly string[] NewDefault = { "cadence", "org", "strategy", "wefs", "schedule", "risk", "docs" };
}

/// <summary>Who may do what, per workspace.
/// Resolution: Admin (app-wide) → the person's role in the workspace → their company group's role → no access.
/// Suspended people have no access. Everything is read fresh per request (no cache), so changes apply at once.</summary>
public class AccessService(AppDbContext db, IConfiguration cfg, ILogger<AccessService> log)
{
    private static readonly PasswordHasher<AppUser> Hasher = new();
    private readonly Dictionary<string, AppUser?> _users = new();

    public static string Domain(string email) { var i = email.LastIndexOf('@'); return i < 0 ? "" : email[(i + 1)..]; }
    public static bool DomainMatches(string email, string domainsCsv)
    {
        var d = Domain(email);
        return d.Length > 0 && domainsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(x => d == x.ToLowerInvariant() || d.EndsWith("." + x.ToLowerInvariant()));
    }

    private async Task<AppUser?> UserAsync(string email)
    {
        if (_users.TryGetValue(email, out var u)) return u;
        u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Email == email);
        _users[email] = u; return u;
    }

    public async Task<bool> IsAdminAsync(ClaimsPrincipal user)
    {
        var email = user.Email(); if (email.Length == 0) return false;
        await EnsureAdminAsync(user);
        var u = await UserAsync(email);
        return u is { IsAdmin: true } && u.Status != "suspended";
    }

    /// <summary>The person's effective role in a workspace, or null for no access.</summary>
    public async Task<string?> RoleInAsync(ClaimsPrincipal user, string workspaceId) => (await RolesAsync(user)).GetValueOrDefault(workspaceId);

    /// <summary>Effective role in every workspace the person can see (Admin sees all).</summary>
    public async Task<Dictionary<string, string>> RolesAsync(ClaimsPrincipal user)
    {
        var email = user.Email(); var res = new Dictionary<string, string>();
        if (email.Length == 0) return res;
        await EnsureAdminAsync(user);
        var u = await UserAsync(email);
        if (u?.Status == "suspended" || (u?.AccessEnds is { } end && end.Date < DateTime.UtcNow.Date)) return res;
        var all = await db.Workspaces.AsNoTracking().Select(x => x.Id).ToListAsync();
        all.Insert(0, Ws.Jetty3);
        if (u is { IsAdmin: true }) { foreach (var w in all) res[w] = WsRoles.Admin; return res; }
        var groups = await db.Groups.AsNoTracking().OrderBy(x => x.SortOrder).ToListAsync();
        var mine = groups.Where(g => DomainMatches(email, g.Domains)).Select(g => g.Id).ToList();
        if (mine.Count > 0)
            foreach (var gr in await db.GroupRoles.AsNoTracking().Where(x => mine.Contains(x.GroupId)).ToListAsync())
                if (all.Contains(gr.WorkspaceId) && (!res.TryGetValue(gr.WorkspaceId, out var cur) || Rank(gr.Role) > Rank(cur))) res[gr.WorkspaceId] = gr.Role;
        foreach (var m in await db.Members.AsNoTracking().Where(x => x.Email == email).ToListAsync())
            if (all.Contains(m.WorkspaceId)) res[m.WorkspaceId] = m.Role; // a role set for the person beats the group's
        return res;
    }
    private static int Rank(string r) => r switch { WsRoles.Owner => 5, WsRoles.Editor => 4, WsRoles.Contributor => 3, WsRoles.Signatory => 2, WsRoles.Viewer => 1, _ => 0 };

    public async Task<bool> CanReadAsync(ClaimsPrincipal user, string ws) => await RoleInAsync(user, ws) != null;
    public async Task<bool> CanEditAsync(ClaimsPrincipal user, string ws) => WsRoles.CanWrite(await RoleInAsync(user, ws));
    public async Task<bool> CanManageAsync(ClaimsPrincipal user, string ws) => WsRoles.CanManage(await RoleInAsync(user, ws));

    /// <summary>Effective permission for a role in a workspace: workspace override → all-workspace setting → built-in default.</summary>
    public async Task<bool> AllowedAsync(string? role, string ws, string key)
    {
        if (role == null) return false;
        if (role == WsRoles.Admin || PermissionCatalog.Locked(key, role)) return true;
        var rows = await db.Permissions.AsNoTracking().Where(x => x.Role == role && x.Permission == key && (x.Scope == ws || x.Scope == "*")).ToListAsync();
        var o = rows.FirstOrDefault(x => x.Scope == ws) ?? rows.FirstOrDefault(x => x.Scope == "*");
        return o?.Allowed ?? PermissionCatalog.Default(key, role);
    }
    public async Task<bool> AllowedAsync(ClaimsPrincipal user, string ws, string key) => await AllowedAsync(await RoleInAsync(user, ws), ws, key);

    // ---- legacy helpers (Jetty 3 document, Editors & access) ----
    public async Task<string> RoleOfAsync(ClaimsPrincipal user)
    {
        var r = await RoleInAsync(user, Ws.Jetty3);
        return r is WsRoles.Admin or WsRoles.Owner ? Roles.Owner : WsRoles.CanWrite(r) ? Roles.Editor : Roles.Viewer;
    }
    public Task<bool> CanEditAsync(ClaimsPrincipal user) => CanEditAsync(user, Ws.Jetty3);
    public Task<bool> IsOwnerAsync(ClaimsPrincipal user) => CanManageAsync(user, Ws.Jetty3);
    public Task EnsureOwnerAsync(ClaimsPrincipal? user = null) => EnsureAdminAsync(user);

    /// <summary>There is always an administrator. Every Access:Admin email (comma-separated) is promoted on every check
    /// so configured admins are not stuck as Viewer if RBAC already initialised with someone else.
    /// If none are set, the first NLNG single sign-on user becomes the administrator.</summary>
    public async Task EnsureAdminAsync(ClaimsPrincipal? user = null)
    {
        var admins = RbacSetup.AdminEmails(cfg);
        if (admins.Count == 0 && user != null && user.AuthType() != "local")
        {
            var fallback = user.Email();
            if (fallback.Length > 0) admins.Add(fallback);
        }
        if (admins.Count == 0)
        {
            if (await db.Users.AnyAsync(x => x.IsAdmin)) return;
            return;
        }

        var changed = false;
        foreach (var initial in admins)
        {
            var existing = await db.Users.FirstOrDefaultAsync(x => x.Email == initial);
            if (existing is { IsAdmin: true }) continue;
            if (existing != null) existing.IsAdmin = true;
            else db.Users.Add(new AppUser { Email = initial, IsAdmin = true, Role = Roles.Owner, CreatedBy = "system" });
            _users.Remove(initial);
            changed = true;
            log.LogWarning("Administrator set to {Admin}", initial);
        }
        if (!changed) return;
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); }
    }

    /// <summary>Keeps the directory in step with NLNG sign-in: the name and last sign-in are refreshed every time someone opens the app.</summary>
    public async Task TouchAsync(ClaimsPrincipal user)
    {
        var email = user.Email(); if (email.Length == 0) return;
        var name = user.DisplayName();
        var dept = (user.FindFirstValue("department") ?? "").Trim();
        var refInd = (user.FindFirstValue("ref_ind") ?? "").Trim();
        var u = await db.Users.FirstOrDefaultAsync(x => x.Email == email);
        if (u == null) db.Users.Add(new AppUser { Email = email, DisplayName = name == email ? "" : name, Department = dept, RefInd = refInd, Role = Roles.Viewer, CreatedBy = "sign-in", LastSeenAt = DateTime.UtcNow });
        else
        {
            // full name, ref indicator and department follow NLNG sign-in; a department the administrator corrected is kept
            if (name != email && !string.IsNullOrWhiteSpace(name) && u.DisplayName != name) u.DisplayName = name;
            if (refInd.Length > 0) u.RefInd = refInd;
            if (dept.Length > 0 && !u.DepartmentByAdmin) u.Department = dept;
            u.LastSeenAt = DateTime.UtcNow;
        }
        try { await db.SaveChangesAsync(); } catch (DbUpdateException) { db.ChangeTracker.Clear(); }
        _users.Remove(email);
    }

    public async Task AuditAsync(ClaimsPrincipal user, string? ws, string action, string detail)
    {
        db.Audit.Add(new AuditEntry { Actor = user.Email(), ActorName = user.DisplayName(), WorkspaceId = ws, Action = action, Detail = detail.Length > 2000 ? detail[..2000] : detail });
        await db.SaveChangesAsync();
    }

    public string HashPassword(AppUser u, string password) => Hasher.HashPassword(u, password);

    /// <summary>Partner sign-in with lock-out after repeated failures.</summary>
    public async Task<AppUser?> VerifyLocalAsync(string email, string password)
    {
        email = email.Trim().ToLowerInvariant();
        var u = await db.Users.FirstOrDefaultAsync(x => x.Email == email && x.IsLocal);
        if (u == null || u.PasswordHash == null || u.Status == "suspended") return null;
        if (u.LockedUntil > DateTime.UtcNow) return null;
        var ok = Hasher.VerifyHashedPassword(u, u.PasswordHash, password);
        if (ok == PasswordVerificationResult.Failed)
        {
            u.FailedLogins++;
            if (u.FailedLogins >= 5) { u.LockedUntil = DateTime.UtcNow.AddMinutes(15); u.FailedLogins = 0; }
            await db.SaveChangesAsync();
            return null;
        }
        if (ok == PasswordVerificationResult.SuccessRehashNeeded) u.PasswordHash = Hasher.HashPassword(u, password);
        u.FailedLogins = 0; u.LockedUntil = null;
        await db.SaveChangesAsync();
        return u;
    }
}
