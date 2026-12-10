using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Endpoints;

/// <summary>Settings › Administration and Settings › this workspace › People.
/// GET returns the directory as the caller may see it; PUT sends it back changed. The server works out what changed,
/// checks each change against the caller's rights (Admin: everything; a workspace Owner: their own workspace's people,
/// group defaults, modules and permission overrides, never ownership), applies it and writes the audit log itself.</summary>
public static partial class AccessEndpoints
{
    private sealed class Forbidden(string message) : Exception(message);
    public record PasswordRequest(string? Password);
    public record DecideRequest(string? Status);

    /// <summary>Staff sign in with single sign-on: their domain is in the All Staff group (nlng.com, nsml.com).</summary>
    private static async Task<bool> IsStaffAsync(AppDbContext db, string email)
    {
        var doms = await db.Groups.AsNoTracking().Where(x => x.Id == "g-staff").Select(x => x.Domains).FirstOrDefaultAsync() ?? "nlng.com,nsml.com";
        return AccessService.DomainMatches(email, doms);
    }
    private sealed record Caller(string Email, string Name, bool IsAdmin, HashSet<string> Managed);
    private sealed record WsInfo(string Id, string Name, string Icon, int Col);

    private static readonly Dictionary<string, string> ModLabel = new()
    {
        ["cadence"] = "Cadence", ["org"] = "Organization", ["strategy"] = "Strategy", ["wefs"] = "WEFS", ["schedule"] = "Schedule",
        ["risk"] = "Risk", ["docs"] = "Documents", ["cool"] = "Cooldown", ["cert"] = "ORA certificates",
    };
    private const string Reviewed = "_reviewed";

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[a-z]{2,}$")] private static partial Regex EmailRx();
    [GeneratedRegex(@"^[a-z0-9-]+(\.[a-z0-9-]+)+$")] private static partial Regex DomainRx();
    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")] private static partial Regex IdRx();

    public static void MapAccessEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/access").RequireAuthorization();

        g.MapGet("", async (AppDbContext db, AccessService access, IConfiguration cfg, HttpContext http) =>
        {
            var c = await CallerAsync(db, access, http.User);
            if (!c.IsAdmin && c.Managed.Count == 0) return Results.Json(new { message = "Only the administrator and workspace owners manage access" }, statusCode: 403);
            return Results.Ok(await SnapshotAsync(db, c, cfg));
        });

        g.MapPut("", async (JsonObject body, AppDbContext db, AccessService access, IConfiguration cfg, HttpContext http) =>
        {
            var c = await CallerAsync(db, access, http.User);
            if (!c.IsAdmin && c.Managed.Count == 0) return Results.Json(new { message = "Only the administrator and workspace owners manage access" }, statusCode: 403);
            try { await ApplyAsync(db, c, body); }
            catch (Forbidden f) { db.ChangeTracker.Clear(); return Results.Json(new { message = f.Message }, statusCode: 403); }
            catch (ArgumentException a) { db.ChangeTracker.Clear(); return Results.BadRequest(new { message = a.Message }); }
            return Results.Ok(await SnapshotAsync(db, c, cfg));
        });

        g.MapGet("/audit", async (int? take, string? ws, AppDbContext db, AccessService access, HttpContext http) =>
        {
            var c = await CallerAsync(db, access, http.User);
            if (!c.IsAdmin && (ws == null || !c.Managed.Contains(ws))) return Results.Json(new { message = "Not allowed" }, statusCode: 403);
            var q = db.Audit.AsNoTracking();
            if (ws != null) q = q.Where(x => x.WorkspaceId == ws);
            return Results.Ok(await q.OrderByDescending(x => x.Id).Take(Math.Clamp(take ?? 500, 1, 5000))
                .Select(x => new { at = x.At, actor = x.Actor, actorName = x.ActorName, workspaceId = x.WorkspaceId, action = x.Action, detail = x.Detail }).ToListAsync());
        });

