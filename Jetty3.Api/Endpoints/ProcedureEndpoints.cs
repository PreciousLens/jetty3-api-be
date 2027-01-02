using System.Globalization;
using System.Security.Claims;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Procedures tab (#procedures): approved procedures and their runs, kept in their own collections.
/// The screens send one action at a time with a client-made id (cid) and get back the procedure as the server now has it.
/// Who may do what comes from Settings › Roles, "Procedures" (proc.see, proc.perform, proc.verify, …); a step is signed
/// by the person assigned to its role in the run's crew. Sign-offs, holds, deviations and the activity log are never edited;
/// times are the server's. The tab only works where the "proc" module is switched on (on by default; an administrator can switch it off),
/// and only for administrators until Procedures:OpenToAll is set (AccessService.ProceduresOpenAsync).</summary>
public static partial class ProcedureEndpoints
{
    private const int MaxText = 4000, MaxReason = 1000, MaxFiles = 6, KeepCids = 400, UndoSeconds = 20;
    private const long MaxFileBytes = 15L * 1024 * 1024;
    private static readonly string[] PermNames = { "see", "perform", "verify", "redo", "release", "closeout", "write", "own", "review", "approve" };
    private static readonly string[] StepRoles = { "panel", "field", "super" };
    private static readonly Dictionary<string, string> RoleLabel = new() { ["panel"] = "Panel", ["field"] = "Field", ["super"] = "Supervisor" };
    private static int _indexes;

    public record CommentBody(string? Cid, string? RunId, string? Text, string[]? Mentions, string[]? Files);
    public record EditBody(string? Text);
    public record SignBody(string? Cid, string? RunId, double? Value, CommentBody? Comment);
    public record ActBody(string? Cid, string? RunId, string? Reason, string? To, string? Note, System.Text.Json.JsonElement? Value, bool? Ok, CommentBody? Comment);
    public record CidBody(string? Cid, string? RunId);
    /// <summary>a line-up item (9.4az): I is its place in the list; Act ok | no | found | note | set | accept | undo</summary>
    private static string Or(string a, string b) => a.Length > 0 ? a : b;
    public record LuBody(string? Cid, string? RunId, int? I, string? Act, string? Found, string? Note);
    public record TagBody(string[]? Roles, string? Pos);
    public record NewReading(string? Label, string? Unit, double? Min, double? Max);
    public record NewStep(string? Ref, string? Section, string? Text, string? Role, string? Caution, NewReading? Reading, bool? Photo, bool? Note, bool? Verify,
        bool? HoldPoint, bool? Free, string? After, string? Flag);
    public record NewSection(string? Key, string? Title);
    public record NewHazard(string? Title, string? Text);
    public record NewRef(string? Kind, string? Text);
    public record NewOverview(string[]? Purpose, string[]? Prerequisites, string? Start, string? End, NewHazard[]? Hazards, string? Ppe, NewRef[]? References);
    public record NewContent(string? OverviewNum, NewOverview? Overview, NewSection[]? Sections, NewStep[]? Steps, string? Num = null, EdDocB? Doc = null);
    /// <summary>a numbering style as stored ("" = the house style)</summary>
    internal static string NumOf(string? s) => s is "dec" or "alpha" or "chalpha" ? s : "";
    public record NewBody(string? Cid, string? Start, string? Route, string? From, string? Title, string? Code, string? Type, string? Originator,
        string? Rev, string? ApprovedOn, string[]? ApprovedBy, string[]? Reviewers, string[]? Approvers, int? ReviewDays, int? ApproveDays, string? File, NewContent? Content);
    private const int MaxSteps = 2000, MaxSections = 200;
    /// <summary>the crew for a run: emails of members; Panel or Field may instead be someone without an app account (PanelGuest,
    /// FieldGuest); Extra fills the procedure's extra crew roles, each with a member's email or a name (30 Dec)</summary>
    public record CrewBody(string? Lead, string? Panel, string? Field, GuestBody? PanelGuest = null, GuestBody? FieldGuest = null, ExtraBody[]? Extra = null);
    public record GuestBody(string? Name, string? Company, string? Phone);
    public record ExtraBody(string? Role, string? Email, GuestBody? Guest);
    public record StartBody(string? Cid, CrewBody? Crew, string? Reason);
    public record RunBody(string? Cid, string? RunId, string? Reason, string? Note);

    /// <summary>The caller: role in the workspace, the procedure permissions it has, and how the caller is named.</summary>
    private sealed record Ctx(string Role, string Ws, string Email, string Name, HashSet<string> Perms, List<string> StepRoles)
    {
        public bool Can(string p) => Perms.Contains(p) || Perms.Contains("admin");
        /// <summary>sees drafts and procedures in review, not only approved ones</summary>
        public bool Docs => Can("write") || Can("own") || Can("review") || Can("approve");
        public ProcPersonDoc Me => new() { Name = Name, Email = Email };
    }

    private static string Clean(string? s, int max) { s = (s ?? "").Trim(); return s.Length > max ? s[..max] : s; }
    private static bool Same(string? a, string? b) => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
    private static IResult No(string msg) => Results.Json(new { message = msg }, statusCode: 403);
    private static IResult Conflict(string msg) => Results.Json(new { message = msg }, statusCode: 409);
    private static IResult Bad(string msg) => Results.BadRequest(new { message = msg });
    private static IResult Gone(string msg = "This procedure isn't here.") => Results.NotFound(new { message = msg });
    private static string Num(double v) => v.ToString("0.############", CultureInfo.InvariantCulture);
    /// <summary>times in messages: Nigeria (UTC+1, no daylight saving)</summary>
    private static string Hhmm(DateTime? t) => t == null ? "" : DateTime.SpecifyKind(t.Value, DateTimeKind.Utc).AddHours(1).ToString("HH:mm", CultureInfo.InvariantCulture);
    private static string Utc(DateTime? t) => t == null ? "" : DateTime.SpecifyKind(t.Value, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static async Task EnsureIndexesAsync(MongoStore db)
    {
        if (Interlocked.Exchange(ref _indexes, 1) == 1) return;
        try
        {
            await db.Procedures.Indexes.CreateOneAsync(new CreateIndexModel<Procedure>(Builders<Procedure>.IndexKeys.Ascending(x => x.WorkspaceId)));
            await db.ProcRuns.Indexes.CreateOneAsync(new CreateIndexModel<ProcRun>(Builders<ProcRun>.IndexKeys.Ascending(x => x.ProcedureId).Descending(x => x.StartedAt)));
            await db.ProcComments.Indexes.CreateOneAsync(new CreateIndexModel<ProcCommentDoc>(Builders<ProcCommentDoc>.IndexKeys.Ascending(x => x.RunId).Ascending(x => x.Ref)));
            await db.ProcComments.Indexes.CreateOneAsync(new CreateIndexModel<ProcCommentDoc>(Builders<ProcCommentDoc>.IndexKeys.Ascending(x => x.RunId).Ascending(x => x.Cid),
                new CreateIndexOptions<ProcCommentDoc> { Unique = true, PartialFilterExpression = Builders<ProcCommentDoc>.Filter.Exists(x => x.Cid) }));
            await db.ProcEvents.Indexes.CreateOneAsync(new CreateIndexModel<ProcEventDoc>(Builders<ProcEventDoc>.IndexKeys.Ascending(x => x.ProcedureId).Descending(x => x.At)));
            await db.ProcPeople.Indexes.CreateOneAsync(new CreateIndexModel<ProcPersonTag>(Builders<ProcPersonTag>.IndexKeys.Ascending(x => x.WorkspaceId)));
            await db.Procedures.Indexes.CreateOneAsync(new CreateIndexModel<Procedure>(Builders<Procedure>.IndexKeys.Ascending(x => x.WorkspaceId).Ascending(x => x.CreatedBy).Ascending(x => x.Cid),
                new CreateIndexOptions<Procedure> { Unique = true, PartialFilterExpression = Builders<Procedure>.Filter.Exists(x => x.Cid) }));
            await db.ProcRuns.Indexes.CreateOneAsync(new CreateIndexModel<ProcRun>(Builders<ProcRun>.IndexKeys.Ascending(x => x.Live),
                new CreateIndexOptions<ProcRun> { Unique = true, PartialFilterExpression = Builders<ProcRun>.Filter.Exists(x => x.Live) }));
        }
        catch { _indexes = 0; /* not essential: try again next time */ }
    }

    /// <summary>The procedure permissions a workspace role has: one read (same rule as AccessService.AllowedAsync: the workspace's
    /// row, then "*", then the default). Administrators have all of them.</summary>
    private static async Task<HashSet<string>> PermsAsync(MongoStore db, string role, string ws)
    {
        var perms = new HashSet<string>();
        // 2 Jan (user): a workspace owner can do everything an administrator can in Procedures too
        if (role == WsRoles.Admin || role == WsRoles.Owner) { perms.Add("admin"); foreach (var p in PermNames) perms.Add(p); return perms; }
        var rows = await db.Permissions.Find(x => x.Role == role && (x.Scope == ws || x.Scope == "*") && x.Permission.StartsWith("proc.")).ToListAsync();
        foreach (var p in PermNames)
        {
            var key = "proc." + p;
            if (PermissionCatalog.Locked(key, role)) { perms.Add(p); continue; }
            var o = rows.FirstOrDefault(x => x.Permission == key && x.Scope == ws) ?? rows.FirstOrDefault(x => x.Permission == key && x.Scope == "*");
            if (o?.Allowed ?? PermissionCatalog.Default(key, role)) perms.Add(p);
        }
        return perms;
    }

    /// <summary>null = no access, the module is off (an administrator may still look), or Procedures is still limited to
    /// administrators (AccessService.ProceduresOpenAsync).</summary>
    private static async Task<Ctx?> CtxAsync(MongoStore db, AccessService access, ClaimsPrincipal user, string ws)
    {
        var role = await access.RoleInAsync(user, ws);
        if (role == null) return null;
        if (!await access.ProceduresOpenAsync(user)) return null;
        if (role != WsRoles.Admin && !await db.Modules.Find(x => x.Id == WorkspaceModule.Key(ws, "proc")).AnyAsync()) return null;
        var email = user.Email();
        var perms = TestAccounts.PermsFor(email) ?? await PermsAsync(db, role, ws);
        if (!perms.Contains("see")) return null;
        var me = await access.CachedUserAsync(email); // already read for the access check
        var (dirName, _) = PersonName.Tidy(me?.DisplayName);
        var name = dirName.Length > 0 ? dirName : PersonName.Tidy(user.DisplayName()).Name;
        if (name.Length == 0 || name.Contains('@')) name = AccessEndpoints.NameFromEmail(email);
        var tag = await db.ProcPeople.Find(x => x.Id == ProcPersonTag.Key(ws, email)).FirstOrDefaultAsync();
        return new Ctx(role, ws, email, name, perms, tag?.Roles ?? new());
    }

    /* ---------- the run's rules (the screens follow the same ones in view-rules.ts) ---------- */

    private static ProcStepState? StateOf(ProcRun? r, string reff) => r?.Steps.FirstOrDefault(x => x.Ref == reff);
    private static bool IsDone(ProcRun? r, string reff) => StateOf(r, reff)?.Status == "done";
    private static IEnumerable<ProcStepDoc> StepsIn(Procedure p, string section) => p.Steps.Where(s => s.Section == section);
    private static bool SectionDone(Procedure p, ProcRun? r, string key) => StepsIn(p, key).All(s => IsDone(r, s.Ref));

    /// <summary>the step above, a named step, the whole previous activity (first step of an activity), or nothing (free)</summary>
    private static bool PrereqMet(Procedure p, ProcRun r, ProcStepDoc s)
    {
        if (s.Free) return true;
        if (s.After.Length > 0) return p.Steps.All(x => x.Ref != s.After) || IsDone(r, s.After);
        var list = StepsIn(p, s.Section).ToList(); var i = list.IndexOf(s);
        if (i > 0) return IsDone(r, list[i - 1].Ref);
        var si = p.Sections.FindIndex(x => x.Key == s.Section);
        return si <= 0 || SectionDone(p, r, p.Sections[si - 1].Key);
    }

    private static string? CurrentRef(Procedure p, ProcRun? r)
    {
        if (r == null || r.State is not ("running" or "paused")) return null;
        var live = p.Sections.FirstOrDefault(x => !SectionDone(p, r, x.Key))?.Key;
        if (live == null) return null;
        return StepsIn(p, live).FirstOrDefault(s => StateOf(r, s.Ref)?.Status == "signed" || (StateOf(r, s.Ref) == null && PrereqMet(p, r, s)))?.Ref;
    }

    private static bool IsMe(Ctx c, ProcPersonDoc? x) => x != null && Same(x.Email, c.Email);
    private static ProcPersonDoc? Assignee(ProcRun r, ProcStepDoc s) => r.Crew.GetValueOrDefault(s.Role);
    /// <summary>the person doing the step; for a crew member without an app account, the shift lead acts for them (30 Dec)</summary>
    private static bool Assigned(Ctx c, ProcRun r, ProcStepDoc s) =>
        Assignee(r, s) is { } a && (a.Guest ? IsMe(c, r.Crew.GetValueOrDefault("lead")) : c.Can("perform") && IsMe(c, a));
    /// <summary>on the run's crew with an app account: a step role, the shift lead or one of the extra roles</summary>
    private static bool OnCrew(Ctx c, ProcRun r) => r.Crew.Values.Any(x => IsMe(c, x)) || (r.Extra ?? new()).Any(x => IsMe(c, x.Person));
    private static ProcHandoverDoc? PendingHandover(ProcRun r, string role) => r.Handovers.FirstOrDefault(h => h.Role == role && h.AcceptedAt == null);
    /// <summary>answers deviations and does independent checks: the run's shift lead; with no lead, anyone on the crew who can verify</summary>
    private static bool Reviewer(Ctx c, ProcRun r) =>
        c.Can("verify") && (r.Crew.TryGetValue("lead", out var lead) ? IsMe(c, lead) : r.Crew.Values.Any(x => IsMe(c, x)));
    private static string PosOf(Ctx c, ProcRun r) => r.Crew.Values.FirstOrDefault(x => IsMe(c, x))?.Pos is { Length: > 0 } pos ? pos : c.Role;
    private static ProcPersonDoc By(Ctx c, ProcRun r) => new() { Name = c.Name, Email = c.Email, Pos = PosOf(c, r) };

    /* ---------- what the screens get ---------- */

    private static object Person(ProcPersonDoc? x) => x == null ? null! : x.Guest
        ? new { name = x.Name, email = "", pos = x.Pos.Length > 0 ? x.Pos : null, guest = true, company = x.Company.Length > 0 ? x.Company : null, phone = x.Phone.Length > 0 ? x.Phone : null }
        : x.Pos.Length > 0 ? new { name = x.Name, email = x.Email, pos = x.Pos } : new { name = x.Name, email = x.Email };

    private static object Me(Ctx c) => new { email = c.Email, name = c.Name, perms = c.Perms.OrderBy(x => x).ToList(), stepRoles = c.StepRoles.Select(x => RoleLabel.GetValueOrDefault(x, x)).ToList(), manage = Manager(c) };
    /// <summary>an administrator or the workspace owner: may sign off any step of a run for the person it is assigned to (31 Dec)</summary>
    private static bool Manager(Ctx c) => WsRoles.CanManage(c.Role);

    private static object Cfg(string scope) => new
    {
        scope,
        types = ProcTypes.Select(t => new { name = t.Name, desc = t.Desc, linksToWefs = t.Once, repeatable = !t.Once, onDemand = t.OnDemand, practise = t.Practise, reviewMonths = t.ReviewMonths }).ToArray(),
    };

    private static object? RunRow(Procedure p, ProcRun? r)
    {
        if (r == null) return null;
        var done = p.Steps.Count(s => IsDone(r, s.Ref)); var at = CurrentRef(p, r);
        var s0 = at == null ? null : p.Steps.First(s => s.Ref == at); var with = s0 == null ? null : Assignee(r, s0);
        return new
        {
            id = r.Id, state = r.State, done, total = p.Steps.Count, at,
            with = with == null ? null : new { name = with.Name, email = with.Email, role = RoleLabel.GetValueOrDefault(s0!.Role, s0.Role) },
            completedAt = r.CompletedAt == null ? null : Utc(r.CompletedAt), closedAt = r.ClosedAt == null ? null : Utc(r.ClosedAt),
        };
    }

    private static object Step(ProcStepDoc s) => new
    {
        @ref = s.Ref, section = s.Section, text = s.Text, role = s.Role,
        caution = s.Caution.Length > 0 ? s.Caution : null,
        // the Information: the run view shows the drawing references written in it (P&ID and line number; 2 Jan)
        info = s.Info.Length > 0 ? s.Info : null,
        reading = s.Reading == null ? null : new { label = s.Reading.Label, unit = s.Reading.Unit, min = s.Reading.Min, max = s.Reading.Max },
        photo = s.Photo, note = s.Note, verify = s.Verify, holdPoint = s.HoldPoint, free = s.Free,
        after = s.After.Length > 0 ? s.After : null, pid = s.Pid, flag = s.Flag.Length > 0 ? s.Flag : null,
        no = s.No.Length > 0 ? s.No : null, head = s.Head.Length > 0 ? s.Head : null, lineup = LineupJson(s.Lineup),
    };

    private static object Comment(ProcCommentDoc x, Ctx c) => new
    {
        id = x.Id, by = Person(x.By), at = Utc(x.At),
        text = x.Text.Length > 0 ? x.Text : null,
        files = x.Files.Count > 0 ? x.Files.Select(f => new { id = f.Id, name = f.Name, type = f.Type, size = f.Size }) : null,
        mentions = x.Mentions.Count > 0 ? x.Mentions : null,
        sys = x.Sys.Length > 0 ? x.Sys : null,
        edited = x.EditedAt != null, mine = x.Sys.Length == 0 && IsMe(c, x.By),
    };

    private static async Task<object> DetailAsync(MongoStore db, Ctx c, Procedure p, ProcRun? r)
    {
        var num = p.Num.Length > 0 ? p.Num : NumOf((await RulesOfAsync(db, c.Ws))?.Num) is { Length: > 0 } hn ? hn : "dec";
        var tags = await db.ProcPeople.Find(x => x.WorkspaceId == c.Ws && x.Roles.Count > 0).ToListAsync();
        var emails = tags.Select(t => t.Email).ToList();
        var names = (await db.Users.Find(x => emails.Contains(x.Email)).Project(x => new { x.Email, x.DisplayName }).ToListAsync())
            .ToDictionary(x => x.Email, x => PersonName.Tidy(x.DisplayName).Name, StringComparer.OrdinalIgnoreCase);
        var comments = r == null ? new() : await db.ProcComments.Find(x => x.RunId == r.Id && !x.Deleted).SortBy(x => x.At).ToListAsync();
        var read = await db.ProcReads.Find(x => x.Id == ProcReadDoc.Key(p.Id, p.Rev, c.Email)).AnyAsync();
        var closed = await db.ProcRuns.Find(x => x.ProcedureId == p.Id && x.State == "closed_out").SortByDescending(x => x.ClosedAt).Project(x => x.ClosedAt).ToListAsync();
        // who can be put on the crew: only worked out for someone about to start a run. Every member of the workspace (30 Dec:
        // nobody could be chosen while nobody was tagged); the step-role tags only put people first in the picker.
        var startable = p.Status == "approved" && (c.Can("release") || c.Can("verify")) && r?.State is not ("running" or "paused" or "complete");
        var pick = !startable ? null : (await MembersAsync(db, c.Ws, withTest: c.Role == WsRoles.Admin /* the test accounts stay with app administrators */)).Select(m => (m, t: tags.FirstOrDefault(t => Same(t.Email, m.Email))))
            .Select(x => new { name = x.m.Name, email = x.m.Email, pos = x.m.Pos.Length > 0 ? x.m.Pos : null, roles = x.t?.Roles ?? new List<string>(), perform = x.m.Perform, verify = x.m.Verify }).ToList();
        return new
        {
            runInfo = new { once = IsOnceType(p.Type), closedRuns = closed.Count, lastClosedAt = closed.Count > 0 && closed[0] != null ? Utc(closed[0]) : null },
            crewPick = pick,
            me = Me(c), now = Utc(DateTime.UtcNow),
            labels = new { reviewer = "Shift lead", deviation = "Report Deviation" },
            people = tags.Select(t => new
            {
                name = names.TryGetValue(t.Email, out var n) && n.Length > 0 ? n : AccessEndpoints.NameFromEmail(t.Email),
                email = t.Email, pos = t.Pos.Length > 0 ? t.Pos : null, roles = t.Roles,
            }),
            overviewRead = read,
            proc = new
            {
                id = p.Id, code = p.Code, title = p.Title, rev = p.Rev, type = p.Type, status = p.Status, signedPdf = p.SignedPdf.Length > 0, route = p.Route,
                crewRoles = p.Overview?.CrewRoles is { Count: > 0 } crs ? crs : null, // extra crew roles, filled at Start Run (30 Dec)
                pdfId = p.SignedPdf.Length > 0 ? p.SignedPdf : null, // the side panel's Signed copy (PDF) (30 Dec)
                overviewNum = p.OverviewNum, num, sections = p.Sections.Select(x => new { key = x.Key, title = x.Title, id = SecId(x), no = x.No.Length > 0 ? x.No : null,
                    notes = (x.Notes ?? new()).Select(NoteJson), initLabel = x.InitLabel.Length > 0 ? x.InitLabel : null, finLabel = x.FinLabel.Length > 0 ? x.FinLabel : null }), steps = p.Steps.Select(Step),
                overview = p.Overview == null ? null : new
                {
                    purpose = p.Overview.Purpose, prerequisites = p.Overview.Prerequisites,
                    start = p.Overview.Start.Length > 0 ? p.Overview.Start : null, end = p.Overview.End.Length > 0 ? p.Overview.End : null,
                    hazards = p.Overview.Hazards.Select(h => new { title = h.Title, text = h.Text }),
                    ppe = p.Overview.Ppe.Length > 0 ? p.Overview.Ppe : null,
                    references = p.Overview.References.Select(x => new { kind = x.Kind, text = x.Text }),
                    parts = p.Overview.Parts is { Count: > 0 } ps ? ps.Select(x => new { n = x.N, title = x.Title, kind = x.Kind, blocks = x.Blocks.Select(BlockJson) }) : null,
                    apps = p.Overview.Apps is { Count: > 0 } aps ? aps.Select(x => new { id = x.Id, key = x.Key, title = x.Title, kind = x.Kind, blocks = x.Blocks.Select(BlockJson) }) : null,
                },
            },
            run = r == null ? null : new
            {
                id = r.Id, state = r.State, startedAt = r.StartedAt == null ? null : Utc(r.StartedAt),
                startedBy = r.StartedBy == null ? null : Person(r.StartedBy), reason = r.Reason.Length > 0 ? r.Reason : null,
                completedAt = r.CompletedAt == null ? null : Utc(r.CompletedAt), closedAt = r.ClosedAt == null ? null : Utc(r.ClosedAt),
                closedBy = r.ClosedBy == null ? null : Person(r.ClosedBy), closeNote = r.CloseNote.Length > 0 ? r.CloseNote : null,
                pauses = r.Pauses.Select(x => new { reason = x.Reason, by = Person(x.By), at = Utc(x.At), resumedAt = x.ResumedAt == null ? null : Utc(x.ResumedAt), resumedBy = x.ResumedBy == null ? null : Person(x.ResumedBy) }),
                crew = r.Crew.ToDictionary(x => x.Key, x => Person(x.Value)),
                extra = r.Extra is { Count: > 0 } ex ? ex.Select(x => new { role = x.Role, person = Person(x.Person) }) : null,
                steps = r.Steps.ToDictionary(x => x.Ref, x => (object)new
                {
                    status = x.Status, by = x.By == null ? null : Person(x.By), @for = x.For == null ? null : Person(x.For), at = x.At == null ? null : Utc(x.At),
                    values = x.Values.Count > 0 ? x.Values : null,
                    hold = x.Hold == null ? null : new { reason = x.Hold.Reason, by = Person(x.Hold.By), at = Utc(x.Hold.At) },
                    late = x.Late,
                }),
                comments = comments.GroupBy(x => x.Ref).ToDictionary(g => g.Key, g => g.Select(x => Comment(x, c))),
                lu = r.Lu.GroupBy(x => x.Ref).ToDictionary(g => g.Key, g => g.ToDictionary(x => x.I.ToString(System.Globalization.CultureInfo.InvariantCulture), x => (object)new
                {
                    ok = x.Ok, res = x.Res.Length > 0 ? x.Res : null,
                    // what it was found as shows only while it is being sorted out; after, it is in the run record only
                    found = !x.Ok && x.Res.Length == 0 && x.Found.Length > 0 ? x.Found : null, note = !x.Ok && x.Note.Length > 0 ? x.Note : null,
                })),
                paused = r.Paused == null ? null : new { reason = r.Paused.Reason, by = Person(r.Paused.By), at = Utc(r.Paused.At) },
                devs = r.Devs.ToDictionary(x => x.Ref, x => (object)new
                {
                    value = x.Value, status = x.Status, by = Person(x.By), at = Utc(x.At), to = x.To == null ? null : Person(x.To),
                    answeredBy = x.AnsweredBy == null ? null : Person(x.AnsweredBy), answeredAt = x.AnsweredAt == null ? null : Utc(x.AnsweredAt),
                    reason = x.Reason.Length > 0 ? x.Reason : null,
                }),
                handovers = r.Handovers.Select(h => new
                {
                    id = h.Id, @ref = h.Ref, role = h.Role, from = Person(h.From), to = Person(h.To), note = h.Note,
                    value = h.Value.Length > 0 ? h.Value : null, at = Utc(h.At), acceptedAt = h.AcceptedAt == null ? null : Utc(h.AcceptedAt),
                }),
            },
        };
    }

    /* ---------- reading ---------- */

    private static async Task<Procedure?> ProcAsync(MongoStore db, Ctx c, string id)
    {
        var p = await db.Procedures.Find(x => x.Id == id && x.WorkspaceId == c.Ws && !x.Deleted).FirstOrDefaultAsync();
        return p == null || !(c.Docs || p.Status == "approved") ? null : p;
    }
    /// <summary>the run the screens show: the newest one</summary>
    private static Task<ProcRun?> RunAsync(MongoStore db, string procId) =>
        db.ProcRuns.Find(x => x.ProcedureId == procId).SortByDescending(x => x.StartedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync()!;

    private static async Task<List<DryFile>?> FilesAsync(MongoStore db, Ctx c, string[]? ids)
    {
        var want = (ids ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (want.Count == 0) return new();
        if (want.Count > MaxFiles) return null;
        var found = await db.Files.Find(x => want.Contains(x.Id) && x.UploadedBy == c.Email)
            .Project(x => new DryFile { Id = x.Id, Name = x.FileName, Type = x.ContentType, Size = x.Size }).ToListAsync();
        return found.Count == want.Count ? want.Select(id => found.First(f => f.Id == id)).ToList() : null;
    }
    private static bool IsPhoto(DryFile f) => f.Type.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
    private static string VerbOf(ProcCommentDoc x) => x.Files.Any(IsPhoto) ? "photo" : x.Files.Count > 0 ? "file" : "comment";

    private static async Task LogAsync(MongoStore db, Ctx c, Procedure p, string runId, string verb, string reff = "", string cid = "", string detail = "", DateTime? at = null) =>
        await db.ProcEvents.InsertOneAsync(new ProcEventDoc
        {
            Id = await db.NextIdAsync("procEvents"), WorkspaceId = c.Ws, ProcedureId = p.Id, RunId = runId, Verb = verb, Ref = reff,
            By = c.Email, ByName = c.Name, At = at ?? DateTime.UtcNow, Cid = cid, Detail = detail.Length > 2000 ? detail[..2000] : detail,
        });

    /* ---------- changing a run ---------- */

    /// <summary>What an action does once its checks pass: comments to add and lines for the log (written after the run is saved).</summary>
    private sealed class Change
    {
        public List<ProcCommentDoc> Comments { get; } = new();
        public List<(string Verb, string Ref, string Detail)> Log { get; } = new();
        /// <summary>notices to make once the run is saved</summary>
        public List<Func<Task>> After { get; } = new();
    }

    /// <summary>Reads the run, lets the action check and change it, and saves it only if nobody changed it in between
    /// (otherwise reads it again and checks again, so the second of two simultaneous sign-offs gets "already signed off").</summary>
    private static async Task<IResult> ChangeRunAsync(MongoStore db, Ctx c, Procedure p, string? runId, string? cid,
        Func<ProcRun, Change, Task<IResult?>> act)
    {
        cid = Clean(cid, 100);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var r = await RunAsync(db, p.Id);
            if (r == null) return Gone("That step isn't in this run.");
            if (!string.IsNullOrEmpty(runId) && runId != r.Id) return Conflict("This run has changed. The page has been refreshed.");
            if (cid.Length > 0 && r.Cids.Contains(cid)) return Results.Ok(await DetailAsync(db, c, p, r)); // a repeat of an action already done
            var ch = new Change(); var v = r.Version;
            var stop = await act(r, ch);
            if (stop != null) return stop;
            // the last step done (signed off and, where asked, checked) completes the run; an undo opens it again
            var allDone = p.Steps.Count > 0 && p.Steps.All(s => IsDone(r, s.Ref));
            if (r.State == "running" && allDone) { r.State = "complete"; r.CompletedAt = DateTime.UtcNow; ch.Log.Add(("complete", "", "")); }
            else if (r.State == "complete" && !allDone) { r.State = "running"; r.CompletedAt = null; }
            r.Version = v + 1;
            if (cid.Length > 0) { r.Cids.Add(cid); if (r.Cids.Count > KeepCids) r.Cids.RemoveRange(0, r.Cids.Count - KeepCids); }
            var fb = Builders<ProcRun>.Filter;
            var same = v == 0 ? fb.Or(fb.Eq(x => x.Version, 0L), fb.Exists("version", false)) : fb.Eq(x => x.Version, v);
            var res = await db.ProcRuns.ReplaceOneAsync(fb.And(fb.Eq(x => x.Id, r.Id), same), r);
            if (res.ModifiedCount != 1) continue; // someone else changed the run: read it again
            if (ch.Comments.Count > 0) await db.ProcComments.InsertManyAsync(ch.Comments);
            foreach (var (verb, reff, detail) in ch.Log) await LogAsync(db, c, p, r.Id, verb, reff, cid, detail);
            foreach (var after in ch.After) await after();
            return Results.Ok(await DetailAsync(db, c, p, r));
        }
        return Conflict("Someone else changed this run at the same moment. The page has been refreshed; try again.");
    }

    private static ProcCommentDoc NewComment(Ctx c, Procedure p, ProcRun r, string reff, string text, List<DryFile> files, IEnumerable<string>? mentions, string sys = "", string cid = "") => new()
    {
        WorkspaceId = c.Ws, ProcedureId = p.Id, RunId = r.Id, Ref = reff, By = By(c, r), At = DateTime.UtcNow, Text = text, Files = files,
        Mentions = (mentions ?? Array.Empty<string>()).Select(m => Clean(m, 120)).Where(m => m.Length > 0 && text.Contains("@" + m)).Distinct().Take(20).ToList(),
        Sys = sys, Cid = cid,
    };

    /// <summary>the comment box sent with an action (hold, hand over, deviation, sign): checked, then added with it</summary>
    private static async Task<(ProcCommentDoc? Doc, IResult? Err)> BoxAsync(MongoStore db, Ctx c, Procedure p, ProcRun r, string reff, CommentBody? b)
    {
        if (b == null) return (null, null);
        var text = Clean(b.Text, MaxText); var files = await FilesAsync(db, c, b.Files);
        if (files == null) return (null, Bad($"Attach up to {MaxFiles} files you uploaded."));
        if (text.Length == 0 && files.Count == 0) return (null, null);
        return (NewComment(c, p, r, reff, text, files, b.Mentions), null);
    }

    private static string StepState(ProcStepState st) => st.Status == "on_hold" ? "on hold" : "signed off";

    public static void MapProcedureEndpoints(this IEndpointRouteBuilder app)
    {
        // email and Teams notifications stay off unless the server is told otherwise (brief 9.4aw: not on live until NLNG IT approves)
        NoticeChannels = app.ServiceProvider.GetRequiredService<IConfiguration>().GetValue("Notify:Channels", false);
        var g = app.MapGroup("/api/workspaces/{ws}/procedures").RequireAuthorization();

        // the list: everyone sees approved procedures; people who write, own, review or approve also see drafts and reviews
        g.MapGet("", async (string ws, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws);
            if (c == null) return No("Procedures aren't available to you in this workspace.");
            await EnsureIndexesAsync(db);
            var procs = await db.Procedures.Find(x => x.WorkspaceId == ws && !x.Deleted).ToListAsync();
            if (!c.Docs) procs = procs.Where(x => x.Status == "approved").ToList();
            var ids = procs.Select(x => x.Id).ToList();
            var runs = (await db.ProcRuns.Find(x => ids.Contains(x.ProcedureId)).ToListAsync())
                .GroupBy(x => x.ProcedureId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.Id).First());
            // an approved procedure with a revision being written: the list offers to open it rather than start another
            var revising = procs.Where(x => x.RevOf.Length > 0 && x.Status != "approved" && x.Status != "superseded").GroupBy(x => x.RevOf).ToDictionary(g => g.Key, g => g.First());
            var wsName = ws == Ws.Jetty3 ? "Jetty 3" : (await db.Workspaces.Find(x => x.Id == ws).Project(x => x.Name).FirstOrDefaultAsync()) ?? "";
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(new
            {
                me = Me(c), cfg = Cfg(wsName), now = Utc(DateTime.UtcNow),
                rows = procs.Select(p => new
                {
                    id = p.Id, code = p.Code, title = p.Title, type = p.Type, phase = p.Phase.Length > 0 ? p.Phase : null, rev = p.Rev, status = p.Status,
                    statusAt = p.StatusAt == null ? null : Utc(p.StatusAt), steps = p.Steps.Count,
                    owner = p.Owner == null ? null : Person(p.Owner), author = p.Author == null ? null : Person(p.Author),
                    reviewer = (p.Reviewer ?? p.Reviewers.FirstOrDefault()) is { } rv ? Person(rv) : null,
                    approver = p.Approver == null ? null : Person(p.Approver), checker = p.Checker == null ? null : Person(p.Checker),
                    openItems = p.OpenItems > 0 ? p.OpenItems : (int?)null, route = p.Route,
                    editedAt = p.EditedAt == null ? null : Utc(p.EditedAt), nextReview = p.NextReview.Length > 0 ? p.NextReview : null,
                    signedPdf = p.SignedPdf.Length > 0, prevRev = p.PrevRev.Length > 0 ? p.PrevRev : null,
                    // the ⋯ menu's Signed PDF opens this file; Compare with Rev opens the revision this one replaced (29 Dec)
                    pdfId = p.SignedPdf.Length > 0 ? p.SignedPdf : null, revOfId = p.RevOf.Length > 0 ? p.RevOf : null,
                    run = RunRow(p, runs.GetValueOrDefault(p.Id)),
                    revising = p.Status == "approved" && revising.TryGetValue(p.Id, out var rx) ? new { id = rx.Id, rev = rx.Rev } : null,
                }),
            });
        });

        // New Procedure: the people who can be picked (members of the workspace), and whether their role may review or approve
        g.MapGet("/people", async (string ws, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            if (!c.Can("write")) return No("You can't create procedures in this workspace.");
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(new { people = (await MembersAsync(db, ws, withTest: c.Role == WsRoles.Admin /* the test accounts stay with app administrators */, everyone: true)).Select(m => new { name = m.Name, email = m.Email, pos = m.Pos.Length > 0 ? m.Pos : null, review = m.Review, approve = m.Approve, role = m.Role, access = m.Access }), oneCanReviewAndApprove = false });
        });

        g.MapPost("", (string ws, NewBody req, MongoStore db, AccessService access, HttpContext http) => CreateAsync(ws, req, db, access, http));
        MapEditor(g); MapReview(g); MapTrack(g); MapGates(g); MapLibrary(g); MapRules(g); MapRevise(g); MapDelete(g); MapWithdraw(g); MapTech(g); MapLayouts(g); MapNotices(g); // the draft editor: GET /{id}/edit, PUT /{id}/content, POST /{id}/send (ProcedureEditor.cs)

        g.MapGet("/{id}", async (string ws, string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(await DetailAsync(db, c, p, await RunAsync(db, p.Id)));
        });

        // the activity log, newest first
        g.MapGet("/{id}/activity", async (string ws, string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            var ev = await db.ProcEvents.Find(x => x.ProcedureId == p.Id && x.WorkspaceId == ws).SortByDescending(x => x.At).ThenByDescending(x => x.Id).Limit(2000).ToListAsync();
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(new { events = ev.Select(e => new { id = e.Id.ToString(CultureInfo.InvariantCulture), at = Utc(e.At), by = new { name = e.ByName, email = e.By }, verb = e.Verb, @ref = e.Ref.Length > 0 ? e.Ref : null }) });
        });

        // "I have read the overview" (once per person and revision)
        g.MapPost("/{id}/overview/read", async (string ws, string id, CidBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            var key = ProcReadDoc.Key(p.Id, p.Rev, c.Email);
            if (!await db.ProcReads.Find(x => x.Id == key).AnyAsync())
            {
                try
                {
                    await db.ProcReads.InsertOneAsync(new ProcReadDoc { Id = key, WorkspaceId = ws, ProcedureId = p.Id, Rev = p.Rev, Email = c.Email });
                    var r0 = await RunAsync(db, p.Id);
                    await LogAsync(db, c, p, r0?.Id ?? "", "read_overview", cid: Clean(req.Cid, 100));
                }
                catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey) { /* read twice at the same moment */ }
            }
            return Results.Ok(await DetailAsync(db, c, p, await RunAsync(db, p.Id)));
        });

        // a photo or file for a comment (read back through GET /api/files/{id})
        g.MapPost("/files", async (string ws, HttpRequest request, MongoStore db, AccessService access) =>
        {
            var c = await CtxAsync(db, access, request.HttpContext.User, ws); if (c == null) return No("Not allowed");
            if (!c.Can("perform") && !c.Can("verify") && !c.Can("write")) return No("You can't add files to procedures.");
            if (!request.HasFormContentType) return Bad("Send the file as multipart/form-data");
            var form = await request.ReadFormAsync();
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Bad("No file");
            if (file.Length > MaxFileBytes) return Bad($"{Path.GetFileName(file.FileName)} is over 15 MB");
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            var f = new StoredFile
            {
                FileName = Clean(Path.GetFileName(file.FileName), 200),
                ContentType = string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
                Size = file.Length, Data = ms.ToArray(), UploadedBy = c.Email,
            };
            if (f.FileName.Length == 0) f.FileName = "file";
            await db.Files.InsertOneAsync(f);
            return Results.Ok(new { id = f.Id, name = f.FileName, type = f.ContentType, size = f.Size });
        }).DisableAntiforgery();

        // step roles and position of a workspace member (for the hand-over picker): people who manage the workspace
        g.MapPut("/people/{email}", async (string ws, string email, TagBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.AllowedAsync(http.User, ws, "ws.0")) return No("Only people who manage the workspace can set step roles.");
            if (await CtxAsync(db, access, http.User, ws) == null) return No("Procedures aren't switched on in this workspace.");
            var known = email.Trim().ToLowerInvariant();
            if (!await db.Users.Find(x => x.Email == known).AnyAsync() && !await db.Members.Find(x => x.WorkspaceId == ws && x.Email == known).AnyAsync()) return Bad("That person isn't known here.");
            email = Clean(email, 200).ToLowerInvariant(); if (!email.Contains('@')) return Bad("Unknown person");
            var roles = (req.Roles ?? Array.Empty<string>()).Select(x => (x ?? "").Trim().ToLowerInvariant()).Where(StepRoles.Contains).Distinct().ToList();
            var t = new ProcPersonTag { Id = ProcPersonTag.Key(ws, email), WorkspaceId = ws, Email = email, Roles = roles, Pos = Clean(req.Pos, 80), UpdatedBy = http.User.Email() };
            await db.ProcPeople.ReplaceOneAsync(x => x.Id == t.Id, t, new ReplaceOptions { IsUpsert = true });
            await access.AuditAsync(http.User, ws, "proc.people", $"{email}: {(roles.Count > 0 ? string.Join(", ", roles) : "no step roles")}");
            return Results.Ok(new { email, roles, pos = t.Pos });
        });

        /* ---- comments ---- */

        g.MapPost("/{id}/steps/{reff}/comments", async (string ws, string id, string reff, CommentBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            var p = await ProcAsync(db, c, id); if (p == null || p.Status != "approved") return Gone();
            var r = await RunAsync(db, p.Id); var s = p.Steps.FirstOrDefault(x => x.Ref == reff);
            if (r == null || s == null) return Gone("That step isn't in this run.");
            if (!string.IsNullOrEmpty(req.RunId) && req.RunId != r.Id) return Conflict("This run has changed. The page has been refreshed.");
            var cid = Clean(req.Cid, 100);
            if (cid.Length > 0 && await db.ProcComments.Find(x => x.RunId == r.Id && x.Cid == cid).AnyAsync()) return Results.Ok(await DetailAsync(db, c, p, r));
            if (!(c.Can("perform") || c.Can("verify")) || r.State is not ("running" or "paused")) return No("You can't comment on this run.");
            if (StateOf(r, reff)?.Status is "done" or "signed") return Conflict($"{reff} is signed off. Its comments can't be changed now.");
            var text = Clean(req.Text, MaxText); var files = await FilesAsync(db, c, req.Files);
            if (files == null) return Bad($"Attach up to {MaxFiles} files you uploaded.");
            if (text.Length == 0 && files.Count == 0) return Bad("Write a comment first.");
            var doc = NewComment(c, p, r, reff, text, files, req.Mentions, cid: cid);
            try { await db.ProcComments.InsertOneAsync(doc); }
            catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey) { return Results.Ok(await DetailAsync(db, c, p, r)); } // the same comment sent twice at once
            await LogAsync(db, c, p, r.Id, VerbOf(doc), reff, cid);
            return Results.Ok(await DetailAsync(db, c, p, r));
        });

        // edit or delete your own comment, until the step is signed off (the log keeps what it said before)
        async Task<IResult> OwnComment(string ws, string id, string reff, string cmt, string? text, bool delete, MongoStore db, AccessService access, HttpContext http)
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            var r = await RunAsync(db, p.Id); if (r == null) return Gone("That step isn't in this run.");
            if (!(c.Can("perform") || c.Can("verify")) || r.State is not ("running" or "paused")) return No("You can't change comments on this run.");
            var x = await db.ProcComments.Find(y => y.Id == cmt && y.RunId == r.Id && y.Ref == reff && !y.Deleted).FirstOrDefaultAsync();
            if (x == null || x.Sys.Length > 0) return Gone("That comment is no longer there.");
            if (!IsMe(c, x.By)) return No("Only the person who wrote a comment can change it.");
            if (StateOf(r, reff)?.Status is "done" or "signed") return Conflict($"{reff} is signed off. Its comments can't be changed now.");
            if (delete)
            {
                await db.ProcComments.UpdateOneAsync(y => y.Id == x.Id, Builders<ProcCommentDoc>.Update.Set(y => y.Deleted, true));
                await LogAsync(db, c, p, r.Id, "comment_delete", reff, detail: x.Text);
            }
            else
            {
                var t = Clean(text, MaxText);
                if (t.Length == 0 && x.Files.Count == 0) return Bad("A comment can't be empty.");
                if (t != x.Text)
                {
                    await db.ProcComments.UpdateOneAsync(y => y.Id == x.Id, Builders<ProcCommentDoc>.Update.Set(y => y.Text, t).Set(y => y.EditedAt, DateTime.UtcNow));
                    await LogAsync(db, c, p, r.Id, "comment_edit", reff, detail: x.Text);
                }
            }
            return Results.Ok(await DetailAsync(db, c, p, r));
        }
        g.MapPut("/{id}/steps/{reff}/comments/{cmt}", (string ws, string id, string reff, string cmt, EditBody req, MongoStore db, AccessService access, HttpContext http) =>
            OwnComment(ws, id, reff, cmt, req.Text, false, db, access, http));
        g.MapDelete("/{id}/steps/{reff}/comments/{cmt}", (string ws, string id, string reff, string cmt, MongoStore db, AccessService access, HttpContext http) =>
            OwnComment(ws, id, reff, cmt, null, true, db, access, http));

        /* ---- sign off and undo ---- */

        g.MapPost("/{id}/steps/{reff}/sign", async (string ws, string id, string reff, SignBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            var p = await ProcAsync(db, c, id); if (p == null || p.Status != "approved") return Gone();
            var s = p.Steps.FirstOrDefault(x => x.Ref == reff); if (s == null) return Gone("That step isn't in this run.");
            return await ChangeRunAsync(db, c, p, req.RunId, req.Cid, async (r, ch) =>
            {
                var who = Assignee(r, s);
                // an administrator or the workspace owner may sign for the assigned person, on the record as such (31 Dec)
                var behalf = !Assigned(c, r, s) && Manager(c) && who != null && !IsMe(c, who);
                if (!Assigned(c, r, s) && !behalf) return No($"Only {who?.Name ?? "the assigned operator"} can sign off {reff}.");
                if (r.State != "running") return Conflict($"The run is {r.State.Replace('_', ' ')}. Steps can be signed off once it is running.");
                var st = StateOf(r, reff);
                if (st != null) return Conflict(st.Status == "on_hold" ? $"{reff} is on hold." : $"{reff} was already signed off by {st.By?.Name} at {Hhmm(st.At)}.");
                if (PendingHandover(r, s.Role) is { } ph) return Conflict($"{reff} is being handed over to {ph.To.Name}.");
                if (!PrereqMet(p, r, s)) return Conflict($"{reff} can't be signed off yet: the step before it isn't done.");
                var values = new List<string[]>();
                if (s.Reading is { } rd)
                {
                    if (req.Value is not { } v || double.IsNaN(v) || double.IsInfinity(v)) return Bad("Enter a value to sign off.");
                    var dv = r.Devs.FirstOrDefault(x => x.Ref == reff); var outOf = OutOf(rd, v);
                    if (outOf && dv != null && dv.Value == v && dv.Status == "pending") return Conflict("The deviation for this value hasn't been answered yet.");
                    if (outOf && !(dv != null && dv.Value == v && dv.Status == "accepted"))
                        return Bad($"{Num(v)} {rd.Unit} is outside the limit of {Num(rd.Min)} to {Num(rd.Max)} {rd.Unit}.");
                    values.Add(new[] { rd.Label, $"{Num(v)} {rd.Unit} (limit {Num(rd.Min)} to {Num(rd.Max)})" });
                    if (outOf) values.Add(new[] { "Deviation", $"Accepted by {dv!.AnsweredBy?.Name}, shift lead · {Hhmm(dv.AnsweredAt)}" });
                }
                if (s.Lineup is { Rows.Count: > 0 } lu)
                {
                    var mine = r.Lu.Where(x => x.Ref == reff).ToList();
                    if (mine.Any(x => !x.Ok && x.Res.Length == 0)) return Conflict("Sort out the items not as required first.");
                    if (Enumerable.Range(0, lu.Rows.Count).Any(i => !mine.Any(x => x.I == i))) return Conflict("Check every item first.");
                    var bad = mine.Where(x => !x.Ok).OrderBy(x => x.I).ToList();
                    values.Add(new[] { "Line-up", $"{lu.Rows.Count - bad.Count} of {lu.Rows.Count} as required" });
                    foreach (var x in bad) values.Add(new[] { $"{x.N} {x.Tag}".Trim(), x.Res == "set" ? $"found {Or(x.Found, "not as required")}, set to {x.Req}" : $"found {Or(x.Found, "not as required")}, accepted as found: {x.Note}" });
                }
                var (box, err) = await BoxAsync(db, c, p, r, reff, req.Comment); if (err != null) return err;
                if (s.Photo || s.Note)
                {
                    var mine = await db.ProcComments.Find(x => x.RunId == r.Id && x.Ref == reff && !x.Deleted && x.By.Email == c.Email).ToListAsync();
                    mine = mine.Where(x => x.Sys.Length == 0).ToList(); // ordinary comments have no "sys" field stored
                    if (box != null) mine.Add(box);
                    if (s.Photo && !mine.Any(x => x.Files.Any(IsPhoto))) return Bad("Add a photo to sign off.");
                    if (s.Note && !mine.Any(x => x.Text.Length > 0)) return Bad("Add a comment to sign off.");
                }
                if (box != null) { ch.Comments.Add(box); ch.Log.Add((VerbOf(box), reff, "")); }
                var forWho = who is { Guest: true } || behalf ? who : null; // the shift lead for a crew member without an app account (30 Dec); an admin or owner for anyone (31 Dec)
                if (forWho != null) values.Insert(0, new[] { "Signed for", behalf ? $"{forWho.Name} ({RoleLabel.GetValueOrDefault(s.Role, s.Role)}), by {c.Name} ({(c.Role == WsRoles.Owner ? "workspace owner" : "admin")})"
                    : $"{forWho.Name} (no app account){(forWho.Company.Length > 0 ? $", {forWho.Company}" : "")}" });
                r.Steps.Add(new ProcStepState { Ref = reff, Status = s.Verify ? "signed" : "done", By = c.Me, For = forWho, At = DateTime.UtcNow, Values = values });
                ch.Log.Add(("sign", reff, string.Join("; ", values.Select(x => $"{x[0]}: {x[1]}"))));
                return null;
            });
        });

        g.MapPost("/{id}/steps/{reff}/undo", async (string ws, string id, string reff, CidBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            return await ChangeRunAsync(db, c, p, req.RunId, req.Cid, (r, ch) =>
            {
                var st = StateOf(r, reff);
                if (st == null || !IsMe(c, st.By) || st.Status is not ("done" or "signed")) return Task.FromResult<IResult?>(Conflict($"{reff} can't be undone."));
                if (st.At == null || (DateTime.UtcNow - st.At.Value).TotalSeconds > UndoSeconds) return Task.FromResult<IResult?>(Conflict("It's too late to undo that sign-off."));
                if (r.Steps.Any(x => x.Ref != reff && x.At != null && x.At > st.At)) return Task.FromResult<IResult?>(Conflict($"Another step has been signed off since {reff}, so it can't be undone here."));
                r.Steps.Remove(st);
                ch.Log.Add(("undo", reff, ""));
                return Task.FromResult<IResult?>(null);
            });
        });

        /* ---- line-up items (9.4az): each checked on its own before the line-up is confirmed ---- */

        g.MapPost("/{id}/steps/{reff}/lineup", async (string ws, string id, string reff, LuBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            var p = await ProcAsync(db, c, id); if (p == null || p.Status != "approved") return Gone();
            var s = p.Steps.FirstOrDefault(x => x.Ref == reff); if (s?.Lineup is not { } lu) return Gone("That line-up isn't in this run.");
            if (req.I is not { } i || i < 0 || i >= lu.Rows.Count) return Gone("That item isn't in this line-up.");
            var row = lu.Rows[i]; var lab = $"{(row.Tag.Length > 0 ? row.Tag : row.N)}";
            return await ChangeRunAsync(db, c, p, req.RunId, req.Cid, (r, ch) =>
            {
                if (!Assigned(c, r, s)) return Task.FromResult<IResult?>(No($"Only {Assignee(r, s)?.Name ?? "the assigned operator"} can check this line-up."));
                if (r.State != "running") return Task.FromResult<IResult?>(Conflict($"The run is {r.State.Replace('_', ' ')}. Items can be checked once it is running."));
                if (StateOf(r, reff) is { } st) return Task.FromResult<IResult?>(Conflict(st.Status == "on_hold" ? $"{reff} is on hold." : "The line-up is already confirmed. Reopen the step to change it."));
                var it = r.Lu.FirstOrDefault(x => x.Ref == reff && x.I == i);
                var now = DateTime.UtcNow;
                switch (req.Act)
                {
                    case "ok" or "no":
                        if (it != null) return Task.FromResult<IResult?>(Conflict($"{lab} is already checked."));
                        r.Lu.Add(new ProcLuItemDoc { Ref = reff, I = i, N = row.N, Tag = row.Tag, Req = row.Req, Ok = req.Act == "ok", By = c.Me, At = now });
                        if (req.Act == "no")
                        {
                            // the panel operator is told straight away: a note on the step everyone on the run sees (notifications: 9.4aw)
                            ch.Comments.Add(NewComment(c, p, r, reff, $"{lab} not as required (required {Or(row.Req, "as listed")})", new(), null, sys: "lu_not"));
                            ch.Log.Add(("lu_not", reff, $"{row.N} {row.Tag}".Trim()));
                            // and a notification to the panel operator straight away (9.4aw)
                            var panelOp = r.Crew.GetValueOrDefault("panel")?.Email; var runId = r.Id;
                            if (panelOp is { Length: > 0 })
                                ch.After.Add(() => NotifyAsync(db, access, p, "lu_not", c.Me, new[] { panelOp }, stage: "run", step: reff, reff: reff, runId: runId,
                                    extra: new() { ["item"] = lab, ["req"] = row.Req, ["sec"] = s.Section }));
                        }
                        else ch.Log.Add(("lu_ok", reff, $"{row.N} {row.Tag}".Trim()));
                        break;
                    case "found" or "note":
                        if (it == null || it.Ok || it.Res.Length > 0) return Task.FromResult<IResult?>(Conflict($"{lab} isn't waiting to be sorted out."));
                        if (req.Act == "found") it.Found = Clean(req.Found, 40); else it.Note = Clean(req.Note, 500);
                        break;
                    case "set" or "accept":
                        if (it == null || it.Ok || it.Res.Length > 0) return Task.FromResult<IResult?>(Conflict($"{lab} isn't waiting to be sorted out."));
                        if (req.Found != null) it.Found = Clean(req.Found, 40);
                        if (req.Note != null) it.Note = Clean(req.Note, 500);
                        if (req.Act == "accept" && it.Note.Length == 0) return Task.FromResult<IResult?>(Bad("Write the reason for accepting it as found."));
                        it.Res = req.Act == "set" ? "set" : "accepted"; it.ResAt = now;
                        if (it.Res == "accepted") ch.Comments.Add(NewComment(c, p, r, reff, $"{lab} accepted as found{(it.Found.Length > 0 ? $" ({it.Found})" : "")}: {it.Note}", new(), null, sys: "lu_accepted"));
                        ch.Log.Add((it.Res == "set" ? "lu_set" : "lu_accept", reff, $"{row.N} {row.Tag}: found {Or(it.Found, "?")}{(it.Res == "set" ? $", set to {row.Req}" : $", {it.Note}")}"));
                        break;
                    case "undo":
                        if (it == null) return Task.FromResult<IResult?>(Conflict($"{lab} isn't checked."));
                        r.Lu.Remove(it); ch.Log.Add(("lu_undo", reff, $"{row.N} {row.Tag}".Trim()));
                        break;
                    default: return Task.FromResult<IResult?>(Bad("That isn't something you can do to a line-up item."));
                }
                return Task.FromResult<IResult?>(null);
            });
        });

        /* ---- hold, resume, hand over, deviation, independent check ---- */

        g.MapPost("/{id}/steps/{reff}/{kind:regex(^(hold|resume|handover|deviation|check)$)}", (string ws, string id, string reff, string kind, ActBody req, MongoStore db, AccessService access, HttpContext http) =>
            StepActAsync(ws, id, reff, kind, req, db, access, http));
        g.MapPost("/{id}/steps/{reff}/deviation/answer", (string ws, string id, string reff, ActBody req, MongoStore db, AccessService access, HttpContext http) =>
            StepActAsync(ws, id, reff, "answer", req, db, access, http));

        g.MapPost("/{id}/handovers/{hid}/accept", async (string ws, string id, string hid, CidBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            var p = await ProcAsync(db, c, id); if (p == null || p.Status != "approved") return Gone();
            return await ChangeRunAsync(db, c, p, req.RunId, req.Cid, (r, ch) =>
            {
                var h = r.Handovers.FirstOrDefault(x => x.Id == hid);
                if (h == null) return Task.FromResult<IResult?>(Gone("That hand over isn't there."));
                if (h.AcceptedAt != null) return Task.FromResult<IResult?>(Conflict($"{h.Ref} has already been taken over."));
                if (!IsMe(c, h.To)) return Task.FromResult<IResult?>(No($"This hand over is for {h.To.Name}."));
                if (!c.Can("perform")) return Task.FromResult<IResult?>(No("You can't do steps on this run."));
                r.Crew[h.Role] = new ProcPersonDoc { Name = h.To.Name, Email = h.To.Email, Pos = h.To.Pos };
                h.AcceptedAt = DateTime.UtcNow;
                ch.Comments.Add(NewComment(c, p, r, h.Ref, $"Took over from {h.From.Name}", new(), null, "took_over"));
                ch.Log.Add(("take_over", h.Ref, h.From.Email));
                return Task.FromResult<IResult?>(null);
            });
        });

        /* ---- runs: start (with the crew), pause and resume, close out ---- */

        g.MapPost("/{id}/runs", (string ws, string id, StartBody req, MongoStore db, AccessService access, HttpContext http) => StartAsync(ws, id, req, db, access, http));
        g.MapPost("/{id}/run/{kind:regex(^(pause|resume|closeout)$)}", (string ws, string id, string kind, RunBody req, MongoStore db, AccessService access, HttpContext http) =>
            RunActAsync(ws, id, kind, req, db, access, http));
    }

    /// <summary>someone on a crew without an app account: a name is needed; company and position, and phone, are optional</summary>
    private static (ProcPersonDoc?, string?) Guest(GuestBody? g)
    {
        var name = Clean(g?.Name, 80);
        if (name.Length < 2) return (null, "Give the full name of the person without an app account.");
        return (new ProcPersonDoc { Name = name, Guest = true, Company = Clean(g?.Company, 100), Phone = Clean(g?.Phone, 40) }, null);
    }

    /// <summary>Starts a run: people who can release or verify. The crew is the shift lead (who does the Supervisor steps and
    /// checks the others; never also Panel or Field) and one Panel and one Field operator where the procedure has their steps,
    /// each a member of the workspace allowed to sign off (being tagged for the role isn't needed). A start-up or commissioning procedure that has been closed out
    /// before needs a reason to run again. Only one run of a procedure can be going (or waiting to be closed out).</summary>
    private static async Task<IResult> StartAsync(string ws, string id, StartBody req, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
        var p = await ProcAsync(db, c, id); if (p == null || p.Status != "approved") return Gone();
        if (!(c.Can("release") || c.Can("verify"))) return No("You can't start runs of this procedure.");
        await EnsureIndexesAsync(db);
        var cid = Clean(req.Cid, 100);
        if (cid.Length > 0 && await db.ProcRuns.Find(x => x.ProcedureId == p.Id && x.Cids.Contains(cid)).AnyAsync())
            return Results.Ok(await DetailAsync(db, c, p, await RunAsync(db, p.Id))); // the same start sent twice
        var cur = await RunAsync(db, p.Id);
        if (cur?.State is "running" or "paused") return Conflict($"A run of this procedure is already going{(cur.StartedBy != null ? $", started by {cur.StartedBy.Name}" : "")}.");
        if (cur?.State == "complete") return Conflict("The last run is complete but not closed out yet. Close it out first.");
        var reason = Clean(req.Reason, MaxReason);
        if (IsOnceType(p.Type) && await db.ProcRuns.Find(x => x.ProcedureId == p.Id && x.State == "closed_out").AnyAsync() && reason.Length == 0)
            return Bad($"This {p.Type.ToLowerInvariant()} procedure has been run before. Give a reason for running it again.");

        var members = await MembersAsync(db, ws);
        var crew = new Dictionary<string, ProcPersonDoc>();
        string? Pick(string key, string role, string? email, bool needed, GuestBody? guest = null)
        {
            email = Clean(email, 200);
            if (email.Length == 0 && guest != null && role != "super")
            {
                // someone without an app account (30 Dec): named on the crew; the shift lead signs their steps for them
                var (gp, ge) = Guest(guest); if (ge != null) return ge;
                crew[key] = gp!; return null;
            }
            if (email.Length == 0) return needed ? (role == "super" ? "Choose the shift lead." : $"Choose the {RoleLabel[role]} operator.") : null;
            var m = members.FirstOrDefault(x => Same(x.Email, email));
            if (m == null) return $"{email} isn't a member of this workspace.";
            if (!m.Perform && (role != "super" || p.Steps.Any(s => s.Role == "super"))) return $"{m.Name} can't sign off steps.";
            if (role == "super" && !m.Verify) return $"{m.Name} can't check steps, so can't be the shift lead.";
            crew[key] = new ProcPersonDoc { Name = m.Name, Email = m.Email, Pos = m.Pos };
            return null;
        }
        var b = req.Crew;
        if (Pick("lead", "super", b?.Lead, true) is { } e1) return Bad(e1);
        foreach (var role in new[] { "panel", "field" })
            if (Pick(role, role, role == "panel" ? b?.Panel : b?.Field, p.Steps.Any(s => s.Role == role), role == "panel" ? b?.PanelGuest : b?.FieldGuest) is { } e2) return Bad(e2);
        if (new[] { "panel", "field" }.Any(k => crew.TryGetValue(k, out var x) && !x.Guest && Same(x.Email, crew["lead"].Email)))
            return Bad("The shift lead checks the crew's steps, so can't also be the Panel or Field operator.");
        crew["super"] = crew["lead"];
        // extra crew roles (30 Dec): the procedure's own, or added for this run; on the record only, members or people without an
        // app account, any number per role
        var roles = p.Overview?.CrewRoles ?? new();
        var extra = new List<ProcExtraDoc>();
        foreach (var x in (b?.Extra ?? Array.Empty<ExtraBody>()).Where(x => x != null).Take(60))
        {
            var asked = Clean(x.Role, 40);
            var role = roles.FirstOrDefault(y => string.Equals(y, asked, StringComparison.OrdinalIgnoreCase)) ?? extra.Select(y => y.Role).FirstOrDefault(y => string.Equals(y, asked, StringComparison.OrdinalIgnoreCase)) ?? asked;
            if (CrewRolesOf(new[] { role }) == null) return Bad(role.Length == 0 ? "Name the crew role." : $"{role} is one of the roles with steps, so it can't be added as an extra role.");
            if (extra.Select(y => y.Role).Append(role).Distinct().Count() > 12) return Bad("A run can have at most 12 extra crew roles.");
            ProcPersonDoc who;
            var em = Clean(x.Email, 200);
            if (em.Length > 0)
            {
                var m = members.FirstOrDefault(y => Same(y.Email, em));
                if (m == null) return Bad($"{em} isn't a member of this workspace.");
                who = new ProcPersonDoc { Name = m.Name, Email = m.Email, Pos = m.Pos };
            }
            else { var (gp, ge) = Guest(x.Guest); if (ge != null) return Bad(ge); who = gp!; }
            if (extra.Any(y => y.Role == role && (who.Guest ? y.Person.Guest && string.Equals(y.Person.Name, who.Name, StringComparison.OrdinalIgnoreCase) : Same(y.Person.Email, who.Email))))
                return Bad($"{who.Name} is already down as {role}.");
            extra.Add(new ProcExtraDoc { Role = role, Person = who });
        }

        var now = DateTime.UtcNow;
        var r = new ProcRun
        {
            Id = "run-" + Guid.NewGuid().ToString("N")[..16], WorkspaceId = ws, ProcedureId = p.Id, State = "running", StartedAt = now,
            StartedBy = new ProcPersonDoc { Name = c.Name, Email = c.Email }, Crew = crew, Extra = extra.Count > 0 ? extra : null, Reason = reason, Version = 1, Live = p.Id,
            Cids = cid.Length > 0 ? new() { cid } : new(),
        };
        try { await db.ProcRuns.InsertOneAsync(r); }
        catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return Conflict("Someone started a run of this procedure at the same moment. The page has been refreshed.");
        }
        static string Who(ProcPersonDoc x) => x.Guest ? $"{x.Name} (no app account{(x.Company.Length > 0 ? $", {x.Company}" : "")})" : x.Email;
        await LogAsync(db, c, p, r.Id, "start", detail: string.Join("; ", new[] { reason.Length > 0 ? $"Reason: {reason}" : "",
            string.Join(", ", crew.Where(x => x.Key != "super").Select(x => $"{x.Key}: {Who(x.Value)}").Concat(extra.Select(x => $"{x.Role}: {Who(x.Person)}"))) }.Where(x => x.Length > 0)), at: now);
        await access.AuditAsync(http.User, ws, "proc.run.start", $"{p.Id}: {r.Id}");
        return Results.Ok(await DetailAsync(db, c, p, r));
    }

    /// <summary>Pause (with a reason) and resume: the run's shift lead, or anyone who can release or verify. Close out (with an
    /// optional note): people who can close out, once every step is done; the run is then read-only.</summary>
    private static async Task<IResult> RunActAsync(string ws, string id, string kind, RunBody req, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
        var p = await ProcAsync(db, c, id); if (p == null || p.Status != "approved") return Gone();
        var reason = Clean(req.Reason, MaxReason);
        return await ChangeRunAsync(db, c, p, req.RunId, req.Cid, (r, ch) =>
        {
            static Task<IResult?> T(IResult? x) => Task.FromResult(x);
            IResult? Done(string verb, string detail = "") { ch.Log.Add((verb, "", detail)); return null; }
            var steer = c.Can("release") || c.Can("verify") || IsMe(c, r.Crew.GetValueOrDefault("lead"));
            var now = DateTime.UtcNow;
            switch (kind)
            {
                case "pause":
                    if (!steer) return T(No("Only the shift lead, or someone who can start runs, can pause it."));
                    if (r.State != "running") return T(Conflict(r.State == "paused" ? "The run is already paused." : "The run isn't going."));
                    if (reason.Length == 0) return T(Bad("Give a reason for pausing the run."));
                    r.State = "paused";
                    r.Paused = new ProcPauseDoc { Reason = reason, By = By(c, r), At = now };
                    r.Pauses.Add(new ProcPauseDoc { Reason = reason, By = By(c, r), At = now });
                    return T(Done("pause", reason));
                case "resume":
                    if (!steer) return T(No("Only the shift lead, or someone who can start runs, can resume it."));
                    if (r.State != "paused") return T(Conflict("The run isn't paused."));
                    r.State = "running"; r.Paused = null;
                    if (r.Pauses.LastOrDefault(x => x.ResumedAt == null) is { } open) { open.ResumedAt = now; open.ResumedBy = By(c, r); }
                    return T(Done("unpause"));
                default: // closeout
                    if (!c.Can("closeout")) return T(No("You can't close out runs."));
                    if (r.State != "complete") return T(Conflict(r.State == "closed_out" ? "This run is already closed out." : "The run can be closed out once every step is signed off and checked."));
                    if (r.Devs.FirstOrDefault(x => x.Status == "pending") is { } dv) return T(Conflict($"The deviation at {dv.Ref} hasn't been answered yet."));
                    r.State = "closed_out"; r.ClosedAt = now; r.ClosedBy = By(c, r); r.CloseNote = Clean(req.Note, MaxText); r.Live = null;
                    return T(Done("closeout", r.CloseNote));
            }
        });
    }

    private static async Task<IResult> StepActAsync(string ws, string id, string reff, string kind, ActBody req, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
        var p = await ProcAsync(db, c, id); if (p == null || p.Status != "approved") return Gone();
        var s = p.Steps.FirstOrDefault(x => x.Ref == reff); if (s == null) return Gone("That step isn't in this run.");
        var reason = Clean(req.Reason, MaxReason);
        return await ChangeRunAsync(db, c, p, req.RunId, req.Cid, async (r, ch) =>
        {
            if (r.State is not ("running" or "paused")) return Conflict("The run isn't going.");
            var st = StateOf(r, reff); var rd = s.Reading;
            r.Crew.TryGetValue("lead", out var lead);
            string notLead = $"Only {(lead != null ? $"{lead.Name} (shift lead)" : "someone on the crew who can verify")} can answer this.";
            void Sys(string k, string text, string verb, string detail = "") { ch.Comments.Add(NewComment(c, p, r, reff, text, new(), null, k)); ch.Log.Add((verb, reff, detail)); }
            async Task<IResult?> Box()
            {
                var (box, err) = await BoxAsync(db, c, p, r, reff, req.Comment); if (err != null) return err;
                if (box != null) { ch.Comments.Add(box); ch.Log.Add((VerbOf(box), reff, "")); }
                return null;
            }
            switch (kind)
            {
                case "hold":
                {
                    if (!Assigned(c, r, s) || PendingHandover(r, s.Role) != null) return No($"Only the operator doing {reff} can put it on hold.");
                    if (st != null) return Conflict($"{reff} is already {StepState(st)}.");
                    if (reason.Length == 0) return Bad("Give a reason for the hold.");
                    if (await Box() is { } e) return e;
                    r.Steps.Add(new ProcStepState { Ref = reff, Status = "on_hold", Hold = new ProcHoldDoc { Reason = reason, By = c.Me, At = DateTime.UtcNow } });
                    Sys("hold", $"Put on hold: {reason}", "hold", reason);
                    return null;
                }
                case "resume":
                {
                    if (!(c.Can("perform") || c.Can("verify"))) return No("You can't resume steps on this run.");
                    if (st?.Status != "on_hold") return Conflict($"{reff} isn't on hold.");
                    r.Steps.Remove(st);
                    Sys("resume", "Resumed after hold", "resume");
                    return null;
                }
                case "handover":
                {
                    if (!Assigned(c, r, s)) return No($"Only the operator doing {reff} can hand it over.");
                    if (st != null) return Conflict($"{reff} is already {StepState(st)}.");
                    if (PendingHandover(r, s.Role) != null) return Conflict($"{reff} is already being handed over.");
                    var note = Clean(req.Note, MaxText);
                    if (note.Length == 0) return Bad("Write a note for whoever takes over.");
                    var toEmail = Clean(req.To, 200).ToLowerInvariant();
                    var tag = toEmail.Length == 0 || Same(toEmail, c.Email) ? null : await db.ProcPeople.Find(x => x.Id == ProcPersonTag.Key(c.Ws, toEmail)).FirstOrDefaultAsync();
                    if (tag == null || !tag.Roles.Contains(s.Role)) return Bad("Pick who takes over.");
                    var u = await db.Users.Find(x => x.Email == toEmail).Project(x => new { x.DisplayName }).FirstOrDefaultAsync();
                    var toName = PersonName.Tidy(u?.DisplayName).Name; if (toName.Length == 0) toName = AccessEndpoints.NameFromEmail(toEmail);
                    if (await Box() is { } e) return e;
                    var value = req.Value is { } jv ? (jv.ValueKind == System.Text.Json.JsonValueKind.String ? jv.GetString() : jv.ValueKind == System.Text.Json.JsonValueKind.Number ? jv.GetRawText() : "") : "";
                    r.Handovers.Add(new ProcHandoverDoc
                    {
                        Id = "h" + Guid.NewGuid().ToString("N")[..12], Ref = reff, Role = s.Role, From = c.Me,
                        To = new ProcPersonDoc { Name = toName, Email = toEmail, Pos = tag.Pos }, Note = note, Value = Clean(value, 40), At = DateTime.UtcNow,
                    });
                    Sys("handover", $"Handed over to {toName}: {note}", "handover", toEmail);
                    return null;
                }
                case "deviation":
                {
                    if (!Assigned(c, r, s) || PendingHandover(r, s.Role) != null) return No($"Only the operator doing {reff} can report a deviation.");
                    if (st != null) return Conflict($"{reff} is already {StepState(st)}.");
                    if (rd == null || req.Value is not { ValueKind: System.Text.Json.JsonValueKind.Number } jv || !jv.TryGetDouble(out var v) || double.IsNaN(v) || double.IsInfinity(v))
                        return Bad("Enter the reading first.");
                    if (!OutOf(rd, v)) return Bad($"{Num(v)} {rd.Unit} is within the limit. No deviation needed.");
                    var cur = r.Devs.FirstOrDefault(x => x.Ref == reff);
                    if (cur != null && cur.Value == v && cur.Status == "pending") return Results.Ok(await DetailAsync(db, c, p, r));
                    if (await Box() is { } e) return e;
                    if (cur != null) r.Devs.Remove(cur); // a new value replaces an answered one; the log keeps both
                    r.Devs.Add(new ProcDeviationDoc { Ref = reff, Value = v, Status = "pending", By = c.Me, At = DateTime.UtcNow, To = lead == null ? null : new ProcPersonDoc { Name = lead.Name, Email = lead.Email } });
                    Sys("dev_reported", $"Deviation reported: {Num(v)} {rd.Unit} against a limit of {Num(rd.Min)} to {Num(rd.Max)} {rd.Unit}", "deviation", Num(v));
                    return null;
                }
                case "answer":
                {
                    var dv = r.Devs.FirstOrDefault(x => x.Ref == reff);
                    // reported by the shift lead for someone without an app account: someone else on the crew who can verify answers it (30 Dec)
                    var leadOwn = dv != null && Assignee(r, s) is { Guest: true } && IsMe(c, dv.By);
                    if (leadOwn) return No("Someone else on the crew who can check steps answers this, because the shift lead reported it.");
                    if (!(Reviewer(c, r) || (dv != null && Assignee(r, s) is { Guest: true } && c.Can("verify") && OnCrew(c, r)))) return No(notLead);
                    if (dv == null || dv.Status != "pending") return Conflict("That deviation has already been answered.");
                    if (req.Ok == true)
                    {
                        dv.Status = "accepted"; dv.AnsweredBy = c.Me; dv.AnsweredAt = DateTime.UtcNow;
                        Sys("dev_accepted", $"Deviation accepted: {Num(dv.Value)} {rd?.Unit}".Trim(), "dev_accept", Num(dv.Value));
                        return null;
                    }
                    if (reason.Length == 0) return Bad("Say why it isn't accepted.");
                    dv.Status = "rejected"; dv.AnsweredBy = c.Me; dv.AnsweredAt = DateTime.UtcNow; dv.Reason = reason;
                    if (st == null) r.Steps.Add(new ProcStepState { Ref = reff, Status = "on_hold", Hold = new ProcHoldDoc { Reason = $"Deviation not accepted: {reason}", By = c.Me, At = DateTime.UtcNow } });
                    Sys("dev_rejected", $"Deviation not accepted: {reason}", "dev_reject", reason);
                    return null;
                }
                case "check":
                {
                    // a step the shift lead signed for someone without an app account is checked by someone else on the crew who can verify (30 Dec)
                    if (!(Reviewer(c, r) || (st?.For != null && c.Can("verify") && OnCrew(c, r))))
                        return No(st?.For != null ? "Someone else on the crew who can check steps does this check, because the shift lead signed the step." : notLead);
                    if (r.State != "running") return Conflict("The run is paused. Checks can be confirmed once it is running.");
                    if (st?.Status != "signed") return Conflict($"{reff} isn't waiting for a check.");
                    if (IsMe(c, st.By)) return No("The independent check can't be done by the person who signed the step.");
                    if (req.Ok == true)
                    {
                        st.Status = "done";
                        st.Values.Add(new[] { "Independent check", $"{c.Name}, {PosOf(c, r).ToLowerInvariant()} · {Hhmm(DateTime.UtcNow)}" });
                        Sys("checked", "Independent check confirmed", "check");
                        return null;
                    }
                    if (reason.Length == 0) return Bad("Say what needs doing again.");
                    r.Steps.Remove(st);
                    Sys("sent_back", $"Sent back to {st.By?.Name}: {reason}", "send_back", reason);
                    return null;
                }
            }
            return Results.StatusCode(405);
        });
    }

    /* ---------- New Procedure ---------- */

    private sealed record Member(string Name, string Email, string Pos, bool Review, bool Approve, bool Perform = false, bool Verify = false, string Role = "", bool Access = true);

    /// <summary>Workspace members by name, with what their role may do with procedures. Global administrators are included.</summary>
    /// <summary>withTest: false leaves out the Procedures test accounts (§6) for lists shown to people who aren't administrators;
    /// checks of who may be sent a draft keep them, so an administrator's draft can go to them.</summary>
    /// <summary>everyone who can use Procedures in the workspace; with everyone, also members without Procedures access (Access false),
    /// so the reviewer picker can say why they can't be chosen (brief section 5, gap 8)</summary>
    private static async Task<List<Member>> MembersAsync(MongoStore db, string ws, bool withTest = true, bool everyone = false)
    {
        // the same rule as AccessService.RolesAsync: the best role from e-mail-domain groups, then a member row, administrators everywhere
        var rows = await db.Members.Find(x => x.WorkspaceId == ws).ToListAsync();
        var admins = await db.Users.Find(x => x.IsAdmin && x.Status != "suspended").Project(x => x.Email).ToListAsync();
        var byEmail = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var groupRoles = await db.GroupRoles.Find(x => x.WorkspaceId == ws).ToListAsync();
        if (groupRoles.Count > 0)
        {
            var groups = (await db.Groups.Find(FilterDefinition<AccessGroup>.Empty).ToListAsync()).Where(g => groupRoles.Any(r => r.GroupId == g.Id)).ToList();
            var all = await db.Users.Find(x => x.Status != "suspended").Project(x => x.Email).ToListAsync();
            static int Rank(string r) => r switch { WsRoles.Owner => 5, WsRoles.Editor => 4, WsRoles.Contributor => 3, WsRoles.Signatory => 2, WsRoles.Viewer => 1, _ => 0 };
            foreach (var e in all)
                foreach (var g in groups.Where(g => AccessService.DomainMatches(e, g.Domains)))
                    foreach (var gr in groupRoles.Where(r => r.GroupId == g.Id))
                        if (!byEmail.TryGetValue(e, out var cur) || Rank(gr.Role) > Rank(cur)) byEmail[e] = gr.Role;
        }
        foreach (var m in rows) byEmail[m.Email] = m.Role;
        foreach (var a in admins) byEmail[a] = WsRoles.Admin;
        var emails = byEmail.Keys.ToList();
        var users = (await db.Users.Find(x => emails.Contains(x.Email)).ToListAsync()).ToDictionary(x => x.Email, StringComparer.OrdinalIgnoreCase);
        var tags = (await db.ProcPeople.Find(x => x.WorkspaceId == ws).ToListAsync()).ToDictionary(x => x.Email, StringComparer.OrdinalIgnoreCase);
        var perms = new Dictionary<string, HashSet<string>>();
        Dictionary<string, string>? customNames = null;
        var res = new List<Member>();
        foreach (var (email, role) in byEmail)
        {
            var u = users.GetValueOrDefault(email);
            if (u != null && (u.Status == "suspended" || (u.AccessEnds is { } end && end.Date < DateTime.UtcNow.Date))) continue;
            if (TestAccounts.PermsFor(email) is not { } ps && !perms.TryGetValue(role, out ps)) perms[role] = ps = await PermsAsync(db, role, ws);
            if (!ps.Contains("see") && !everyone) continue;
            var name = PersonName.Tidy(u?.DisplayName).Name; if (name.Length == 0 || name.Contains('@')) name = AccessEndpoints.NameFromEmail(email);
            var pos = tags.GetValueOrDefault(email)?.Pos is { Length: > 0 } tp ? tp : u?.Department ?? "";
            if (!withTest && TestAccounts.IsTest(email)) continue;
            var see = ps.Contains("see");
            var roleName = TestAccounts.IsTest(email) ? "Test account" : role.StartsWith("c-") ? (customNames ??= (await db.CustomRoles.Find(FilterDefinition<CustomRole>.Empty).ToListAsync()).ToDictionary(r => r.Id, r => r.Name)).GetValueOrDefault(role, "Custom") : role;
            res.Add(new Member(name, email.ToLowerInvariant(), pos, see && ps.Contains("review"), see && ps.Contains("approve"), see && ps.Contains("perform"), see && ps.Contains("verify"), roleName, see));
        }
        return res.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Slug(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var ch in s.ToLowerInvariant()) sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        var r = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
        return (r.Length > 40 ? r[..40].TrimEnd('-') : r) is { Length: > 0 } x ? x : "procedure";
    }
    private static readonly System.Text.RegularExpressions.Regex RefRe = new(@"^[A-Za-z0-9][A-Za-z0-9.\-]{0,19}$");
    private static List<string> Lines(IEnumerable<string>? xs, int max, int len) =>
        (xs ?? Array.Empty<string>()).Select(x => Clean(x, len)).Where(x => x.Length > 0).Take(max).ToList();

    /// <summary>Reviewers and approvers by email, checked: members of the workspace who may review / approve, never the
    /// originator, and nobody in both lists (four eyes). need: at least one of each.</summary>
    private static (string? Err, List<ProcPersonDoc> Rv, List<ProcPersonDoc> Ap) CheckPeople(List<Member> members, string[]? reviewers, string[]? approvers, string origEmail, bool need)
    {
        Member? Who(string e) => members.FirstOrDefault(m => Same(m.Email, e));
        List<Member?> Pick(string[]? xs) => (xs ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).Select(Who).ToList();
        var rv = Pick(reviewers); var ap = Pick(approvers);
        var none = (List<ProcPersonDoc>)new();
        if (need && (rv.Count == 0 || ap.Count == 0)) return ("Add at least one reviewer and one approver.", none, none);
        if (rv.Any(x => x == null) || ap.Any(x => x == null)) return ("Reviewers and approvers must be members of this workspace.", none, none);
        if (rv.FirstOrDefault(x => !x!.Review) is { } nr) return ($"{nr.Name} can't review procedures.", none, none);
        if (ap.FirstOrDefault(x => !x!.Approve) is { } na) return ($"{na.Name} can't approve procedures.", none, none);
        if (rv.Concat(ap).Any(x => Same(x!.Email, origEmail))) return ("The originator can't also review or approve it.", none, none);
        if (rv.Any(x => ap.Any(a => Same(a!.Email, x!.Email)))) return ("One person can't both review and approve it.", none, none);
        ProcPersonDoc Doc(Member m) => new() { Name = m.Name, Email = m.Email, Pos = m.Pos };
        return (null, rv.Select(x => Doc(x!)).ToList(), ap.Select(x => Doc(x!)).ToList());
    }

    /// <summary>The draft as the wizard sends it, checked again here: permission, type, people (four eyes; the originator never
    /// reviews or approves), and an import's sections and steps. Answers with the new procedure's id.</summary>
    private static async Task<IResult> CreateAsync(string ws, NewBody req, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
        if (!c.Can("write")) return No("You can't create procedures in this workspace.");
        await EnsureIndexesAsync(db);
        var cid = Clean(req.Cid, 100);
        if (cid.Length > 0 && await db.Procedures.Find(x => x.WorkspaceId == ws && x.Cid == cid && x.CreatedBy == c.Email).Project(x => x.Id).FirstOrDefaultAsync() is { } again)
            return Results.Ok(new { id = again }); // the same request sent twice
        var start = req.Start ?? ""; if (start is not ("import" or "blank" or "copy")) return Bad("Choose how to start.");
        var approved = start == "import" && req.Route == "approved";
        var title = Clean(req.Title, 200); if (title.Length == 0) return Bad("Add a name.");
        var type = CanonType(Clean(req.Type, 80)); if (!TypeNames.Contains(type)) return Bad("Choose a type.");
        var members = await MembersAsync(db, ws);
        Member? Who(string? e) => members.FirstOrDefault(m => Same(m.Email, e));
        ProcPersonDoc Doc(Member m) => new() { Name = m.Name, Email = m.Email, Pos = m.Pos };
        var orig = Who(req.Originator) ?? (Same(req.Originator, c.Email) ? new Member(c.Name, c.Email, "", false, false) : null);
        if (orig == null) return Bad("Choose the originator.");

        var p = new Procedure
        {
            WorkspaceId = ws, Title = title, Code = Clean(req.Code, 60), Type = type, Status = "draft", StatusAt = DateTime.UtcNow, EditedAt = DateTime.UtcNow,
            Owner = Doc(orig), Author = Doc(orig), Route = approved ? "approved" : "draft", Start = start, CreatedBy = c.Email, Cid = cid,
        };
        if (approved)
        {
            p.Rev = Clean(req.Rev, 12); if (p.Rev.Length == 0) return Bad("Add the revision.");
            p.ApprovedOn = Clean(req.ApprovedOn, 10);
            if (!DateTime.TryParseExact(p.ApprovedOn, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return Bad("Add the date it was approved.");
            var by = (req.ApprovedBy ?? Array.Empty<string>()).Where(x => x != null).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).Select(Who).ToList();
            if (by.Count == 0) return Bad("Add who approved it.");
            if (by.Any(x => x == null)) return Bad("Someone in Approved By isn't a member of this workspace.");
            p.ApprovedBy = by.Select(x => Doc(x!)).ToList();
        }
        else
        {
            p.Rev = "0.1";
            // reviewers and approvers are chosen when it is sent for review (brief 9.4t); an older client may still name them here
            var (perr, rv, ap) = CheckPeople(members, req.Reviewers, req.Approvers, orig.Email, need: false);
            if (perr != null) return Bad(perr);
            p.Reviewers = rv; p.Approvers = ap;
            p.ReviewDays = Math.Clamp(req.ReviewDays ?? 5, 1, 60); p.ApproveDays = Math.Clamp(req.ApproveDays ?? 3, 1, 60);
        }

        if (start == "copy")
        {
            var from = await ProcAsync(db, c, Clean(req.From, 100));
            if (from == null) return Bad("Choose the procedure to copy.");
            p.CopiedFrom = from.Id; p.OverviewNum = from.OverviewNum; p.Overview = from.Overview;
            // every field of the sections and steps (notes, pictures, tables, steady conditions); import flags are not copied
            p.Sections = from.Sections.Select(x => MongoDB.Bson.Serialization.BsonSerializer.Deserialize<ProcSectionDoc>(MongoDB.Bson.BsonExtensionMethods.ToBsonDocument(x))).ToList();
            p.Steps = from.Steps.Select(x => MongoDB.Bson.Serialization.BsonSerializer.Deserialize<ProcStepDoc>(MongoDB.Bson.BsonExtensionMethods.ToBsonDocument(x))).ToList();
            foreach (var st in p.Steps) st.Flag = "";
        }
        else if (start == "import")
        {
            var ct = req.Content;
            if (ct?.Doc is { } idoc)
            {
                // a document mapped by the structured reader (brief 9.4aq) arrives as the editor's document: the same checks as a save
                if (idoc.Sections == null || idoc.Sections.Length == 0 || idoc.Sections.All(z => z?.Steps is not { Length: > 0 })) return Bad("The document had no steps.");
                if (idoc.Sections.Length > MaxSections || idoc.Sections.Sum(z => z?.Steps?.Length ?? 0) > MaxSteps) return Bad("The document is too long to import.");
                // the Overview pictures and appendix drawings the caller uploaded for it (name and size from storage)
                var bwant = BlockFileIds(idoc).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f!).Distinct().Take(200).ToList();
                var bhad = bwant.Count == 0 ? new Dictionary<string, DryFile>() : (await db.Files.Find(x => bwant.Contains(x.Id) && x.UploadedBy == c.Email)
                    .Project(x => new DryFile { Id = x.Id, Name = x.FileName, Type = x.ContentType, Size = x.Size }).ToListAsync()).ToDictionary(f => f.Id);
                var (berr, bsecs, bsteps, bov) = Build(p, idoc, bhad, import: true);
                if (berr != null) return Bad(berr);
                p.Sections = bsecs; p.Steps = bsteps; p.Overview = bov;
                p.OverviewNum = Clean(idoc.OverviewNum, 12) is { Length: > 0 } ion ? ion : "1";
                p.Num = NumOf(idoc.Num) is { Length: > 0 } inm ? inm : "dec";
                var ifid = Clean(req.File, 100);
                if (ifid.Length > 0)
                {
                    if (await FilesAsync(db, c, new[] { ifid }) is not { Count: 1 }) return Bad("Upload the document again.");
                    p.SourceFile = ifid;
                }
            }
            else
            {
            if (ct?.Steps == null || ct.Steps.Length == 0) return Bad("The document had no steps.");
            if (ct.Steps.Length > MaxSteps || (ct.Sections?.Length ?? 0) > MaxSections) return Bad("The document is too long to import.");
            if (ct.Steps.Any(x => x == null) || (ct.Sections ?? Array.Empty<NewSection>()).Any(x => x == null)) return Bad("The document couldn't be read.");
            if (ct.Steps.Sum(x => (long)(x.Text?.Length ?? 0) + (x.Caution?.Length ?? 0)) > 4_000_000) return Bad("The document is too long to import.");
            var secs = new List<ProcSectionDoc>();
            foreach (var x in ct.Sections ?? Array.Empty<NewSection>())
            {
                var k = Clean(x.Key, 20); if (!RefRe.IsMatch(k) || secs.Any(y => y.Key == k)) return Bad($"Activity \"{k}\" can't be read.");
                secs.Add(new ProcSectionDoc { Key = k, Title = Clean(x.Title, 200) });
            }
            var steps = new List<ProcStepDoc>();
            foreach (var x in ct.Steps)
            {
                var r = Clean(x.Ref, 20);
                if (!RefRe.IsMatch(r) || steps.Any(y => y.Ref == r)) return Bad($"Step \"{r}\" can't be read.");
                var sec = Clean(x.Section, 20); if (secs.All(y => y.Key != sec)) return Bad($"Step {r} isn't in an activity.");
                var role = (x.Role ?? "").ToLowerInvariant(); if (!StepRoles.Contains(role)) role = "panel";
                ProcReadingDoc? rd = null;
                if (x.Reading is { } nr)
                {
                    if (nr.Min is not { } lo || nr.Max is not { } hi || !double.IsFinite(lo) || !double.IsFinite(hi) || lo > hi) return Bad($"The limits of {r} can't be read.");
                    rd = new ProcReadingDoc { Label = Clean(nr.Label, 80) is { Length: > 0 } l ? l : "Reading", Unit = Clean(nr.Unit, 20), Min = lo, Max = hi };
                }
                steps.Add(new ProcStepDoc
                {
                    Ref = r, Section = sec, Text = Clean(x.Text, MaxText), Role = role, Caution = Clean(x.Caution, MaxText), Reading = rd,
                    Photo = x.Photo == true, Note = x.Note == true, Verify = x.Verify == true, HoldPoint = x.HoldPoint == true, Free = x.Free == true,
                    After = Clean(x.After, 20), Flag = Clean(x.Flag, 300),
                });
            }
            foreach (var st in steps) if (st.After.Length > 0 && steps.All(y => y.Ref != st.After)) st.After = "";
            p.Sections = secs.Where(sx => steps.Any(st => st.Section == sx.Key)).ToList(); p.Steps = steps;
            p.OverviewNum = Clean(ct.OverviewNum, 12) is { Length: > 0 } on ? on : "1";
            p.Num = NumOf(ct.Num) is { Length: > 0 } nm ? nm : "dec"; // an import keeps its document's numbering
            var o = ct.Overview;
            p.Overview = o == null ? null : new ProcOverviewDoc
            {
                Purpose = Lines(o.Purpose, 50, 2000), Prerequisites = Lines(o.Prerequisites, 100, 1000), Start = Clean(o.Start, 4000), End = Clean(o.End, 4000), Ppe = Clean(o.Ppe, 2000),
                Hazards = (o.Hazards ?? Array.Empty<NewHazard>()).Where(h => h != null).Take(100).Select(h => new ProcHazardDoc { Title = Clean(h.Title, 200), Text = Clean(h.Text, 2000) }).Where(h => h.Title.Length + h.Text.Length > 0).ToList(),
                References = (o.References ?? Array.Empty<NewRef>()).Where(h => h != null).Take(100).Select(h => new ProcReferenceDoc { Kind = Clean(h.Kind, 60), Text = Clean(h.Text, 500) }).Where(h => h.Text.Length > 0).ToList(),
            };
            var fid = Clean(req.File, 100);
            if (fid.Length > 0)
            {
                if (await FilesAsync(db, c, new[] { fid }) is not { Count: 1 }) return Bad("Upload the document again.");
                p.SourceFile = fid; // the signed PDF itself is added with the check gates; this is the Word document it was read from
            }
            }
        }

        var baseId = Slug(p.Code.Length > 0 ? p.Code : title); var id = baseId;
        if (baseId is "people" or "files" or "new" or "notices") id = baseId = "procedure-" + baseId; // ids that are also routes
        for (var i = 2; await db.Procedures.Find(x => x.Id == id).AnyAsync(); i++) id = $"{baseId}-{i}";
        p.Id = id;
        try { await db.Procedures.InsertOneAsync(p); }
        catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            if (cid.Length > 0 && await db.Procedures.Find(x => x.WorkspaceId == ws && x.Cid == cid && x.CreatedBy == c.Email).Project(x => x.Id).FirstOrDefaultAsync() is { } same)
                return Results.Ok(new { id = same }); // the same request, sent twice at once
            return Conflict("Someone created a procedure with the same number at the same moment. Try again.");
        }
        await LogAsync(db, c, p, "", start == "import" ? "import" : start == "copy" ? "copy" : "create", detail: approved ? $"Approved Rev {p.Rev}" : "");
        await access.AuditAsync(http.User, ws, "proc.create", $"{p.Id}: {p.Title}");
        if (start == "import") // "Import of … finished: 106 steps, 2 items to check" (9.4aw), to the importer
            await NotifyAsync(db, access, p, "import_done", c.Me, new[] { c.Email }, stage: "edit",
                extra: new() { ["steps"] = p.Steps.Count.ToString(CultureInfo.InvariantCulture), ["flags"] = p.Steps.Count(s => s.Flag.Length > 0).ToString(CultureInfo.InvariantCulture) });
        return Results.Ok(new { id = p.Id });
    }
}
