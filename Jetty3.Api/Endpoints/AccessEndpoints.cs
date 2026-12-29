using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Bson;
using MongoDB.Driver;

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
    private static async Task<bool> IsStaffAsync(MongoStore db, string email)
    {
        var doms = (await db.Groups.Find(x => x.Id == "g-staff").FirstOrDefaultAsync())?.Domains ?? "nlng.com,nsml.com";
        return AccessService.DomainMatches(email, doms);
    }
    private sealed record Caller(string Email, string Name, bool IsAdmin, HashSet<string> Managed);
    private sealed record WsInfo(string Id, string Name, string Icon, int Col);

    private static readonly Dictionary<string, string> ModLabel = new()
    {
        ["cadence"] = "Cadence", ["org"] = "Organization", ["strategy"] = "Strategy", ["wefs"] = "WEFS", ["schedule"] = "Schedule",
        ["risk"] = "Risk", ["docs"] = "Documents", ["dry"] = "Dry Run", ["cool"] = "Cooldown", ["cert"] = "ORA certificates", ["proc"] = "Procedures",
    };
    private const string Reviewed = "_reviewed";

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[a-z]{2,}$")] private static partial Regex EmailRx();
    [GeneratedRegex(@"^[a-z0-9-]+(\.[a-z0-9-]+)+$")] private static partial Regex DomainRx();
    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")] private static partial Regex IdRx();
    [GeneratedRegex(@"^c-[a-z0-9]{4,24}$")] private static partial Regex RoleIdRx();

    public static void MapAccessEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/access").RequireAuthorization();

        // Settings iframe expects exact keys P/G/WS/LOG/PERM (not camelCase).
        static IResult AccessJson(object snapshot) =>
            Results.Json(snapshot, new JsonSerializerOptions { PropertyNamingPolicy = null });

        g.MapGet("", async (MongoStore db, AccessService access, IConfiguration cfg, HttpContext http) =>
        {
            var c = await CallerAsync(db, access, http.User);
            if (!c.IsAdmin && c.Managed.Count == 0) return Results.Json(new { message = "Only the administrator and workspace owners manage access" }, statusCode: 403);
            return AccessJson(await SnapshotAsync(db, c, cfg));
        });

        g.MapPut("", async (JsonObject body, MongoStore db, AccessService access, IConfiguration cfg, HttpContext http) =>
        {
            var c = await CallerAsync(db, access, http.User);
            if (!c.IsAdmin && c.Managed.Count == 0) return Results.Json(new { message = "Only the administrator and workspace owners manage access" }, statusCode: 403);
            try { await ApplyAsync(db, c, body); }
            catch (Forbidden f) { return Results.Json(new { message = f.Message }, statusCode: 403); }
            catch (ArgumentException a) { return Results.BadRequest(new { message = a.Message }); }
            return AccessJson(await SnapshotAsync(db, c, cfg));
        });

        g.MapGet("/audit", async (int? take, string? ws, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CallerAsync(db, access, http.User);
            if (!c.IsAdmin && (ws == null || !c.Managed.Contains(ws))) return Results.Json(new { message = "Not allowed" }, statusCode: 403);
            var filter = Builders<AuditEntry>.Filter.Type(x => x.Id, BsonType.Int64);
            if (ws != null) filter &= Builders<AuditEntry>.Filter.Eq(x => x.WorkspaceId, ws);
            List<AuditEntry> rows;
            try { rows = await db.Audit.Find(filter).SortByDescending(x => x.Id).Limit(Math.Clamp(take ?? 500, 1, 5000)).ToListAsync(); }
            catch { rows = new List<AuditEntry>(); }
            return Results.Ok(rows.Select(x => new { at = x.At, actor = x.Actor, actorName = x.ActorName, workspaceId = x.WorkspaceId, action = x.Action, detail = x.Detail }));
        });

        // ---- contractor sign-in (administrator): temporary password, reset two-step ----
        g.MapPost("/people/{email}/password", async (string email, PasswordRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator can set passwords" }, statusCode: 403);
            email = email.Trim().ToLowerInvariant();
            if (await IsStaffAsync(db, email)) return Results.BadRequest(new { message = "NLNG and NSML staff sign in with single sign-on" });
            if ((req.Password ?? "").Length < 10) return Results.BadRequest(new { message = "Passwords need at least 10 characters" });
            var u = await db.Users.Find(x => x.Email == email).FirstOrDefaultAsync();
            if (u == null) return Results.NotFound();
            u.IsLocal = true; u.PasswordHash = access.HashPassword(u, req.Password!); u.FailedLogins = 0; u.LockedUntil = null;
            await db.UpsertUserAsync(u);
            await db.InsertAuditAsync(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), Action = "person.password", Detail = $"Set a new temporary password for {(string.IsNullOrEmpty(u.DisplayName) ? email : u.DisplayName)}" });
            return Results.NoContent();
        });
        g.MapPost("/people/{email}/reset-2fa", async (string email, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator can reset two-step sign-in" }, statusCode: 403);
            email = email.Trim().ToLowerInvariant();
            var u = await db.Users.Find(x => x.Email == email).FirstOrDefaultAsync();
            if (u == null) return Results.NotFound();
            u.TotpSecret = null; u.TotpEnabled = false; u.TotpLastStep = 0;
            await db.UpsertUserAsync(u);
            await db.InsertAuditAsync(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), Action = "2fa.reset", Detail = $"Reset two-step sign-in for {(string.IsNullOrEmpty(u.DisplayName) ? email : u.DisplayName)}" });
            return Results.NoContent();
        });

        // ---- access requests: someone without access asks from the home page; the administrator approves or declines in Settings ----
        g.MapGet("/request", async (MongoStore db, IConfiguration cfg, HttpContext http) =>
        {
            var e = http.User.Email();
            var r = await db.AccessRequests.Find(x => x.Email == e).SortByDescending(x => x.Id).FirstOrDefaultAsync();
            return r == null ? Results.Ok((object?)null) : Results.Ok(ReqDto(r, cfg));
        });
        g.MapPost("/request", async (MongoStore db, IConfiguration cfg, IMailer mail, ILoggerFactory lf, HttpContext http) =>
        {
            var e = http.User.Email(); if (e.Length == 0) return Results.BadRequest(new { message = "Sign in first" });
            var name = http.User.DisplayName(); if (string.IsNullOrWhiteSpace(name) || name == e) name = NameFromEmail(e);
            var open = await db.AccessRequests.Find(x => x.Email == e && x.Status == "pending").ToListAsync();
            if (open.Count > 0) return Results.Ok(ReqDto(open[^1], cfg)); // already waiting: don't email the administrator again
            var r = new AccessRequest { Email = e, Name = name, At = DateTime.UtcNow, Status = "pending" };
            await db.InsertAccessRequestAsync(r);
            await db.InsertAuditAsync(new AuditEntry { Actor = e, ActorName = name, Action = "access.request", Detail = $"{name} ({e}) asked for access" });
            var admins = (await db.Users.Find(x => x.IsAdmin && x.Status != "suspended").ToListAsync()).Select(x => x.Email).ToList();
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
        g.MapPost("/requests/{email}", async (string email, DecideRequest req, MongoStore db, AccessService access, IConfiguration cfg, IMailer mail, ILoggerFactory lf, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator answers access requests" }, statusCode: 403);
            email = email.Trim().ToLowerInvariant();
            var st = req.Status is "approved" or "declined" ? req.Status : null;
            if (st == null) return Results.BadRequest(new { message = "Approve or decline" });
            var open = await db.AccessRequests.Find(x => x.Email == email && x.Status == "pending").ToListAsync();
            if (open.Count == 0) return Results.NotFound(new { message = "No request waiting from that person" });
            foreach (var r in open)
            {
                r.Status = st; r.DecidedAt = DateTime.UtcNow; r.DecidedBy = http.User.Email();
                await db.AccessRequests.ReplaceOneAsync(x => x.Id == r.Id, r);
            }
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
        me.MapGet("/prefs", async (MongoStore db, HttpContext http) =>
        {
            var myEmail = http.User.Email();
            var p = await db.Prefs.Find(x => x.Email == myEmail).FirstOrDefaultAsync();
            return Results.Ok(Raw(p?.Json ?? "{}"));
        });
        me.MapPut("/prefs", async (JsonElement body, MongoStore db, HttpContext http) =>
        {
            if (body.ValueKind != JsonValueKind.Object) return Results.BadRequest(new { message = "Preferences must be an object" });
            var json = body.GetRawText();
            if (json.Length > 64 * 1024) return Results.BadRequest(new { message = "Preferences are too large" });
            var email = http.User.Email();
            await db.Prefs.ReplaceOneAsync(x => x.Email == email, new UserPref { Email = email, Json = json, UpdatedAt = DateTime.UtcNow }, new ReplaceOptions { IsUpsert = true });
            return Results.NoContent();
        });
    }

    private static object ReqDto(AccessRequest r, IConfiguration cfg) => new { e = r.Email, n = r.Name, at = r.At.ToString("o"), day = FollowUps.DayTime(cfg, r.At), st = r.Status };

    internal static JsonElement Raw(string json) { using var d = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json); return d.RootElement.Clone(); }

    internal static string NameFromEmail(string e) =>
        string.Join(' ', e.Split('@')[0].Split('.', '_').Where(x => x.Length > 0).Select(x => char.ToUpperInvariant(x[0]) + x[1..]));

    internal static async Task<string> Jetty3TitleAsync(MongoStore db)
    {
        try
        {
            var state = await db.GetAppStateAsync();
            var t = state == null ? null : JsonNode.Parse(state.Json)?["meta"]?["title"] is JsonValue v && v.TryGetValue<string>(out var title) ? title : null;
            return string.IsNullOrWhiteSpace(t) ? "Jetty 3 Start-Up" : t;
        }
        catch { return "Jetty 3 Start-Up"; }
    }

    private static async Task<Caller> CallerAsync(MongoStore db, AccessService access, ClaimsPrincipal user)
    {
        var roles = await access.RolesAsync(user);
        var isAdmin = roles.Values.Any(r => r == WsRoles.Admin) || await access.IsAdminAsync(user);
        return new Caller(user.Email(), user.DisplayName(), isAdmin, roles.Where(x => WsRoles.CanManage(x.Value)).Select(x => x.Key).ToHashSet());
    }

    private static async Task<List<AuditEntry>> SafeAuditAsync(MongoStore db, FilterDefinition<AuditEntry> filter)
    {
        try { return await db.Audit.Find(filter).SortByDescending(x => x.Id).Limit(300).ToListAsync(); }
        catch { return new List<AuditEntry>(); }
    }

    private static async Task<List<WsInfo>> WorkspacesAsync(MongoStore db)
    {
        var list = new List<WsInfo> { new(Ws.Jetty3, await Jetty3TitleAsync(db), "arm", -1) };
        list.AddRange((await db.Workspaces.Find(FilterDefinition<Workspace>.Empty).SortBy(x => x.CreatedAt).ToListAsync()).Select(w => new WsInfo(w.Id, w.Name, string.IsNullOrEmpty(w.Icon) ? "plant" : w.Icon, w.Color)));
        return list;
    }

    private static async Task<object> SnapshotAsync(MongoStore db, Caller c, IConfiguration cfg)
    {
        var all = await WorkspacesAsync(db);
        var vis = all.Where(w => c.IsAdmin || c.Managed.Contains(w.Id)).ToList();
        var visIds = vis.Select(w => w.Id).ToHashSet();
        // Only Int64 _ids (counters). Legacy ObjectId seed rows break deserialization and used to 500 this whole endpoint.
        var auditFilter = Builders<AuditEntry>.Filter.Type(x => x.Id, BsonType.Int64);
        if (!c.IsAdmin) auditFilter &= Builders<AuditEntry>.Filter.In(x => x.WorkspaceId, visIds);

        var customs = await db.LoadCustomRolesAsync(); // also refreshes the server's copy
        var roleIds = WsRoles.All.Concat(customs.Select(x => x.Id)).ToList();
        var membersTask = db.Members.Find(FilterDefinition<WorkspaceMember>.Empty).ToListAsync();
        var modsTask = db.Modules.Find(FilterDefinition<WorkspaceModule>.Empty).ToListAsync();
        var usersTask = db.Users.Find(FilterDefinition<AppUser>.Empty).ToListAsync();
        var groupsTask = db.Groups.Find(FilterDefinition<AccessGroup>.Empty).SortBy(x => x.SortOrder).ToListAsync();
        var grolesTask = db.GroupRoles.Find(FilterDefinition<GroupRole>.Empty).ToListAsync();
        var permsTask = db.Permissions.Find(FilterDefinition<RolePermission>.Empty).ToListAsync();
        var reqsTask = c.IsAdmin
            ? db.AccessRequests.Find(x => x.Status == "pending").SortBy(x => x.Id).ToListAsync()
            : Task.FromResult(new List<AccessRequest>());
        var auditTask = SafeAuditAsync(db, auditFilter);

        await Task.WhenAll(membersTask, modsTask, usersTask, groupsTask, grolesTask, permsTask, reqsTask, auditTask);
        // the Procedures test accounts (§6): administrators see them (department "Test account"); workspace owners don't
        var members = (await membersTask).HideFrom(c.IsAdmin, x => x.Email).ToList();
        var mods = await modsTask;
        var users = (await usersTask).HideFrom(c.IsAdmin, x => x.Email).ToList();
        var groups = await groupsTask;
        var groles = await grolesTask;
        var perms = await permsTask;
        var reqs = await reqsTask;
        var audit = await auditTask;

        var permM = new Dictionary<string, Dictionary<string, bool>>();
        foreach (var p in PermissionCatalog.All)
            permM[p.Key] = roleIds.ToDictionary(r => r, r => perms.FirstOrDefault(x => x.Scope == "*" && x.Role == r && x.Permission == p.Key)?.Allowed ?? PermissionCatalog.Default(p.Key, r));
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
            P = users.OrderBy(u => u.IsAdmin ? 0 : 1).ThenBy(u => string.IsNullOrEmpty(u.DisplayName) ? u.Email : PersonName.Clean(u.DisplayName)).Select(u => new
            {
                n = string.IsNullOrWhiteSpace(u.DisplayName) ? NameFromEmail(u.Email) : PersonName.Clean(u.DisplayName),
                e = u.Email, d = u.Department, @ref = PersonName.RefOf(u.RefInd, u.DisplayName), mfa = u.TotpEnabled,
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
            // custom roles (everyone sees them so names show; only the administrator can change them)
            ROLES = customs.Select(x => new { id = x.Id, n = x.Name, d = x.Description, @base = x.Base }),
            PERM = new { M = permM, OV = permOv, reviewed = perms.Where(x => x.Role == Reviewed).Select(x => x.Permission).ToList() },
            reqs = reqs.Select(r => new { e = r.Email, n = r.Name, at = r.At.ToString("o"), day = FollowUps.DayTime(cfg, r.At), st = r.Status }),
        };
    }

    private static string Str(JsonNode? n, string key) => (n?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "")?.Trim() ?? "";

    private static async Task ApplyAsync(MongoStore db, Caller c, JsonObject body)
    {
        var all = await WorkspacesAsync(db);
        var vis = all.Where(w => c.IsAdmin || c.Managed.Contains(w.Id)).ToDictionary(w => w.Id);
        var wsName = (string id) => vis.TryGetValue(id, out var w) ? w.Name : id;
        var now = DateTime.UtcNow;
        var log = new List<(string? ws, string action, string detail)>();
        void Need(bool ok, string why) { if (!ok) throw new Forbidden(why); }
        bool CanWs(string ws) => c.IsAdmin || c.Managed.Contains(ws);

        // Nothing is written until every change has passed its checks (a rejected request changes nothing).
        var dirtyUsers = new HashSet<AppUser>(); var dirtyMembers = new HashSet<WorkspaceMember>(); var goneMembers = new List<string>();
        var newMods = new List<WorkspaceModule>(); var goneMods = new List<string>();
        var dirtyGroups = new HashSet<AccessGroup>(); var goneGroups = new List<string>();
        var dirtyGroupRoles = new HashSet<GroupRole>(); var goneGroupRoles = new List<string>();
        var dirtyPerms = new HashSet<RolePermission>(); var gonePerms = new List<string>();

        var users = (await db.Users.Find(FilterDefinition<AppUser>.Empty).ToListAsync()).ToDictionary(x => x.Email);
        var members = await db.Members.Find(FilterDefinition<WorkspaceMember>.Empty).ToListAsync();
        var modsAll = await db.Modules.Find(FilterDefinition<WorkspaceModule>.Empty).ToListAsync();
        string NameOf(string e) => users.TryGetValue(e, out var u) && !string.IsNullOrWhiteSpace(u.DisplayName) ? PersonName.Clean(u.DisplayName) : NameFromEmail(e);

        // ---------- custom roles: adds and changes first, so this same save can give them to people ----------
        var roles = await db.CustomRoles.Find(FilterDefinition<CustomRole>.Empty).ToListAsync();
        var roleBase = WsRoles.All.ToDictionary(r => r, r => r);
        foreach (var r in roles.Where(x => WsRoles.Bases.Contains(x.Base))) roleBase[r.Id] = r.Base;
        string RoleName(string r) => roles.FirstOrDefault(x => x.Id == r)?.Name ?? r;
        var dirtyRoles = new HashSet<CustomRole>(); var goneRoles = new List<CustomRole>();
        var rolesArr = body["ROLES"] as JsonArray;
        if (rolesArr != null)
        {
            var seenRoles = new HashSet<string>();
            foreach (var rn in rolesArr)
            {
                var id = Str(rn, "id"); var name = Str(rn, "n"); var desc = Str(rn, "d"); var bs = Str(rn, "base");
                var cur = roles.FirstOrDefault(x => x.Id == id);
                if (cur != null && !seenRoles.Add(id)) continue;
                if (cur != null && name == cur.Name && desc == cur.Description && bs == cur.Base) continue;
                Need(c.IsAdmin, "Only the administrator can add or change roles");
                if (name.Length == 0) throw new ArgumentException("Give the role a name");
                if (name.Length > 40) throw new ArgumentException("Keep the role's name to 40 characters");
                if (desc.Length > 200) throw new ArgumentException("Keep what the role is for to 200 characters");
                if (WsRoles.All.Concat(new[] { WsRoles.Admin, "Administrator" }).Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase))
                    || roles.Any(x => x.Id != id && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException($"There's already a role called “{name}”");
                if (cur == null)
                {
                    if (!RoleIdRx().IsMatch(id)) throw new ArgumentException("That new role has no valid id");
                    if (!WsRoles.Bases.Contains(bs)) throw new ArgumentException("A new role works like an Editor, a Contributor or a Viewer");
                    if (roles.Count >= 20) throw new ArgumentException("There can be at most 20 added roles");
                    cur = new CustomRole { Id = id, Name = name, Description = desc, Base = bs, CreatedAt = now, CreatedBy = c.Email };
                    roles.Add(cur); seenRoles.Add(id); roleBase[id] = bs; dirtyRoles.Add(cur);
                    log.Add((null, "role.add", $"Added the role {name} (works like {bs})"));
                }
                else
                {
                    if (bs.Length > 0 && bs != cur.Base) throw new ArgumentException($"What {cur.Name} works like can't be changed; add a new role instead");
                    if (name != cur.Name) log.Add((null, "role.update", $"Renamed the role {cur.Name} to {name}"));
                    if (desc != cur.Description) log.Add((null, "role.update", $"Changed what the role {name} is for"));
                    cur.Name = name; cur.Description = desc; dirtyRoles.Add(cur);
                }
            }
            foreach (var r in roles.Where(x => !seenRoles.Contains(x.Id)).ToList())
            {
                Need(c.IsAdmin, "Only the administrator can delete roles");
                goneRoles.Add(r); dirtyRoles.Remove(r);
            }
        }

        // ---------- people ----------
        var newOwner = new Dictionary<string, string>();
        if (body["P"] is JsonArray people)
            foreach (var pn in people)
            {
                if (pn is not JsonObject po) continue;
                var email = Str(po, "e").ToLowerInvariant();
                if (!EmailRx().IsMatch(email) || email.Length > 256) throw new ArgumentException($"“{email}” isn't a valid email address");
                var n = PersonName.Clean(Str(po, "n")); if (n.Length > 256) n = n[..256];
                var d = Str(po, "d"); var rf = Str(po, "ref"); var pw = po["_pw"] is JsonValue pv && pv.TryGetValue<string>(out var pws) ? pws : "";
                var st = Str(po, "st").Equals("Suspended", StringComparison.OrdinalIgnoreCase) ? "suspended" : "active";
                DateTime? exp = DateTime.TryParseExact(Str(po, "exp"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var ex) ? ex : null;
                var want = new Dictionary<string, string>();
                if (po["r"] is JsonObject ro)
                    foreach (var (ws, rv) in ro)
                    {
                        var role = rv is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
                        if (role.Length == 0) continue;
                        if (!roleBase.ContainsKey(role)) throw new ArgumentException($"Unknown role “{role}”");
                        want[ws] = role;
                    }

                if (!users.TryGetValue(email, out var u))
                {
                    Need(c.IsAdmin || (want.Count > 0 && want.All(x => c.Managed.Contains(x.Key) && x.Value != WsRoles.Owner)), "Only the administrator can add people to the directory without a role in your workspace");
                    u = new AppUser { Email = email, DisplayName = n, Department = d, DepartmentByAdmin = d.Length > 0, RefInd = rf.Length > 0 ? rf : PersonName.Tidy(Str(po, "n")).Ref, Status = st, AccessEnds = exp, Role = Roles.Viewer, CreatedBy = c.Email };
                    // contractors (not single sign-on) get a username + temporary password; two-step is set up at first sign-in
                    if (pw.Length > 0 && !await IsStaffAsync(db, email))
                    {
                        Need(c.IsAdmin, "Only the administrator can create contractor sign-ins");
                        if (pw.Length < 10) throw new ArgumentException("Passwords need at least 10 characters");
                        u.IsLocal = true; u.PasswordHash = new Microsoft.AspNetCore.Identity.PasswordHasher<AppUser>().HashPassword(u, pw);
                    }
                    dirtyUsers.Add(u); users[email] = u;
                    log.Add((want.Keys.FirstOrDefault(x => !c.IsAdmin), "person.add", $"Added {(n.Length > 0 ? n : email)} ({email}) to the directory"));
                }
                else
                {
                    // the page shows tidied names and codes; a stored "Arinze, Oliver (NPO/231) NLNGBNY" coming back as
                    // "Oliver Arinze" / NPO/231 is not a change (otherwise a workspace manager's save would be refused)
                    var changed = (n.Length > 0 && n != u.DisplayName && n != PersonName.Clean(u.DisplayName)) || d != u.Department
                        || (rf != u.RefInd && rf != PersonName.RefOf(u.RefInd, u.DisplayName)) || exp?.Date != u.AccessEnds?.Date;
                    var stChanged = st != u.Status;
                    if (changed || stChanged)
                    {
                        Need(c.IsAdmin, "Only the administrator can change a person's details");
                        if (stChanged && u.IsAdmin && st == "suspended") throw new ArgumentException("The administrator can't be suspended");
                        if (n.Length > 0) u.DisplayName = n;
                        if (d != u.Department) { u.Department = d; u.DepartmentByAdmin = true; } // sign-in won't overwrite a corrected department
                        u.RefInd = rf; u.AccessEnds = exp; u.Status = st; dirtyUsers.Add(u);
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
                    if (wv == null) { goneMembers.Add(m!.Id); dirtyMembers.Remove(m); members.Remove(m); }
                    else if (m == null) { m = new WorkspaceMember { WorkspaceId = ws, Email = email, Role = wv, UpdatedAt = now, UpdatedBy = c.Email }; dirtyMembers.Add(m); members.Add(m); }
                    else { m.Role = wv; m.UpdatedAt = now; m.UpdatedBy = c.Email; dirtyMembers.Add(m); }
                    if (wv == WsRoles.Owner) newOwner[ws] = email;
                    log.Add((ws, "role", $"{NameOf(email)} · {wsName(ws)}: {(wv == null ? "default (follows their group)" : RoleName(wv))}"));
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
                    if (!users.ContainsKey(owner)) { if (!EmailRx().IsMatch(owner)) throw new ArgumentException("Pick the new Owner from the directory"); var nu = new AppUser { Email = owner, Role = Roles.Viewer, CreatedBy = c.Email }; dirtyUsers.Add(nu); users[owner] = nu; }
                    var m = members.FirstOrDefault(x => x.WorkspaceId == id && x.Email == owner);
                    if (m == null) { m = new WorkspaceMember { WorkspaceId = id, Email = owner, Role = WsRoles.Owner, UpdatedAt = now, UpdatedBy = c.Email }; dirtyMembers.Add(m); members.Add(m); }
                    else { m.Role = WsRoles.Owner; m.UpdatedAt = now; m.UpdatedBy = c.Email; dirtyMembers.Add(m); }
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
                        if (on) newMods.Add(new WorkspaceModule { WorkspaceId = id, Module = mod });
                        else goneMods.Add(modsAll.First(x => x.WorkspaceId == id && x.Module == mod).Id);
                        log.Add((id, "module", $"{ModLabel[mod]} turned {(on ? "on" : "off")} in {wsName(id)}"));
                    }
                }
            }
        // one Owner per workspace: the previous Owner stays on as an Editor
        foreach (var (ws, email) in newOwner)
            foreach (var m in members.Where(x => x.WorkspaceId == ws && x.Role == WsRoles.Owner && x.Email != email))
            { m.Role = WsRoles.Editor; m.UpdatedAt = now; m.UpdatedBy = c.Email; dirtyMembers.Add(m); log.Add((ws, "role", $"{NameOf(m.Email)} · {wsName(ws)}: Editor (was Owner)")); }

        // ---------- company groups ----------
        if (body["G"] is JsonArray gArr)
        {
            var groups = await db.Groups.Find(FilterDefinition<AccessGroup>.Empty).ToListAsync();
            var groles = await db.GroupRoles.Find(FilterDefinition<GroupRole>.Empty).ToListAsync();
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
                    dirtyGroups.Add(gr); groups.Add(gr);
                    log.Add((null, "group.add", $"Added the group {name} ({string.Join(", ", doms.Select(x => "@" + x))})"));
                }
                else if ((name.Length > 0 && name != gr.Name) || string.Join(',', doms) != gr.Domains)
                {
                    Need(c.IsAdmin, "Only the administrator can change a group's name or domains");
                    if (name.Length > 0) gr.Name = name; gr.Domains = string.Join(',', doms); dirtyGroups.Add(gr);
                    log.Add((null, "group.update", $"Updated the group {gr.Name}"));
                }
                if (c.IsAdmin) { gr.SortOrder = order; dirtyGroups.Add(gr); }
                order++; seen.Add(gr.Id);
                foreach (var ws in vis.Keys)
                {
                    var cur = groles.FirstOrDefault(x => x.GroupId == gr.Id && x.WorkspaceId == ws);
                    var wv = gn?["r"]?[ws] is JsonValue v2 && v2.TryGetValue<string>(out var s2) && s2.Length > 0 ? s2 : null;
                    if (cur?.Role == wv) continue;
                    Need(CanWs(ws), "You can only change group defaults in a workspace you own");
                    if (wv != null && !WsRoles.ForGroups.Contains(wv)) throw new ArgumentException("A group can give Contributor or Viewer");
                    if (wv == null) { goneGroupRoles.Add(cur!.Id); dirtyGroupRoles.Remove(cur); groles.Remove(cur); }
                    else if (cur == null) { cur = new GroupRole { GroupId = gr.Id, WorkspaceId = ws, Role = wv }; dirtyGroupRoles.Add(cur); groles.Add(cur); }
                    else { cur.Role = wv; dirtyGroupRoles.Add(cur); }
                    log.Add((ws, "group.role", $"{gr.Name} · {wsName(ws)}: {wv ?? "No access"}"));
                }
            }
            // Never wipe every group because the client sent an empty G (e.g. after a failed load).
            if (c.IsAdmin && seen.Count > 0)
                foreach (var gr in groups.Where(x => !seen.Contains(x.Id)).ToList())
                {
                    foreach (var gro in groles.Where(x => x.GroupId == gr.Id)) { goneGroupRoles.Add(gro.Id); dirtyGroupRoles.Remove(gro); }
                    goneGroups.Add(gr.Id); dirtyGroups.Remove(gr);
                    log.Add((null, "group.remove", $"Removed the group {gr.Name}"));
                }
        }

        // ---------- permissions ----------
        if (body["PERM"] is JsonObject perm)
        {
            var rows = await db.Permissions.Find(FilterDefinition<RolePermission>.Empty).ToListAsync();
            if (perm["M"] is JsonObject pm)
                foreach (var p in PermissionCatalog.All)
                    foreach (var role in roleBase.Keys)
                    {
                        if (pm[p.Key]?[role] is not JsonValue v || !v.TryGetValue<bool>(out var want)) continue;
                        if (PermissionCatalog.Locked(p.Key, role)) continue;
                        var row = rows.FirstOrDefault(x => x.Scope == "*" && x.Role == role && x.Permission == p.Key);
                        var have = row?.Allowed ?? PermissionCatalog.Default(p.Key, role);
                        if (have == want) continue;
                        Need(c.IsAdmin, "Only the administrator can change the all-workspace permissions");
                        if (want == PermissionCatalog.Default(p.Key, role)) { gonePerms.Add(row!.Id); dirtyPerms.Remove(row); rows.Remove(row); }
                        else if (row == null) { row = new RolePermission { Scope = "*", Role = role, Permission = p.Key, Allowed = want }; dirtyPerms.Add(row); rows.Add(row); }
                        else { row.Allowed = want; dirtyPerms.Add(row); }
                        log.Add((null, "permission", $"All workspaces · {RoleName(role)}: “{p.Label}” turned {(want ? "on" : "off")}"));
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
                        var parts = k.Split('|'); if (parts.Length != 2 || !PermissionCatalog.ByKey.TryGetValue(parts[0], out var p) || !roleBase.ContainsKey(parts[1])) continue;
                        if (PermissionCatalog.Locked(parts[0], parts[1])) continue;
                        var row = cur.FirstOrDefault(x => x.Permission == parts[0] && x.Role == parts[1]);
                        bool? want = wantMap.TryGetValue(k, out var w) ? w : null;
                        if (row?.Allowed == want) continue;
                        Need(CanWs(ws), "You can only fine-tune permissions in a workspace you own");
                        if (want == null) { gonePerms.Add(row!.Id); dirtyPerms.Remove(row); rows.Remove(row); log.Add((ws, "permission", $"{wsName(ws)} · {RoleName(parts[1])}: “{p.Label}” follows all workspaces")); continue; }
                        if (row == null) { row = new RolePermission { Scope = ws, Role = parts[1], Permission = parts[0], Allowed = want.Value }; dirtyPerms.Add(row); rows.Add(row); }
                        else { row.Allowed = want.Value; dirtyPerms.Add(row); }
                        log.Add((ws, "permission", $"{wsName(ws)} · {RoleName(parts[1])}: “{p.Label}” turned {(want.Value ? "on" : "off")}"));
                    }
                }
            if (perm["reviewed"] is JsonArray rv)
                foreach (var k in rv.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Where(ModLabel.ContainsKey))
                    if (!rows.Any(x => x.Role == Reviewed && x.Permission == k))
                    {
                        Need(c.IsAdmin, "Only the administrator can review a new module's defaults");
                        dirtyPerms.Add(new RolePermission { Scope = "*", Role = Reviewed, Permission = k, Allowed = true });
                        log.Add((null, "permission", $"Reviewed defaults for the new module “{ModLabel[k]}”"));
                    }
        }

        // ---------- custom roles being deleted: refused while anyone still has one ----------
        if (goneRoles.Count > 0)
        {
            var gone = goneRoles.Select(x => x.Id).ToHashSet();
            var held = members.Where(x => gone.Contains(x.Role)).ToList();
            if (held.Count > 0)
            {
                var r = goneRoles.First(x => x.Id == held[0].Role);
                throw new ArgumentException($"{r.Name} can't be deleted while {held.Count} {(held.Count == 1 ? "person has" : "people have")} it. Give them another role first.");
            }
            if (await db.GroupRoles.Find(x => gone.Contains(x.Role)).AnyAsync()) throw new ArgumentException("A company group still gives that role");
            // its permission ticks go with it
            var permRows = await db.Permissions.Find(x => gone.Contains(x.Role)).ToListAsync();
            foreach (var row in permRows) { gonePerms.Add(row.Id); dirtyPerms.RemoveWhere(x => x.Id == row.Id); }
            dirtyPerms.RemoveWhere(x => gone.Contains(x.Role));
            foreach (var r in goneRoles) log.Add((null, "role.remove", $"Deleted the role {r.Name}"));
        }

        // ---------- write: removals first, then upserts, then the audit trail ----------
        if (goneMembers.Count > 0) await db.Members.DeleteManyAsync(x => goneMembers.Contains(x.Id));
        if (goneMods.Count > 0) await db.Modules.DeleteManyAsync(x => goneMods.Contains(x.Id));
        if (goneGroupRoles.Count > 0) await db.GroupRoles.DeleteManyAsync(x => goneGroupRoles.Contains(x.Id));
        if (goneGroups.Count > 0) await db.Groups.DeleteManyAsync(x => goneGroups.Contains(x.Id));
        if (gonePerms.Count > 0) await db.Permissions.DeleteManyAsync(x => gonePerms.Contains(x.Id));
        var upsert = new ReplaceOptions { IsUpsert = true };
        foreach (var u in dirtyUsers) await db.UpsertUserAsync(u);
        foreach (var m in dirtyMembers) await db.UpsertMemberAsync(m);
        foreach (var m in newMods) { m.EnsureId(); await db.Modules.ReplaceOneAsync(x => x.Id == m.Id, m, upsert); }
        foreach (var gr in dirtyGroups) await db.Groups.ReplaceOneAsync(x => x.Id == gr.Id, gr, upsert);
        foreach (var gr in dirtyGroupRoles) { gr.EnsureId(); await db.GroupRoles.ReplaceOneAsync(x => x.Id == gr.Id, gr, upsert); }
        foreach (var p in dirtyPerms) { p.EnsureId(); await db.Permissions.ReplaceOneAsync(x => x.Id == p.Id, p, upsert); }
        foreach (var r in goneRoles) await db.CustomRoles.DeleteOneAsync(x => x.Id == r.Id);
        foreach (var r in dirtyRoles) await db.CustomRoles.ReplaceOneAsync(x => x.Id == r.Id, r, upsert);
        if (goneRoles.Count > 0 || dirtyRoles.Count > 0) await db.LoadCustomRolesAsync();
        foreach (var (ws, action, detail) in log)
            await db.InsertAuditAsync(new AuditEntry { At = now, Actor = c.Email, ActorName = c.Name, WorkspaceId = ws, Action = action, Detail = detail.Length > 2000 ? detail[..2000] : detail });
    }
}