        // ---- contractor sign-in (administrator): temporary password, reset two-step ----
        g.MapPost("/people/{email}/password", async (string email, PasswordRequest req, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator can set passwords" }, statusCode: 403);
            email = email.Trim().ToLowerInvariant();
            if (await IsStaffAsync(db, email)) return Results.BadRequest(new { message = "NLNG and NSML staff sign in with single sign-on" });
            if ((req.Password ?? "").Length < 10) return Results.BadRequest(new { message = "Passwords need at least 10 characters" });
            var u = await db.Users.FirstOrDefaultAsync(x => x.Email == email);
            if (u == null) return Results.NotFound();
            u.IsLocal = true; u.PasswordHash = access.HashPassword(u, req.Password!); u.FailedLogins = 0; u.LockedUntil = null;
            db.Audit.Add(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), Action = "person.password", Detail = $"Set a new temporary password for {(string.IsNullOrEmpty(u.DisplayName) ? email : u.DisplayName)}" });
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
        g.MapPost("/people/{email}/reset-2fa", async (string email, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator can reset two-step sign-in" }, statusCode: 403);
            email = email.Trim().ToLowerInvariant();
            var u = await db.Users.FirstOrDefaultAsync(x => x.Email == email);
            if (u == null) return Results.NotFound();
            u.TotpSecret = null; u.TotpEnabled = false; u.TotpLastStep = 0;
            db.Audit.Add(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), Action = "2fa.reset", Detail = $"Reset two-step sign-in for {(string.IsNullOrEmpty(u.DisplayName) ? email : u.DisplayName)}" });
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        // ---- access requests: someone without access asks from the home page; the administrator approves or declines in Settings ----
        g.MapGet("/request", async (AppDbContext db, IConfiguration cfg, HttpContext http) =>
        {
            var e = http.User.Email();
            var r = await db.AccessRequests.AsNoTracking().Where(x => x.Email == e).OrderByDescending(x => x.Id).FirstOrDefaultAsync();
            return r == null ? Results.Ok((object?)null) : Results.Ok(ReqDto(r, cfg));
        });
        g.MapPost("/request", async (AppDbContext db, IConfiguration cfg, IMailer mail, ILoggerFactory lf, HttpContext http) =>
        {
            var e = http.User.Email(); if (e.Length == 0) return Results.BadRequest(new { message = "Sign in first" });
            var name = http.User.DisplayName(); if (string.IsNullOrWhiteSpace(name) || name == e) name = NameFromEmail(e);
            var open = await db.AccessRequests.Where(x => x.Email == e && x.Status == "pending").ToListAsync();
            if (open.Count > 0) return Results.Ok(ReqDto(open[^1], cfg)); // already waiting: don't email the administrator again
            var r = new AccessRequest { Email = e, Name = name, At = DateTime.UtcNow, Status = "pending" };
            db.AccessRequests.Add(r);
            db.Audit.Add(new AuditEntry { Actor = e, ActorName = name, Action = "access.request", Detail = $"{name} ({e}) asked for access" });
            await db.SaveChangesAsync();
            var admins = await db.Users.AsNoTracking().Where(x => x.IsAdmin && x.Status != "suspended").Select(x => x.Email).ToListAsync();
            var url = FollowUps.AppUrl(cfg);
            foreach (var a in admins)
                try
                {
                    await mail.SendAsync(a, $"T7 access request: {name}", FollowUps.NoticeHtml("Access request",
                        $"{FollowUps.Enc(name)} ({FollowUps.Enc(e)}) asked for access to T7 Commissioning &amp; Start-Up on {FollowUps.DayTime(cfg, r.At)}.<br>Approve it with a role, or decline it, in Settings › Administration › People &amp; groups.",
                        url, "Open Settings"));
                }
                catch (Exception x) { lf.CreateLogger("Access").LogError(x, "Access request email to {Email} failed", a); }
            return Results.Ok(ReqDto(r, cfg));
        });
        g.MapPost("/requests/{email}", async (string email, DecideRequest req, AppDbContext db, AccessService access, IConfiguration cfg, IMailer mail, ILoggerFactory lf, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator answers access requests" }, statusCode: 403);
            email = email.Trim().ToLowerInvariant();
            var st = req.Status is "approved" or "declined" ? req.Status : null;
            if (st == null) return Results.BadRequest(new { message = "Approve or decline" });
            var open = await db.AccessRequests.Where(x => x.Email == email && x.Status == "pending").ToListAsync();
            if (open.Count == 0) return Results.NotFound(new { message = "No request waiting from that person" });
            foreach (var r in open) { r.Status = st; r.DecidedAt = DateTime.UtcNow; r.DecidedBy = http.User.Email(); }
            await db.SaveChangesAsync();
            var adminName = http.User.DisplayName();
            try
            {
                await mail.SendAsync(email, st == "approved" ? "Your T7 access is approved" : "Your T7 access request",
                    FollowUps.NoticeHtml(st == "approved" ? "You have access" : "Access request declined",
                        st == "approved" ? $"{FollowUps.Enc(adminName)} approved your request. Sign in to open your workspace."
                                         : $"{FollowUps.Enc(adminName)} declined your request. Contact them if you think this is wrong.",
                        st == "approved" ? FollowUps.AppUrl(cfg) : null, "Sign in"));
            }
            catch (Exception x) { lf.CreateLogger("Access").LogError(x, "Access decision email to {Email} failed", email); }
            return Results.NoContent();
        });

