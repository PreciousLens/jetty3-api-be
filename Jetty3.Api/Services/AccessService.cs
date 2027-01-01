using System.Security.Claims;
using Jetty3.Api.Data;
using Microsoft.AspNetCore.Identity;
using MongoDB.Driver;

namespace Jetty3.Api.Services;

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
        new("dry.0", "Dry Run", "See the checklist", B(1,1,1,1,1)),
        new("dry.1", "Dry Run", "Update checks assigned to them", B(1,1,1,1,1)),
        new("dry.2", "Dry Run", "Update any check's status", B(1,1,0,0,0)),
        new("dry.3", "Dry Run", "Add, edit and delete checks", B(1,1,0,0,0)),
        // Procedures (order of roles: Owner, Editor, Contributor, Viewer, Signatory)
        new("proc.see", "Procedures", "See approved procedures and their runs", B(1,1,1,1,1)),
        new("proc.perform", "Procedures", "Do and sign off steps assigned to them, comment", B(1,1,1,0,0)),
        new("proc.verify", "Procedures", "Answer deviations and do independent checks", B(1,1,0,0,0)),
        new("proc.redo", "Procedures", "Redo a signed-off step (with a reason)", B(1,1,0,0,0)),
        new("proc.release", "Procedures", "Start runs and release hold points", B(1,0,0,0,0)),
        new("proc.closeout", "Procedures", "Close out a completed run", B(1,0,0,0,0)),
        new("proc.write", "Procedures", "Write and import procedures", B(1,0,0,0,0)),
        new("proc.own", "Procedures", "Own procedures: suggestions, reviews, retire", B(1,0,0,0,0)),
        new("proc.review", "Procedures", "Review procedures", B(1,1,0,0,1)),
        new("proc.approve", "Procedures", "Approve procedures", B(1,0,0,0,1)),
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
    public static bool Locked(string key, string role) => role == WsRoles.Owner && key.StartsWith("ws.");
    public static bool Default(string key, string role)
    {
        if (!ByKey.TryGetValue(key, out var p)) return false;
        var i = Array.IndexOf(WsRoles.All, WsRoles.Effective(role)); // a custom role starts from its base's defaults
        return i >= 0 && p.Defaults[i];
    }
}

public static class Modules
{
    /// <summary>"proc" (Procedures) is on by default; an administrator can switch it off for a workspace in Settings.</summary>
    public static readonly string[] All = { "cadence", "org", "strategy", "wefs", "schedule", "risk", "docs", "dry", "cool", "cert", "proc" };
    public static readonly string[] Jetty3Default = { "cadence", "org", "strategy", "wefs", "schedule", "risk", "docs", "dry", "cool", "proc" };
    public static readonly string[] NewDefault = { "cadence", "org", "strategy", "wefs", "schedule", "risk", "docs", "proc" };
}