        // ---- personal preferences (theme, board, cards, notifications) ----
        var me = app.MapGroup("/api/me").RequireAuthorization();
        me.MapGet("/prefs", async (AppDbContext db, HttpContext http) =>
        {
            var p = await db.Prefs.AsNoTracking().FirstOrDefaultAsync(x => x.Email == http.User.Email());
            return Results.Ok(Raw(p?.Json ?? "{}"));
        });
        me.MapPut("/prefs", async (JsonElement body, AppDbContext db, HttpContext http) =>
        {
            if (body.ValueKind != JsonValueKind.Object) return Results.BadRequest(new { message = "Preferences must be an object" });
            var json = body.GetRawText();
            if (json.Length > 64 * 1024) return Results.BadRequest(new { message = "Preferences are too large" });
            var email = http.User.Email();
            var p = await db.Prefs.FirstOrDefaultAsync(x => x.Email == email);
            if (p == null) db.Prefs.Add(new UserPref { Email = email, Json = json });
            else { p.Json = json; p.UpdatedAt = DateTime.UtcNow; }
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }

    private static object ReqDto(AccessRequest r, IConfiguration cfg) => new { e = r.Email, n = r.Name, at = r.At.ToString("o"), day = FollowUps.DayTime(cfg, r.At), st = r.Status };

    internal static JsonElement Raw(string json) { using var d = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json); return d.RootElement.Clone(); }

    internal static string NameFromEmail(string e) =>
        string.Join(' ', e.Split('@')[0].Split('.', '_').Where(x => x.Length > 0).Select(x => char.ToUpperInvariant(x[0]) + x[1..]));

    internal static async Task<string> Jetty3TitleAsync(AppDbContext db)
    {
        try
        {
            var t = await db.Database.SqlQuery<string>($"SELECT JSON_VALUE(Json, '$.meta.title') AS Value FROM dbo.AppState WHERE Id = 1").FirstOrDefaultAsync();
            return string.IsNullOrWhiteSpace(t) ? "Jetty 3 Start-Up" : t;
        }
        catch { return "Jetty 3 Start-Up"; }
    }

    private static async Task<Caller> CallerAsync(AppDbContext db, AccessService access, ClaimsPrincipal user)
    {
        var roles = await access.RolesAsync(user);
        var isAdmin = await access.IsAdminAsync(user);
        return new Caller(user.Email(), user.DisplayName(), isAdmin, roles.Where(x => WsRoles.CanManage(x.Value)).Select(x => x.Key).ToHashSet());
    }

    private static async Task<List<WsInfo>> WorkspacesAsync(AppDbContext db)
    {
        var list = new List<WsInfo> { new(Ws.Jetty3, await Jetty3TitleAsync(db), "arm", -1) };
        list.AddRange((await db.Workspaces.AsNoTracking().OrderBy(x => x.CreatedAt).ToListAsync()).Select(w => new WsInfo(w.Id, w.Name, string.IsNullOrEmpty(w.Icon) ? "plant" : w.Icon, w.Color)));
        return list;
    }

    private static async Task<object> SnapshotAsync(AppDbContext db, Caller c, IConfiguration cfg)
    {
        var all = await WorkspacesAsync(db);
        var vis = all.Where(w => c.IsAdmin || c.Managed.Contains(w.Id)).ToList();
        var visIds = vis.Select(w => w.Id).ToHashSet();
        var members = await db.Members.AsNoTracking().ToListAsync();
        var mods = await db.Modules.AsNoTracking().ToListAsync();
        var users = await db.Users.AsNoTracking().ToListAsync();
        var groups = await db.Groups.AsNoTracking().OrderBy(x => x.SortOrder).ToListAsync();
        var groles = await db.GroupRoles.AsNoTracking().ToListAsync();
        var perms = await db.Permissions.AsNoTracking().ToListAsync();
        var reqs = c.IsAdmin ? await db.AccessRequests.AsNoTracking().Where(x => x.Status == "pending").OrderBy(x => x.Id).ToListAsync() : [];
        var audit = await db.Audit.AsNoTracking().Where(x => c.IsAdmin || (x.WorkspaceId != null && visIds.Contains(x.WorkspaceId)))
            .OrderByDescending(x => x.Id).Take(300).ToListAsync();

        var permM = new Dictionary<string, Dictionary<string, bool>>();
        foreach (var p in PermissionCatalog.All)
            permM[p.Key] = WsRoles.All.ToDictionary(r => r, r => perms.FirstOrDefault(x => x.Scope == "*" && x.Role == r && x.Permission == p.Key)?.Allowed ?? PermissionCatalog.Default(p.Key, r));
        var permOv = vis.ToDictionary(w => w.Id, w => perms.Where(x => x.Scope == w.Id && x.Role != Reviewed).ToDictionary(x => $"{x.Permission}|{x.Role}", x => x.Allowed));

        return new
        {
            me = new { email = c.Email, name = c.Name, isAdmin = c.IsAdmin, manages = c.Managed },
            admin = users.Where(u => u.IsAdmin).Select(u => u.Email).FirstOrDefault() ?? "",
            WS = vis.Select(w => new
            {
                id = w.Id, name = w.Name, icon = w.Icon, col = w.Col,
                owner = members.FirstOrDefault(m => m.WorkspaceId == w.Id && m.Role == WsRoles.Owner)?.Email ?? "",
                mods = mods.Where(m => m.WorkspaceId == w.Id).Select(m => m.Module).OrderBy(m => Array.IndexOf(Modules.All, m)).ToList(),
            }),
            P = users.OrderBy(u => u.IsAdmin ? 0 : 1).ThenBy(u => string.IsNullOrEmpty(u.DisplayName) ? u.Email : u.DisplayName).Select(u => new
            {
                n = string.IsNullOrWhiteSpace(u.DisplayName) ? NameFromEmail(u.Email) : u.DisplayName,
                e = u.Email, d = u.Department, @ref = u.RefInd, mfa = u.TotpEnabled,
                st = u.Status == "suspended" ? "Suspended" : "Active",
                exp = u.AccessEnds?.ToString("yyyy-MM-dd") ?? "",
                adm = u.IsAdmin, local = u.IsLocal, seen = u.LastSeenAt, added = u.CreatedAt, by = u.CreatedBy,
                r = members.Where(m => m.Email == u.Email && visIds.Contains(m.WorkspaceId)).ToDictionary(m => m.WorkspaceId, m => m.Role),
            }),
            G = groups.Select(gr => new
            {
                id = gr.Id, n = gr.Name, doms = gr.Domains.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                r = groles.Where(x => x.GroupId == gr.Id && visIds.Contains(x.WorkspaceId)).ToDictionary(x => x.WorkspaceId, x => x.Role),
            }),
            LOG = audit.Select(a => new { t = new DateTimeOffset(DateTime.SpecifyKind(a.At, DateTimeKind.Utc)).ToUnixTimeMilliseconds(), who = string.IsNullOrEmpty(a.ActorName) ? a.Actor : a.ActorName, m = a.Detail, ws = a.WorkspaceId }),
            PERM = new { M = permM, OV = permOv, reviewed = perms.Where(x => x.Role == Reviewed).Select(x => x.Permission).ToList() },
            reqs = reqs.Select(r => new { e = r.Email, n = r.Name, at = r.At.ToString("o"), day = FollowUps.DayTime(cfg, r.At), st = r.Status }),
        };
    }