public class AccessService(MongoStore db, IConfiguration cfg, ILogger<AccessService> log)
{
    private static readonly PasswordHasher<AppUser> Hasher = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AppUser?> _users = new(); // /api/me reads it from two tasks at once
    /// <summary>Configured administrators already confirmed as administrators since the server started: checked once, not on
    /// every request (1 Jan, speed). The start-up sync (RbacSetup) sets them too.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ConfirmedAdmins = new(StringComparer.OrdinalIgnoreCase);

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
        u = await db.Users.Find(x => x.Email == email).FirstOrDefaultAsync();
        _users[email] = u; return u;
    }

    /// <summary>The person's directory row, read once per request (shared with the access checks).</summary>
    public Task<AppUser?> CachedUserAsync(string email) => UserAsync(email);

    public async Task<bool> IsAdminAsync(ClaimsPrincipal user)
    {
        var email = user.Email(); if (email.Length == 0) return false;
        await EnsureAdminAsync(user);
        var u = await UserAsync(email);
        return u is { IsAdmin: true } && u.Status != "suspended";
    }

    /// <summary>Procedures stays with administrators until it is opened to everyone: the setting Procedures:OpenToAll=true
    /// (off unless set). Agreed 28 Dec: hidden from live users until Daniel approves it. The test accounts (§6) count too: only
    /// an administrator can be signed in as one.</summary>
    public async Task<bool> ProceduresOpenAsync(ClaimsPrincipal user) => cfg.GetValue<bool>("Procedures:OpenToAll") || TestAccounts.IsTest(user.Email()) || await IsAdminAsync(user);

    public async Task<string?> RoleInAsync(ClaimsPrincipal user, string workspaceId) => (await RolesAsync(user)).GetValueOrDefault(workspaceId);

    public async Task<Dictionary<string, string>> RolesAsync(ClaimsPrincipal user)
    {
        var email = user.Email(); var res = new Dictionary<string, string>();
        if (email.Length == 0) return res;
        await EnsureAdminAsync(user);
        if (!WsRoles.CustomLoaded) await db.LoadCustomRolesAsync();
        var u = await UserAsync(email);
        if (u?.Status == "suspended" || (u?.AccessEnds is { } end && end.Date < DateTime.UtcNow.Date)) return res;
        var all = await db.Workspaces.Find(FilterDefinition<Workspace>.Empty).Project(x => x.Id).ToListAsync();
        all.Insert(0, Ws.Jetty3);
        if (u is { IsAdmin: true }) { foreach (var w in all) res[w] = WsRoles.Admin; return res; }
        var groups = await db.Groups.Find(FilterDefinition<AccessGroup>.Empty).SortBy(x => x.SortOrder).ToListAsync();
        var mine = groups.Where(g => DomainMatches(email, g.Domains)).Select(g => g.Id).ToList();
        if (mine.Count > 0)
            foreach (var gr in await db.GroupRoles.Find(x => mine.Contains(x.GroupId)).ToListAsync())
                if (all.Contains(gr.WorkspaceId) && (!res.TryGetValue(gr.WorkspaceId, out var cur) || Rank(gr.Role) > Rank(cur))) res[gr.WorkspaceId] = gr.Role;
        foreach (var m in await db.Members.Find(x => x.Email == email).ToListAsync())
            if (all.Contains(m.WorkspaceId)) res[m.WorkspaceId] = m.Role;
        return res;
    }
    private static int Rank(string r) => r switch { WsRoles.Owner => 5, WsRoles.Editor => 4, WsRoles.Contributor => 3, WsRoles.Signatory => 2, WsRoles.Viewer => 1, _ => 0 };

    public async Task<bool> CanReadAsync(ClaimsPrincipal user, string ws) => await RoleInAsync(user, ws) != null;
    public async Task<bool> CanEditAsync(ClaimsPrincipal user, string ws) => WsRoles.CanWrite(await RoleInAsync(user, ws));
    public async Task<bool> CanManageAsync(ClaimsPrincipal user, string ws) => WsRoles.CanManage(await RoleInAsync(user, ws));

    public async Task<bool> AllowedAsync(string? role, string ws, string key)
    {
        if (role == null) return false;
        if (role == WsRoles.Admin || PermissionCatalog.Locked(key, role)) return true;
        var rows = await db.Permissions.Find(x => x.Role == role && x.Permission == key && (x.Scope == ws || x.Scope == "*")).ToListAsync();
        var o = rows.FirstOrDefault(x => x.Scope == ws) ?? rows.FirstOrDefault(x => x.Scope == "*");
        return o?.Allowed ?? PermissionCatalog.Default(key, role);
    }
    public async Task<bool> AllowedAsync(ClaimsPrincipal user, string ws, string key) => await AllowedAsync(await RoleInAsync(user, ws), ws, key);

    public async Task<string> RoleOfAsync(ClaimsPrincipal user)
    {
        var r = await RoleInAsync(user, Ws.Jetty3);
        return r is WsRoles.Admin or WsRoles.Owner ? Roles.Owner : WsRoles.CanWrite(r) ? Roles.Editor : Roles.Viewer;
    }
    public Task<bool> CanEditAsync(ClaimsPrincipal user) => CanEditAsync(user, Ws.Jetty3);
    public Task<bool> IsOwnerAsync(ClaimsPrincipal user) => CanManageAsync(user, Ws.Jetty3);
    public Task EnsureOwnerAsync(ClaimsPrincipal? user = null) => EnsureAdminAsync(user);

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
            if (await db.Users.Find(x => x.IsAdmin).AnyAsync()) return;
            return;
        }

        foreach (var initial in admins)
        {
            if (ConfirmedAdmins.ContainsKey(initial)) continue;
            var existing = await db.Users.Find(x => x.Email == initial).FirstOrDefaultAsync();
            if (existing is { IsAdmin: true }) { ConfirmedAdmins[initial] = true; continue; }
            if (existing != null)
            {
                existing.IsAdmin = true;
                await db.UpsertUserAsync(existing);
            }
            else
                await db.UpsertUserAsync(new AppUser { Email = initial, IsAdmin = true, Role = Roles.Owner, CreatedBy = "system" });
            _users.TryRemove(initial, out _);
            ConfirmedAdmins[initial] = true;
            log.LogWarning("Administrator set to {Admin}", initial);
        }
    }

    /// <summary>Create/update the directory row from SSO (CAS). Fills empty profile fields and promotes Access:Admin emails.</summary>
    public Task SyncFromSsoAsync(string email, string? displayName, string? department, string? refInd, string createdBy = "sign-in")
        => UpsertDirectoryAsync(email, displayName, department, refInd, createdBy);

    public async Task TouchAsync(ClaimsPrincipal user)
    {
        var email = user.Email(); if (email.Length == 0) return;
        await UpsertDirectoryAsync(
            email,
            user.RawDisplayName(),
            user.FindFirstValue("department"),
            user.FindFirstValue("ref_ind"),
            "sign-in");
    }

    private async Task UpsertDirectoryAsync(string email, string? displayName, string? department, string? refInd, string createdBy)
    {
        email = email.Trim().ToLowerInvariant();
        if (email.Length == 0 || !email.Contains('@')) return;
        // "Arinze, Oliver (NPO/231) NLNGBNY" is kept as "Oliver Arinze" with NPO/231 as the position code
        var (name, dirRef) = PersonName.Tidy(displayName);
        var dept = (department ?? "").Trim();
        var refI = (refInd ?? "").Trim();
        var admins = RbacSetup.AdminEmails(cfg);
        var makeAdmin = admins.Contains(email);

        var u = await db.Users.Find(x => x.Email == email).FirstOrDefaultAsync();
        if (u == null)
        {
            await db.UpsertUserAsync(new AppUser
            {
                Email = email,
                DisplayName = name.Length > 0 && !string.Equals(name, email, StringComparison.OrdinalIgnoreCase) ? name : "",
                Department = dept,
                RefInd = refI.Length > 0 ? refI : dirRef,
                IsAdmin = makeAdmin,
                Role = makeAdmin ? Roles.Owner : Roles.Viewer,
                CreatedBy = createdBy,
                LastSeenAt = DateTime.UtcNow,
                Status = "active",
            });
        }
        else
        {
            var changed = false;
            // Prefer SSO name when present; never wipe an existing name with blank/email-only.
            if (name.Length > 0 && !string.Equals(name, email, StringComparison.OrdinalIgnoreCase) && u.DisplayName != name)
            { u.DisplayName = name; changed = true; }
            // Fill / refresh profile from SSO when CAS sends values (admin-corrected department is locked).
            if (refI.Length > 0 && u.RefInd != refI) { u.RefInd = refI; changed = true; }
            // the code in the directory name only fills an empty one; it never replaces a code someone set
            else if (refI.Length == 0 && dirRef.Length > 0 && u.RefInd.Length == 0) { u.RefInd = dirRef; changed = true; }
            if (dept.Length > 0 && !u.DepartmentByAdmin && u.Department != dept) { u.Department = dept; changed = true; }
            if (makeAdmin && !u.IsAdmin) { u.IsAdmin = true; changed = true; }
            if (makeAdmin && u.Role != Roles.Owner) { u.Role = Roles.Owner; changed = true; }
            if (u.Status != "suspended" && u.Status != "active") { u.Status = "active"; changed = true; }
            // Touch last-seen at most every 5 minutes so /api/me stays a cheap read most of the time.
            if (u.LastSeenAt is null || u.LastSeenAt < DateTime.UtcNow.AddMinutes(-5))
            { u.LastSeenAt = DateTime.UtcNow; changed = true; }
            if (changed) await db.UpsertUserAsync(u);
        }
        _users.TryRemove(email, out _);
        if (makeAdmin) log.LogInformation("SSO directory sync: {Email} isAdmin={Admin} dept={Dept} ref={Ref}", email, makeAdmin, dept, refI);
    }

    public async Task AuditAsync(ClaimsPrincipal user, string? ws, string action, string detail)
    {
        await db.InsertAuditAsync(new AuditEntry { Actor = user.Email(), ActorName = user.DisplayName(), WorkspaceId = ws, Action = action, Detail = detail.Length > 2000 ? detail[..2000] : detail });
    }

    public string HashPassword(AppUser u, string password) => Hasher.HashPassword(u, password);

    public async Task<AppUser?> VerifyLocalAsync(string email, string password)
    {
        email = email.Trim().ToLowerInvariant();
        var u = await db.Users.Find(x => x.Email == email && x.IsLocal).FirstOrDefaultAsync();
        if (u == null || u.PasswordHash == null || u.Status == "suspended") return null;
        if (u.LockedUntil > DateTime.UtcNow) return null;
        var ok = Hasher.VerifyHashedPassword(u, u.PasswordHash, password);
        if (ok == PasswordVerificationResult.Failed)
        {
            u.FailedLogins++;
            if (u.FailedLogins >= 5) { u.LockedUntil = DateTime.UtcNow.AddMinutes(15); u.FailedLogins = 0; }
            await db.UpsertUserAsync(u);
            return null;
        }
        if (ok == PasswordVerificationResult.SuccessRehashNeeded) u.PasswordHash = Hasher.HashPassword(u, password);
        u.FailedLogins = 0; u.LockedUntil = null;
        await db.UpsertUserAsync(u);
        return u;
    }
}