    private static string Str(JsonNode? n, string key) => (n?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "")?.Trim() ?? "";

    private static async Task ApplyAsync(AppDbContext db, Caller c, JsonObject body)
    {
        var all = await WorkspacesAsync(db);
        var vis = all.Where(w => c.IsAdmin || c.Managed.Contains(w.Id)).ToDictionary(w => w.Id);
        var wsName = (string id) => vis.TryGetValue(id, out var w) ? w.Name : id;
        var now = DateTime.UtcNow;
        var log = new List<(string? ws, string action, string detail)>();
        void Need(bool ok, string why) { if (!ok) throw new Forbidden(why); }
        bool CanWs(string ws) => c.IsAdmin || c.Managed.Contains(ws);

        var users = await db.Users.ToDictionaryAsync(x => x.Email);
        var members = await db.Members.ToListAsync();
        var modsAll = await db.Modules.ToListAsync();
        string NameOf(string e) => users.TryGetValue(e, out var u) && !string.IsNullOrWhiteSpace(u.DisplayName) ? u.DisplayName : NameFromEmail(e);

        // ---------- people ----------
        var newOwner = new Dictionary<string, string>();
        if (body["P"] is JsonArray people)
            foreach (var pn in people)
            {
                if (pn is not JsonObject po) continue;
                var email = Str(po, "e").ToLowerInvariant();
                if (!EmailRx().IsMatch(email) || email.Length > 256) throw new ArgumentException($"“{email}” isn't a valid email address");
                var n = Str(po, "n"); if (n.Length > 256) n = n[..256];
                var d = Str(po, "d"); var rf = Str(po, "ref"); var pw = po["_pw"] is JsonValue pv && pv.TryGetValue<string>(out var pws) ? pws : "";
                var st = Str(po, "st").Equals("Suspended", StringComparison.OrdinalIgnoreCase) ? "suspended" : "active";
                DateTime? exp = DateTime.TryParseExact(Str(po, "exp"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var ex) ? ex : null;
                var want = new Dictionary<string, string>();
                if (po["r"] is JsonObject ro)
                    foreach (var (ws, rv) in ro)
                    {
                        var role = rv is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
                        if (role.Length == 0) continue;
                        if (!WsRoles.All.Contains(role)) throw new ArgumentException($"Unknown role “{role}”");
                        want[ws] = role;
                    }

                if (!users.TryGetValue(email, out var u))
                {
                    Need(c.IsAdmin || (want.Count > 0 && want.All(x => c.Managed.Contains(x.Key) && x.Value != WsRoles.Owner)), "Only the administrator can add people to the directory without a role in your workspace");
                    u = new AppUser { Email = email, DisplayName = n, Department = d, DepartmentByAdmin = d.Length > 0, RefInd = rf, Status = st, AccessEnds = exp, Role = Roles.Viewer, CreatedBy = c.Email };
                    // contractors (not single sign-on) get a username + temporary password; two-step is set up at first sign-in
                    if (pw.Length > 0 && !await IsStaffAsync(db, email))
                    {
                        Need(c.IsAdmin, "Only the administrator can create contractor sign-ins");
                        if (pw.Length < 10) throw new ArgumentException("Passwords need at least 10 characters");
                        u.IsLocal = true; u.PasswordHash = new Microsoft.AspNetCore.Identity.PasswordHasher<AppUser>().HashPassword(u, pw);
                    }
                    db.Users.Add(u); users[email] = u;
                    log.Add((want.Keys.FirstOrDefault(x => !c.IsAdmin), "person.add", $"Added {(n.Length > 0 ? n : email)} ({email}) to the directory"));
                }
                else
                {
                    var changed = (n.Length > 0 && n != u.DisplayName) || d != u.Department || rf != u.RefInd || exp?.Date != u.AccessEnds?.Date;
                    var stChanged = st != u.Status;
                    if (changed || stChanged)
                    {
                        Need(c.IsAdmin, "Only the administrator can change a person's details");
                        if (stChanged && u.IsAdmin && st == "suspended") throw new ArgumentException("The administrator can't be suspended");
                        if (n.Length > 0) u.DisplayName = n;
                        if (d != u.Department) { u.Department = d; u.DepartmentByAdmin = true; } // sign-in won't overwrite a corrected department
                        u.RefInd = rf; u.AccessEnds = exp; u.Status = st;
                        if (changed) log.Add((null, "person.update", $"Updated {NameOf(email)}'s details"));
                        if (stChanged) log.Add((null, "person.status", $"{NameOf(email)} {(st == "suspended" ? "suspended" : "reactivated")}"));
                    }
                }
                if (u.IsAdmin) continue; // the administrator has every workspace; role cells aren't editable

                foreach (var ws in vis.Keys)
                {
                    var m = members.FirstOrDefault(x => x.WorkspaceId == ws && x.Email == email);
                    var hv = m?.Role; want.TryGetValue(ws, out var wv);
                    if (hv == wv) continue;
                    Need(CanWs(ws), "You can only change roles in a workspace you own");
                    if (hv == WsRoles.Owner || wv == WsRoles.Owner) Need(c.IsAdmin, "Only the administrator can change a workspace's Owner");
                    if (wv == null) { db.Members.Remove(m!); members.Remove(m!); }
                    else if (m == null) { m = new WorkspaceMember { WorkspaceId = ws, Email = email, Role = wv, UpdatedAt = now, UpdatedBy = c.Email }; db.Members.Add(m); members.Add(m); }
                    else { m.Role = wv; m.UpdatedAt = now; m.UpdatedBy = c.Email; }
                    if (wv == WsRoles.Owner) newOwner[ws] = email;
                    log.Add((ws, "role", $"{NameOf(email)} · {wsName(ws)}: {wv ?? "default (follows their group)"}"));
                }
            }

        // ---------- workspace owner (Workspaces page) ----------
        if (body["WS"] is JsonArray wsArr)
            foreach (var wn in wsArr)
            {
                var id = Str(wn, "id"); if (!vis.ContainsKey(id)) continue;
                var owner = Str(wn, "owner").ToLowerInvariant();
                var cur = members.FirstOrDefault(x => x.WorkspaceId == id && x.Role == WsRoles.Owner && !newOwner.ContainsKey(id))?.Email;
                if (owner.Length > 0 && owner != cur && !newOwner.ContainsKey(id) && members.All(x => !(x.WorkspaceId == id && x.Email == owner && x.Role == WsRoles.Owner)))
                {
                    Need(c.IsAdmin, "Only the administrator can change a workspace's Owner");
                    if (!users.ContainsKey(owner)) { if (!EmailRx().IsMatch(owner)) throw new ArgumentException("Pick the new Owner from the directory"); var nu = new AppUser { Email = owner, Role = Roles.Viewer, CreatedBy = c.Email }; db.Users.Add(nu); users[owner] = nu; }
                    var m = members.FirstOrDefault(x => x.WorkspaceId == id && x.Email == owner);
                    if (m == null) { m = new WorkspaceMember { WorkspaceId = id, Email = owner, Role = WsRoles.Owner, UpdatedAt = now, UpdatedBy = c.Email }; db.Members.Add(m); members.Add(m); }
                    else { m.Role = WsRoles.Owner; m.UpdatedAt = now; m.UpdatedBy = c.Email; }
                    newOwner[id] = owner;
                    log.Add((id, "owner", $"{wsName(id)}: Owner is now {NameOf(owner)}"));
                }

                // modules
                if (wn?["mods"] is JsonArray ma)
                {
                    var want = ma.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Where(Modules.All.Contains).Append("cadence").ToHashSet();
                    var have = modsAll.Where(x => x.WorkspaceId == id).Select(x => x.Module).ToHashSet();
                    foreach (var mod in Modules.All)
                    {
                        var on = want.Contains(mod); if (on == have.Contains(mod)) continue;
                        Need(CanWs(id), "You can only switch modules in a workspace you own");
                        if (on) db.Modules.Add(new WorkspaceModule { WorkspaceId = id, Module = mod });
                        else db.Modules.Remove(modsAll.First(x => x.WorkspaceId == id && x.Module == mod));
                        log.Add((id, "module", $"{ModLabel[mod]} turned {(on ? "on" : "off")} in {wsName(id)}"));
                    }
                }
            }
        // one Owner per workspace: the previous Owner stays on as an Editor
        foreach (var (ws, email) in newOwner)
            foreach (var m in members.Where(x => x.WorkspaceId == ws && x.Role == WsRoles.Owner && x.Email != email))
            { m.Role = WsRoles.Editor; m.UpdatedAt = now; m.UpdatedBy = c.Email; log.Add((ws, "role", $"{NameOf(m.Email)} · {wsName(ws)}: Editor (was Owner)")); }

        // ---------- company groups ----------
        if (body["G"] is JsonArray gArr)
        {
            var groups = await db.Groups.ToListAsync();
            var groles = await db.GroupRoles.ToListAsync();
            var seen = new HashSet<string>();
            var order = 0;
            foreach (var gn in gArr)
            {
                var id = Str(gn, "id"); var name = Str(gn, "n");
                var doms = (gn?["doms"] as JsonArray)?.Select(x => (x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Trim().TrimStart('@').ToLowerInvariant()).Where(x => x.Length > 0).Distinct().ToList() ?? new();
                if (doms.Any(x => !DomainRx().IsMatch(x))) throw new ArgumentException("Enter domains like company.com");
                var gr = groups.FirstOrDefault(x => x.Id == id);
                if (gr == null)
                {
                    Need(c.IsAdmin, "Only the administrator can add a group");
                    if (name.Length == 0) throw new ArgumentException("Give the group a name");
                    gr = new AccessGroup { Id = IdRx().IsMatch(id) ? id : "g" + Guid.NewGuid().ToString("N")[..10], Name = name, Domains = string.Join(',', doms), SortOrder = order };
                    db.Groups.Add(gr); groups.Add(gr);
                    log.Add((null, "group.add", $"Added the group {name} ({string.Join(", ", doms.Select(x => "@" + x))})"));
                }
                else if ((name.Length > 0 && name != gr.Name) || string.Join(',', doms) != gr.Domains)
                {
                    Need(c.IsAdmin, "Only the administrator can change a group's name or domains");
                    if (name.Length > 0) gr.Name = name; gr.Domains = string.Join(',', doms);
                    log.Add((null, "group.update", $"Updated the group {gr.Name}"));
                }
                if (c.IsAdmin) gr.SortOrder = order;
                order++; seen.Add(gr.Id);
                foreach (var ws in vis.Keys)
                {
                    var cur = groles.FirstOrDefault(x => x.GroupId == gr.Id && x.WorkspaceId == ws);
                    var wv = gn?["r"]?[ws] is JsonValue v2 && v2.TryGetValue<string>(out var s2) && s2.Length > 0 ? s2 : null;
                    if (cur?.Role == wv) continue;
                    Need(CanWs(ws), "You can only change group defaults in a workspace you own");
                    if (wv != null && !WsRoles.ForGroups.Contains(wv)) throw new ArgumentException("A group can give Contributor or Viewer");
                    if (wv == null) { db.GroupRoles.Remove(cur!); groles.Remove(cur!); }
                    else if (cur == null) { cur = new GroupRole { GroupId = gr.Id, WorkspaceId = ws, Role = wv }; db.GroupRoles.Add(cur); groles.Add(cur); }
                    else cur.Role = wv;
                    log.Add((ws, "group.role", $"{gr.Name} · {wsName(ws)}: {wv ?? "No access"}"));
                }
            }
            if (c.IsAdmin)
                foreach (var gr in groups.Where(x => !seen.Contains(x.Id)).ToList())
                {
                    db.GroupRoles.RemoveRange(groles.Where(x => x.GroupId == gr.Id));
                    db.Groups.Remove(gr);
                    log.Add((null, "group.remove", $"Removed the group {gr.Name}"));
                }
        }

        // ---------- permissions ----------
        if (body["PERM"] is JsonObject perm)
        {
            var rows = await db.Permissions.ToListAsync();
            if (perm["M"] is JsonObject pm)
                foreach (var p in PermissionCatalog.All)
                    foreach (var role in WsRoles.All)
                    {
                        if (pm[p.Key]?[role] is not JsonValue v || !v.TryGetValue<bool>(out var want)) continue;
                        if (PermissionCatalog.Locked(p.Key, role)) continue;
                        var row = rows.FirstOrDefault(x => x.Scope == "*" && x.Role == role && x.Permission == p.Key);
                        var have = row?.Allowed ?? PermissionCatalog.Default(p.Key, role);
                        if (have == want) continue;
                        Need(c.IsAdmin, "Only the administrator can change the all-workspace permissions");
                        if (want == PermissionCatalog.Default(p.Key, role)) { db.Permissions.Remove(row!); rows.Remove(row!); }
                        else if (row == null) { row = new RolePermission { Scope = "*", Role = role, Permission = p.Key, Allowed = want }; db.Permissions.Add(row); rows.Add(row); }
                        else row.Allowed = want;
                        log.Add((null, "permission", $"All workspaces · {role}: “{p.Label}” turned {(want ? "on" : "off")}"));
                    }
            if (perm["OV"] is JsonObject ov)
                foreach (var ws in vis.Keys)
                {
                    var wantMap = new Dictionary<string, bool>();
                    if (ov[ws] is JsonObject o)
                        foreach (var (k, v) in o)
                            if (v is JsonValue jv && jv.TryGetValue<bool>(out var b)) wantMap[k] = b;
                    var cur = rows.Where(x => x.Scope == ws && x.Role != Reviewed).ToList();
                    foreach (var k in wantMap.Keys.Union(cur.Select(x => $"{x.Permission}|{x.Role}")).ToList())
                    {
                        var parts = k.Split('|'); if (parts.Length != 2 || !PermissionCatalog.ByKey.TryGetValue(parts[0], out var p) || !WsRoles.All.Contains(parts[1])) continue;
                        if (PermissionCatalog.Locked(parts[0], parts[1])) continue;
                        var row = cur.FirstOrDefault(x => x.Permission == parts[0] && x.Role == parts[1]);
                        bool? want = wantMap.TryGetValue(k, out var w) ? w : null;
                        if (row?.Allowed == want) continue;
                        Need(CanWs(ws), "You can only fine-tune permissions in a workspace you own");
                        if (want == null) { db.Permissions.Remove(row!); rows.Remove(row!); log.Add((ws, "permission", $"{wsName(ws)} · {parts[1]}: “{p.Label}” follows all workspaces")); continue; }
                        if (row == null) { row = new RolePermission { Scope = ws, Role = parts[1], Permission = parts[0], Allowed = want.Value }; db.Permissions.Add(row); rows.Add(row); }
                        else row.Allowed = want.Value;
                        log.Add((ws, "permission", $"{wsName(ws)} · {parts[1]}: “{p.Label}” turned {(want.Value ? "on" : "off")}"));
                    }
                }
            if (perm["reviewed"] is JsonArray rv)
                foreach (var k in rv.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Where(ModLabel.ContainsKey))
                    if (!rows.Any(x => x.Role == Reviewed && x.Permission == k))
                    {
                        Need(c.IsAdmin, "Only the administrator can review a new module's defaults");
                        db.Permissions.Add(new RolePermission { Scope = "*", Role = Reviewed, Permission = k, Allowed = true });
                        log.Add((null, "permission", $"Reviewed defaults for the new module “{ModLabel[k]}”"));
                    }
        }

        foreach (var (ws, action, detail) in log)
            db.Audit.Add(new AuditEntry { At = now, Actor = c.Email, ActorName = c.Name, WorkspaceId = ws, Action = action, Detail = detail.Length > 2000 ? detail[..2000] : detail });
        await db.SaveChangesAsync();
    }
}
