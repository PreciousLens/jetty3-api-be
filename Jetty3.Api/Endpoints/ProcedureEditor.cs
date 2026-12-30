using System.Text.RegularExpressions;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>The draft editor (build step j). GET /{id}/edit gives the draft as the editor works on it: steps and sections
/// with ids that stay the same when they move, notes, pictures, tables and steady conditions. PUT /{id}/content saves the
/// whole draft; the server numbers it again from the order (chapter.section.step) and refuses a save based on an older
/// version, so two people never overwrite each other silently. POST /{id}/send sends it for review. Only the draft's
/// author, or someone who owns procedures, may change it, and only while it is a draft.</summary>
public static partial class ProcedureEndpoints
{
    /// <summary>Id: stable per note (9.4ai). RvDel: only in a reviewer's working copy, a submitted note they want deleted.</summary>
    public record EdNoteB(string? K, string? T, int? Span, string? Id = null, bool? RvDel = null, string[]? Covers = null);
    public record EdReadingB(string? Label, string? Unit, double? Min, double? Max);
    public record EdFileB(string? Id, string? Name, string? Type, long? Size);
    public record EdPicB(EdFileB? File, string? Cap);
    public record EdStepB(string? Id, string? Text, string[]? Roles, string? Other, string? Info, EdNoteB[]? Notes, EdReadingB? Reading, bool? Photo, bool? Comment,
        bool? HoldPoint, bool? Verify, string? Starts, string[][]? Table, EdPicB[]? Pics, EdFileB[]? Files, string[]? Links, string? Flag, bool? Pid, bool? RvDel = null, string? Saved = null,
        string? No = null, string? Head = null, EdLineupB? Lineup = null);
    /// <summary>a line-up check (9.4az): the kind and its items</summary>
    public record EdLineupB(string? Kind, EdLineupRowB[]? Rows);
    public record EdLineupRowB(string? N, string? Tag, string? Desc, string? Pefs, string? Req);
    public record EdSectionB(string? Id, string? Ch, string? Title, string[]? Init, string[]? Fin, EdStepB[]? Steps, EdNoteB[]? Notes = null, string? InitLabel = null, string? FinLabel = null, string? No = null);
    public record EdBlockB(string? T, string? Text, string[]? Head, string[][]? Rows, EdFileB? File, string? Cap, int? Lv = null);
    public record EdPartB(string? N, string? Title, string? Kind, EdBlockB[]? Blocks);
    public record EdAppB(string? Id, string? Key, string? Title, string? Kind, EdBlockB[]? Blocks);
    /// <summary>Parts and Apps: an imported document's front parts and appendices (import b); null keeps what is stored</summary>
    public record EdOverviewB(string? Summary, string? Purpose, string[]? Prereq, string? Start, string? End, string[]? Haz, string[]? Refs, string? Ppe, EdPartB[]? Parts = null);
    public record EdDocB(string? OverviewNum, EdOverviewB? Overview, EdSectionB[]? Sections, string? Num = null, EdAppB[]? Apps = null, string[]? CrewRoles = null);
    public record SaveBody(int? Version, string? Title, EdDocB? Doc);
    public record DismissBody(string[]? Keys);
    public record SendBody(string? Cid, int? Version, string[]? Reviewers, string[]? Approvers, int? ReviewDays, int? ApproveDays, string? Note, bool? Minor = null);

    /// <summary>danger is the fourth label type of the ANSI Z535 / ISO 3864 preset (company rules)</summary>
    private static readonly string[] NoteKinds = { "danger", "warning", "caution", "note" };
    private static readonly Regex ChRe = new(@"^[A-Za-z0-9]{0,6}$"), IdRe = new(@"^[A-Za-z0-9_.\-]{1,60}$"), SchemeRe = new(@"^[a-z][a-z0-9+.\-]*:", RegexOptions.IgnoreCase);
    private const int MaxNotes = 20, MaxPics = 30, MaxStepFiles = 20, MaxLinks = 20, MaxRows = 60, MaxCols = 20, MaxLines = 100;
    private const int MaxParts = 20, MaxApps = 30, MaxBlocks = 200, MaxBlockRows = 200, MaxBlockCols = 30, MaxLineupRows = 300;
    private static readonly HashSet<string> LineupKinds = new() { "Manual valves", "Control valves", "Spades and blinds", "Relief valves", "Other" };
    /// <summary>a line-up as sent: a known kind, items with something in them; null when there is none</summary>
    private static ProcLineupDoc? Lineup(EdLineupB? l)
    {
        if (l == null) return null;
        var rows = (l.Rows ?? Array.Empty<EdLineupRowB>()).Where(r => r != null).Take(MaxLineupRows)
            .Select(r => new ProcLineupRowDoc { N = Clean(r.N, 24), Tag = Clean(r.Tag, 80), Desc = Clean(r.Desc, 1000), Pefs = Clean(r.Pefs, 80), Req = Clean(r.Req, 80) })
            .Where(r => (r.N + r.Tag + r.Desc + r.Pefs + r.Req).Length > 0).ToList();
        return new ProcLineupDoc { Kind = LineupKinds.Contains(l.Kind ?? "") ? l.Kind! : "Other", Rows = rows };
    }
    private static object? LineupJson(ProcLineupDoc? l) => l == null ? null : new { kind = l.Kind, rows = l.Rows.Select(r => new { n = r.N, tag = r.Tag, desc = r.Desc, pefs = r.Pefs, req = r.Req }) };
    private static EdLineupB? LineupEd(ProcLineupDoc? l) => l == null ? null : new EdLineupB(l.Kind, l.Rows.Select(r => new EdLineupRowB(r.N, r.Tag, r.Desc, r.Pefs, r.Req)).ToArray());
    private static readonly string[] BlockKinds = { "p", "h", "li", "table", "pic", "file" }, PartKinds = { "front", "safety", "appendices", "docs", "strategy", "sketch", "other" }, AppKinds = { "file", "table", "log", "text" };
    private static readonly Regex AppKeyRe = new(@"^[A-Z]?\d{0,2}[A-Z]?$");

    private static object BlockJson(ProcBlockDoc b) => new { t = b.T, text = b.Text.Length > 0 ? b.Text : null, head = b.Head, rows = b.Rows, file = b.File == null ? null : FileJson(b.File), cap = b.Cap.Length > 0 ? b.Cap : null, lv = b.Lv > 0 ? b.Lv : (int?)null };
    /// <summary>the files of the front parts and appendices</summary>
    private static IEnumerable<DryFile> PartFiles(ProcOverviewDoc? o) =>
        o == null ? Enumerable.Empty<DryFile>() : (o.Parts ?? new()).SelectMany(x => x.Blocks).Concat((o.Apps ?? new()).SelectMany(x => x.Blocks)).Where(b => b.File != null).Select(b => b.File!);
    private static IEnumerable<string?> BlockFileIds(EdDocB d) =>
        (d.Overview?.Parts ?? Array.Empty<EdPartB>()).Where(x => x != null).SelectMany(x => x.Blocks ?? Array.Empty<EdBlockB>())
            .Concat((d.Apps ?? Array.Empty<EdAppB>()).Where(x => x != null).SelectMany(x => x.Blocks ?? Array.Empty<EdBlockB>())).Select(b => b?.File?.Id);
    /// <summary>blocks from the client: known kinds, text and tables cut to size, pictures and files only the draft may use</summary>
    private static List<ProcBlockDoc> Blocks(EdBlockB[]? bs, Func<string?, DryFile?> fileOf) =>
        (bs ?? Array.Empty<EdBlockB>()).Where(b => b != null && BlockKinds.Contains(b.T)).Take(MaxBlocks).Select(b => b.T switch
        {
            "table" => new ProcBlockDoc { T = "table", Head = (b.Head ?? Array.Empty<string>()).Take(MaxBlockCols).Select(x => Clean(x, 500)).ToList(),
                Rows = (b.Rows ?? Array.Empty<string[]>()).Where(r => r != null).Take(MaxBlockRows).Select(r => r.Take(MaxBlockCols).Select(x => Clean(x, 2000)).ToList()).ToList() },
            "pic" or "file" => fileOf(b.File?.Id) is { } f ? new ProcBlockDoc { T = b.T!, File = f, Cap = Clean(b.Cap, 500) } : null,
            // a bullet keeps its level (0 a bullet, 1 a sub-bullet, 2 under that), as the document has it
            _ => new ProcBlockDoc { T = b.T!, Text = Clean(b.Text, MaxText), Lv = b.T == "li" ? Math.Clamp(b.Lv ?? 0, 0, 2) : 0 },
        }).Where(b => b != null && (b.T is "table" or "pic" or "file" || b.Text.Length > 0)).Select(b => b!).ToList();

    /// <summary>a reading outside its limits; a limit that isn't set yet (a draft) doesn't count</summary>
    private static bool OutOf(ProcReadingDoc rd, double v) => (!rd.NoMin && v < rd.Min) || (!rd.NoMax && v > rd.Max);

    /// <summary>the author (or someone who owns procedures) while it is a draft</summary>
    private static bool CanEdit(Ctx c, Procedure p) => p.Status == "draft" && c.Can("write") && (IsMe(c, p.Author) || c.Can("own"));
    /// <summary>an imported approved document waiting for its checks can still be corrected against the signed copy by its
    /// importer (or someone who owns procedures): it never goes to review or approval (29 Dec). A correction sends every check
    /// already confirmed back to pending, so the checkers confirm the wording as it now is.</summary>
    private static bool CanEditChecks(Ctx c, Procedure p) => p.Status == "waiting_for_checks" && p.Route == "approved" && c.Can("write") && (IsMe(c, p.Author) || c.Can("own"));

    /// <summary>"4" in 4.2; "" when the number has no chapter (1, 2, 3)</summary>
    private static string ChOf(string key) { var i = key.LastIndexOf('.'); return i > 0 ? key[..i] : ""; }
    private static string SecId(ProcSectionDoc s) => s.Id.Length > 0 ? s.Id : "sec-" + s.Key;
    private static string StepId(ProcStepDoc s) => s.Id.Length > 0 ? s.Id : "st-" + s.Ref;
    private static string HazLine(ProcHazardDoc h) => h.Title.Length > 0 && h.Text.Length > 0 ? $"{h.Title}. {h.Text}" : h.Title + h.Text;
    private static string RefLine(ProcReferenceDoc r) => r.Kind.Length > 0 ? $"{r.Kind} {r.Text}" : r.Text;
    /// <summary>still a draft at this version (a draft never saved from the editor has no version field: that is version 0)</summary>
    private static FilterDefinition<Procedure> SameDraft(string id, int ver)
    {
        var F = Builders<Procedure>.Filter;
        return F.Eq(x => x.Id, id) & F.Eq(x => x.Status, "draft") & (ver == 0 ? F.Or(F.Eq("version", 0), F.Exists("version", false)) : F.Eq(x => x.Version, ver));
    }
    private static object FileJson(DryFile f) => new { id = f.Id, name = f.Name, type = f.Type, size = f.Size };

    private static void MapEditor(RouteGroupBuilder g)
    {
        g.MapGet("/{id}/edit", async (string ws, string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(await EditJsonAsync(db, c, p));
        });
        g.MapPut("/{id}/content", (string ws, string id, SaveBody req, MongoStore db, AccessService access, HttpContext http) => SaveAsync(ws, id, req, db, access, http));
        g.MapPost("/{id}/send", (string ws, string id, SendBody req, MongoStore db, AccessService access, HttpContext http) => SendAsync(ws, id, req, db, access, http));
        g.MapPut("/{id}/check/dismissed", async (string ws, string id, DismissBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            // the checker's dismissed findings (brief 9.4a): the author's choice, remembered while it is a draft
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            if (!CanEdit(c, p)) return No($"Only {p.Author?.Name ?? "its author"} can change this draft.");
            var keys = (req.Keys ?? Array.Empty<string>()).Where(k => k != null).Select(k => Clean(k, 120)).Where(k => k.Length > 0).Distinct().Take(500).ToList();
            var res = await db.Procedures.UpdateOneAsync(x => x.Id == p.Id && x.Status == "draft", Builders<Procedure>.Update.Set(x => x.CheckDismissed, keys));
            if (res.MatchedCount == 0) return Conflict("It isn't a draft any more.");
            return Results.Ok(new { dismissed = keys });
        });
    }

    private static async Task<object> EditJsonAsync(MongoStore db, Ctx c, Procedure p)
    {
        DryFile? src = null;
        if (p.SourceFile.Length > 0)
            src = await db.Files.Find(x => x.Id == p.SourceFile).Project(x => new DryFile { Id = x.Id, Name = x.FileName, Type = x.ContentType, Size = x.Size }).FirstOrDefaultAsync();
        var rules = await RulesOfAsync(db, c.Ws);
        var prevRev = p.RevOf.Length == 0 ? null : await db.Procedures.Find(x => x.Id == p.RevOf && x.WorkspaceId == p.WorkspaceId).Project(x => x.Rev).FirstOrDefaultAsync();
        return new
        {
            me = Me(c), now = Utc(DateTime.UtcNow), canEdit = CanEdit(c, p) || CanEditChecks(c, p),
            proc = new
            {
                id = p.Id, code = p.Code, title = p.Title, type = p.Type, rev = p.Rev, status = p.Status, route = p.Route,
                author = p.Author == null ? null : Person(p.Author), reviewers = p.Reviewers.Select(Person), approvers = p.Approvers.Select(Person),
                reviewDays = p.ReviewDays, approveDays = p.ApproveDays, version = p.Version, editedAt = p.EditedAt == null ? null : Utc(p.EditedAt),
                sourceFile = src == null ? null : FileJson(src),
                revOf = p.RevOf.Length > 0 ? new { id = p.RevOf, rev = prevRev } : null,
                // a minor revision goes straight to approval with at least this many approvers (brief 9.4av 5)
                minor = p.RevOf.Length > 0 && p.Minor, minorApprovers = MinorApproversOf(rules),
            },
            gates = p.Route == "approved" ? GatesJson(c, p, CheckersFor(rules, p.Type)) : null,
            house = HouseJson(rules),
            defaults = CanEdit(c, p) && p.Route == "draft" ? DefaultsJson(rules, p) : null,
            dismissed = p.CheckDismissed,
            field = CanEdit(c, p) ? await FieldJsonAsync(db, p) : null,
            doc = DocJson(p),
        };
    }

    /// <summary>the document in the editor's shape (the editor, preview and review pages all read this)</summary>
    private static string SteadyLabel(string? s) => Clean(s, 20) is var l && (l is "Initial" or "Intermediate" or "Final") ? l : "";
    private static object NoteJson(ProcNoteDoc n) => new { k = n.K, t = n.T, id = n.Id, covers = n.Covers is { Count: > 0 } c ? c : null };

    private static object DocJson(Procedure p)
    {
        var idOfRef = p.Steps.GroupBy(s => s.Ref).ToDictionary(g => g.Key, g => StepId(g.First()));
        var o = p.Overview ?? new ProcOverviewDoc();
        return new
            {
                overviewNum = p.OverviewNum.Length > 0 ? p.OverviewNum : "1–3",
                num = p.Num.Length > 0 ? p.Num : null,
                overview = new
                {
                    summary = o.Summary, purpose = string.Join("\n\n", o.Purpose), prereq = o.Prerequisites, start = o.Start, end = o.End,
                    haz = o.Hazards.Select(HazLine), refs = o.References.Select(RefLine), ppe = o.Ppe.Length > 0 ? o.Ppe : null,
                    parts = o.Parts is { Count: > 0 } ps ? ps.Select(x => new { n = x.N, title = x.Title, kind = x.Kind, blocks = x.Blocks.Select(BlockJson) }) : null,
                },
                apps = o.Apps is { Count: > 0 } aps ? aps.Select(x => new { id = x.Id, key = x.Key, title = x.Title, kind = x.Kind, blocks = x.Blocks.Select(BlockJson) }) : null,
                crewRoles = o.CrewRoles is { Count: > 0 } cr ? cr : null,
                sections = p.Sections.Select(s => new
                {
                    id = SecId(s), ch = s.Ch ?? ChOf(s.Key), no = s.No.Length > 0 ? s.No : null, title = s.Title, init = s.Init ?? new(), fin = s.Fin ?? new(),
                    initLabel = s.InitLabel.Length > 0 ? s.InitLabel : null, finLabel = s.FinLabel.Length > 0 ? s.FinLabel : null,
                    notes = (s.Notes ?? new()).Select(NoteJson),
                    steps = p.Steps.Where(x => x.Section == s.Key).Select(x => new
                    {
                        id = StepId(x), text = x.Text, roles = x.Roles is { Count: > 0 } rl ? rl : new List<string> { x.Role },
                        other = x.Other.Length > 0 ? x.Other : null, info = x.Info.Length > 0 ? x.Info : null,
                        notes = x.Notes ?? (x.Caution.Length > 0 ? new List<ProcNoteDoc> { new() { K = "caution", T = x.Caution } } : new()),
                        reading = x.Reading == null ? null : new { label = x.Reading.Label, unit = x.Reading.Unit, min = x.Reading.NoMin ? (double?)null : x.Reading.Min, max = x.Reading.NoMax ? (double?)null : x.Reading.Max },
                        photo = x.Photo, comment = x.Note, holdPoint = x.HoldPoint, verify = x.Verify,
                        starts = x.Free ? "none" : x.After.Length > 0 && idOfRef.TryGetValue(x.After, out var a) ? a : "prev",
                        table = x.Table, pics = (x.Pics ?? new()).Select(pc => new { file = FileJson(pc.File), cap = pc.Cap }),
                        files = (x.Files ?? new()).Select(FileJson), links = x.Links ?? new(),
                        flag = x.Flag.Length > 0 ? x.Flag : null, @checked = x.Flag.Length == 0 && x.Checked.Length > 0 ? x.Checked : null, pid = x.Pid,
                        saved = x.Saved.Length > 0 ? x.Saved : null, savedName = x.Saved.Length > 0 ? x.SavedName : null,
                        no = x.No.Length > 0 ? x.No : null, head = x.Head.Length > 0 ? x.Head : null, lineup = LineupJson(x.Lineup),
                    }),
                }),
            };
    }

    /// <summary>the stored document as the editor would send it back (review: suggestions are applied to this)</summary>
    private static EdDocB ToEd(Procedure p)
    {
        var idOfRef = p.Steps.GroupBy(s => s.Ref).ToDictionary(g => g.Key, g => StepId(g.First()));
        var o = p.Overview ?? new ProcOverviewDoc();
        static EdFileB F(DryFile f) => new(f.Id, f.Name, f.Type, f.Size);
        return new EdDocB(p.OverviewNum,
            new EdOverviewB(o.Summary, string.Join("\n\n", o.Purpose), o.Prerequisites.ToArray(), o.Start, o.End, o.Hazards.Select(HazLine).ToArray(), o.References.Select(RefLine).ToArray(), o.Ppe),
            p.Sections.Select(s => new EdSectionB(SecId(s), s.Ch ?? ChOf(s.Key), s.Title, (s.Init ?? new()).ToArray(), (s.Fin ?? new()).ToArray(),
                p.Steps.Where(x => x.Section == s.Key).Select(x => new EdStepB(StepId(x), x.Text, (x.Roles is { Count: > 0 } rl ? rl : new List<string> { x.Role }).ToArray(), x.Other, x.Info,
                    (x.Notes ?? (x.Caution.Length > 0 ? new List<ProcNoteDoc> { new() { K = "caution", T = x.Caution } } : new())).Select(n => new EdNoteB(n.K, n.T, n.Span, n.Id)).ToArray(),
                    x.Reading == null ? null : new EdReadingB(x.Reading.Label, x.Reading.Unit, x.Reading.NoMin ? null : x.Reading.Min, x.Reading.NoMax ? null : x.Reading.Max),
                    x.Photo, x.Note, x.HoldPoint, x.Verify, x.Free ? "none" : x.After.Length > 0 && idOfRef.TryGetValue(x.After, out var a) ? a : "prev",
                    x.Table?.Select(r => r.ToArray()).ToArray(), (x.Pics ?? new()).Select(pc => new EdPicB(F(pc.File), pc.Cap)).ToArray(),
                    (x.Files ?? new()).Select(F).ToArray(), (x.Links ?? new()).ToArray(), x.Flag, x.Pid, null, x.Saved, x.No, x.Head, LineupEd(x.Lineup))).ToArray(),
                (s.Notes ?? new()).Select(n => new EdNoteB(n.K, n.T, n.Span, n.Id, null, n.Covers?.ToArray())).ToArray(), s.InitLabel, s.FinLabel, s.No)).ToArray());
    }

    /// <summary>the files a draft already has, by id</summary>
    private static Dictionary<string, DryFile> FilesOf(Procedure p) =>
        p.Steps.SelectMany(s => (s.Pics ?? new()).Select(x => x.File).Concat(s.Files ?? new())).Concat(PartFiles(p.Overview)).GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.First());

    private static async Task<IResult> SaveAsync(string ws, string id, SaveBody req, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
        var p = await ProcAsync(db, c, id); if (p == null) return Gone();
        // the owner resolving edits in the full editor too (9.4ay gap 1); each edit is recorded, and approvers see them
        var resolving = p.Status == "resolving"; var checking = p.Status == "waiting_for_checks" && p.Route == "approved";
        if (p.Status != "draft" && !resolving && !checking) return Conflict("It has been sent on for review, so it can't be changed here any more.");
        if (resolving ? !CanResolve(c, p) : checking ? !CanEditChecks(c, p) : !CanEdit(c, p)) return No($"Only {p.Author?.Name ?? "its author"} can change this draft.");
        if (req.Version is not { } ver || req.Doc?.Sections == null) return Bad("The draft couldn't be read.");
        if (ver != p.Version) return Conflict("Someone else saved this draft while you were editing. Reload to see their changes.");
        var d = req.Doc;
        if (d.Sections.Length > MaxSections || d.Sections.Sum(s => s?.Steps?.Length ?? 0) > MaxSteps) return Bad("The procedure is too long.");
        if (d.Sections.Length == 0) return Bad("A procedure needs at least one section.");

        // pictures and documents: ones the draft already had, or ones the caller uploaded (name and size from storage, never the client)
        var had = FilesOf(p);
        var want = d.Sections.SelectMany(s => s?.Steps ?? Array.Empty<EdStepB>()).Where(x => x != null)
            .SelectMany(x => (x.Pics ?? Array.Empty<EdPicB>()).Select(pc => pc?.File?.Id).Concat((x.Files ?? Array.Empty<EdFileB>()).Select(f => f?.Id)))
            .Concat(BlockFileIds(d))
            .Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f!).Distinct().Where(f => !had.ContainsKey(f)).ToList();
        if (want.Count > 500) return Bad("Too many pictures and documents.");
        var fresh = want.Count == 0 ? new() : await db.Files.Find(x => want.Contains(x.Id) && x.UploadedBy == c.Email)
            .Project(x => new DryFile { Id = x.Id, Name = x.FileName, Type = x.ContentType, Size = x.Size }).ToListAsync();
        foreach (var f in fresh) had[f.Id] = f;
        var (err, secs, steps, ov) = Build(p, d, had);
        if (err != null) return Bad(err);
        await SavedNamesAsync(db, c, steps);
        var title = Clean(req.Title, 200); if (title.Length == 0) title = p.Title;
        var on = Clean(d.OverviewNum, 12); if (on.Length == 0) on = p.OverviewNum;
        var num = d.Num == null ? p.Num : NumOf(d.Num);
        var now = DateTime.UtcNow;
        var up = Builders<Procedure>.Update
            .Set(x => x.Title, title).Set(x => x.OverviewNum, on).Set(x => x.Num, num).Set(x => x.Overview, ov).Set(x => x.Sections, secs).Set(x => x.Steps, steps)
            .Set(x => x.EditedAt, now).Set(x => x.Version, ver + 1);
        var filter = SameDraft(p.Id, ver);
        if (resolving)
        {
            var before = ToEd(p);
            var after = new Procedure { Id = p.Id, OverviewNum = on, Num = num, Sections = secs, Steps = steps, Overview = ov };
            var edits = EditsBetween(before, ToEd(after), after, new ProcPersonDoc { Name = c.Name, Email = c.Email }, now);
            if (title != p.Title) edits.Add(new ProcOwnerEditDoc { Kind = "ov", On = "title", Field = "title", By = new ProcPersonDoc { Name = c.Name, Email = c.Email }, At = now });
            up = up.Set(x => x.OwnerEdits, p.OwnerEdits.Concat(edits).TakeLast(2000).ToList()).Set(x => x.OpenItems, OpenOf(p));
            var F = Builders<Procedure>.Filter;
            filter = F.Eq(x => x.Id, p.Id) & F.Eq(x => x.Status, "resolving") & (ver == 0 ? F.Or(F.Eq("version", 0), F.Exists("version", false)) : F.Eq(x => x.Version, ver));
            if (edits.Count > 0) await LogAsync(db, c, p, "", "owner_edit", edits.Count == 1 ? edits[0].Ref : "", detail: string.Join(", ", edits.Select(e => (e.Ref.Length > 0 ? e.Ref + " " : "") + e.Field).Distinct().Take(20)));
        }
        if (checking)
        {
            var reset = p.Gates.Any(g => g.Kind == "person" && g.State == "confirmed");
            var gates = p.Gates.Select(g => g.Kind == "person" ? new ProcGateDoc { Kind = g.Kind, Name = g.Name, Email = g.Email, State = "pending" } : g).ToList();
            var first = gates.FirstOrDefault(g => g.Kind == "person");
            up = up.Set(x => x.Gates, gates).Set(x => x.Checker, first == null ? null : new ProcPersonDoc { Name = first.Name, Email = first.Email });
            var F = Builders<Procedure>.Filter;
            filter = F.Eq(x => x.Id, p.Id) & F.Eq(x => x.Status, "waiting_for_checks") & (ver == 0 ? F.Or(F.Eq("version", 0), F.Exists("version", false)) : F.Eq(x => x.Version, ver));
            if (reset) await LogAsync(db, c, p, "", "check_edit", detail: "corrected during checks: checks start again");
        }
        var res = await db.Procedures.UpdateOneAsync(filter, up);
        if (res.MatchedCount == 0) return Conflict(resolving ? "The procedure changed while you were editing (a change was accepted or rejected). Reload to see it." : "Someone else saved this draft while you were editing. Reload to see their changes.");
        return Results.Ok(new { version = ver + 1, editedAt = Utc(now) });
    }

    /// <summary>checks and numbers a document from the editor (or the stored one with a suggestion applied): sections,
    /// steps and overview ready to store. had: the files it may use.</summary>
    private static (string? Err, List<ProcSectionDoc> Secs, List<ProcStepDoc> Steps, ProcOverviewDoc Ov) Build(Procedure p, EdDocB d, Dictionary<string, DryFile> had, bool import = false)
    {
        (string?, List<ProcSectionDoc>, List<ProcStepDoc>, ProcOverviewDoc) Fail(string m) => (m, new(), new(), new());
        if (d.Sections == null || d.Sections.Length == 0) return Fail("A procedure needs at least one section.");
        DryFile? FileOf(string? fid) => fid != null && had.TryGetValue(fid, out var f) ? f : null;

        var old = p.Steps.GroupBy(StepId).ToDictionary(g => g.Key, g => g.First());
        var ids = new HashSet<string>();
        string Uid(string? want, string pre) { var x = Clean(want, 60); if (!IdRe.IsMatch(x) || !ids.Add(x)) { do x = pre + Guid.NewGuid().ToString("N")[..10]; while (!ids.Add(x)); } return x; }
        List<string> Ls(IEnumerable<string>? xs, int len) => (xs ?? Array.Empty<string>()).Select(x => Clean(x, len)).Where(x => x.Length > 0).Take(MaxLines).ToList();

        var secs = new List<ProcSectionDoc>(); var steps = new List<ProcStepDoc>(); var starts = new List<(ProcStepDoc St, string Want)>();
        var refOf = new Dictionary<string, string>(); var per = new Dictionary<string, int>();
        foreach (var s in d.Sections)
        {
            if (s == null) return Fail("The draft couldn't be read.");
            var ch = Clean(s.Ch, 6); if (!ChRe.IsMatch(ch)) ch = "4";
            var k = per.GetValueOrDefault(ch) + 1; per[ch] = k; var key = ch.Length > 0 ? $"{ch}.{k}" : k.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var sn = (s.Notes ?? Array.Empty<EdNoteB>()).Where(z => z != null && z.RvDel != true).Take(MaxNotes)
                .Select(z => new ProcNoteDoc { K = NoteKinds.Contains(z.K) ? z.K! : "note", T = Clean(z.T, MaxText), Id = Uid(z.Id, "n"), Covers = z.Covers is { Length: > 0 } cv ? cv.Select(c => Clean(c, 60)).Where(c => c.Length > 0).Distinct().Take(MaxSections).ToList() : null })
                .Where(z => z.T.Length > 0).ToList();
            secs.Add(new ProcSectionDoc { Id = Uid(s.Id, "s"), Ch = ch, Key = key, No = Clean(s.No, 24), Title = Clean(s.Title, 200), Init = Ls(s.Init, 1000), Fin = Ls(s.Fin, 1000),
                InitLabel = SteadyLabel(s.InitLabel), FinLabel = SteadyLabel(s.FinLabel), Notes = sn.Count > 0 ? sn : null });
            var n = 0;
            foreach (var x in s.Steps ?? Array.Empty<EdStepB>())
            {
                if (x == null) return Fail("The draft couldn't be read.");
                var r = $"{key}.{++n}"; var sid = Uid(x.Id, "e"); old.TryGetValue(sid, out var was);
                var orig = was == null ? "" : was.Flag.Length > 0 ? was.Flag : was.Checked; // the step's import flag, checked or not
                var roles = StepRoles.Where(z => (x.Roles ?? Array.Empty<string>()).Contains(z)).ToList(); if (roles.Count == 0) roles.Add("field");
                ProcReadingDoc? rd = null;
                if (x.Reading is { } nr)
                {
                    double? lo = nr.Min is { } a && double.IsFinite(a) ? a : null, hi = nr.Max is { } b && double.IsFinite(b) ? b : null;
                    if (lo > hi) return Fail($"Step {(Clean(x.No, 24) is { Length: > 0 } own ? own : r)}: the lowest limit is above the highest.");
                    rd = new ProcReadingDoc { Label = Clean(nr.Label, 80), Unit = Clean(nr.Unit, 20), Min = lo ?? 0, Max = hi ?? 0, NoMin = lo == null, NoMax = hi == null };
                }
                // a note keeps its id (a new one gets one); a note marked deleted in a review copy is never saved
                var notes = (x.Notes ?? Array.Empty<EdNoteB>()).Where(z => z != null && z.RvDel != true).Take(MaxNotes)
                    .Select(z => new ProcNoteDoc { K = NoteKinds.Contains(z.K) ? z.K! : "note", T = Clean(z.T, MaxText), Span = Math.Clamp(z.Span ?? 0, 0, 5) is var sp && sp > 1 ? sp : 0, Id = Uid(z.Id, "n") }).ToList();
                List<List<string>>? table = null;
                if (x.Table is { Length: > 0 } t)
                {
                    var w = Math.Min(MaxCols, t.Max(row => row?.Length ?? 0)); if (w == 0) w = 1;
                    table = t.Take(MaxRows).Select(row => Enumerable.Range(0, w).Select(j => Clean(row != null && j < row.Length ? row[j] : "", 1000)).ToList()).ToList();
                }
                var st = new ProcStepDoc
                {
                    Id = sid, Ref = r, Section = key, Text = Clean(x.Text, MaxText), Roles = roles, Role = roles[0],
                    Other = roles.Contains("super") ? Clean(x.Other, 60) : "", Info = Clean(x.Info, MaxText), Notes = notes,
                    // the run view still shows Caution: the warnings and cautions, one per line
                    Caution = string.Join("\n", notes.Where(z => z.K != "note" && z.T.Length > 0).Select(z => z.T)),
                    Reading = rd, Photo = x.Photo == true, Note = x.Comment == true, HoldPoint = x.HoldPoint == true,
                    Verify = was?.Verify ?? false, Pid = was?.Pid ?? false, Table = table,
                    // an import flag can be cleared (Mark as Checked, brief 9.3) and put back (Undo), but never added or changed from the editor
                    Flag = import ? Clean(x.Flag, 300) : orig.Length > 0 && !string.IsNullOrEmpty(x.Flag) ? orig : "",
                    Checked = !import && orig.Length > 0 && string.IsNullOrEmpty(x.Flag) ? orig : "",
                    Pics = (x.Pics ?? Array.Empty<EdPicB>()).Where(z => z != null).Select(z => (F: FileOf(z.File?.Id), Cap: Clean(z.Cap, 500))).Where(z => z.F != null).Take(MaxPics)
                        .Select(z => new ProcPicDoc { File = z.F!, Cap = z.Cap }).ToList(),
                    Files = (x.Files ?? Array.Empty<EdFileB>()).Select(z => FileOf(z?.Id)).Where(z => z != null).Take(MaxStepFiles).Select(z => z!).ToList(),
                    Links = (x.Links ?? Array.Empty<string>()).Select(z => Clean(z, 2000)).Where(z => z.Length == 0 || !SchemeRe.IsMatch(z) || z.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || z.StartsWith("https://", StringComparison.OrdinalIgnoreCase)).Take(MaxLinks).ToList(),
                    // the saved step it came from: kept with its name; a new link is named from the library when the editor saves
                    Saved = IdRe.IsMatch(Clean(x.Saved, 60)) ? Clean(x.Saved, 60) : "",
                    No = Clean(x.No, 24), Head = Clean(x.Head, 1000), Lineup = Lineup(x.Lineup),
                };
                st.SavedName = was != null && st.Saved.Length > 0 && was.Saved == st.Saved ? was.SavedName : "";
                steps.Add(st); refOf[sid] = r; starts.Add((st, Clean(x.Starts, 60)));
            }
        }
        // a note covering other sections names sections of this document only (and only later ones)
        var secIds = secs.Select(z => z.Id).ToList();
        foreach (var (z, i) in secs.Select((z, i) => (z, i))) foreach (var n in z.Notes ?? new())
            if (n.Covers != null) { n.Covers = n.Covers.Where(c => secIds.IndexOf(c) >= i).ToList(); if (n.Covers.Count < 2) n.Covers = null; }
        foreach (var (st, w) in starts) { st.Free = w == "none"; st.After = w is not ("" or "prev" or "none") && w != st.Id && refOf.TryGetValue(w, out var ar) ? ar : ""; }

        var oo = p.Overview ?? new ProcOverviewDoc(); var ob = d.Overview;
        var haz = oo.Hazards.GroupBy(HazLine).ToDictionary(g => g.Key, g => g.First());
        var refs = oo.References.GroupBy(RefLine).ToDictionary(g => g.Key, g => g.First());
        var ov = ob == null ? oo : new ProcOverviewDoc
        {
            Summary = Clean(ob.Summary, MaxText),
            Purpose = Regex.Split((ob.Purpose ?? "").Replace("\r", ""), @"\n\s*\n").Select(x => Clean(x, 4000)).Where(x => x.Length > 0).Take(50).ToList(),
            Prerequisites = Ls(ob.Prereq, 1000), Start = Clean(ob.Start, MaxText), End = Clean(ob.End, MaxText), Ppe = ob.Ppe == null ? oo.Ppe : Clean(ob.Ppe, 2000),
            Hazards = Ls(ob.Haz, 2000).Select(h => haz.TryGetValue(h, out var e) ? e : new ProcHazardDoc { Text = h }).ToList(),
            References = Ls(ob.Refs, 500).Select(h => refs.TryGetValue(h, out var e) ? e : new ProcReferenceDoc { Text = h }).ToList(),
            Parts = oo.Parts, Apps = oo.Apps, CrewRoles = oo.CrewRoles,
        };
        // the imported front parts and appendices: null keeps what is stored (the editor shows them read-only)
        if (ob?.Parts != null)
            ov.Parts = ob.Parts.Where(x => x != null).Take(MaxParts).Select(x => new ProcPartDoc { N = Clean(x.N, 6), Title = Clean(x.Title, 200),
                Kind = PartKinds.Contains(x.Kind) ? x.Kind! : "other", Blocks = Blocks(x.Blocks, FileOf) }).ToList() is { Count: > 0 } pl ? pl : null;
        if (d.Apps != null)
        {
            var al = d.Apps.Where(x => x != null).Take(MaxApps).Select(x => new ProcAppDoc { Id = Uid(x.Id, "app"), Key = Clean(x.Key, 4).ToUpperInvariant() is var k && AppKeyRe.IsMatch(k) ? k : "",
                Title = Clean(x.Title, 200), Kind = AppKinds.Contains(x.Kind) ? x.Kind! : "text", Blocks = Blocks(x.Blocks, FileOf) }).ToList();
            if (ob == null) ov = new ProcOverviewDoc { Summary = oo.Summary, Purpose = oo.Purpose, Prerequisites = oo.Prerequisites, Start = oo.Start, End = oo.End, Hazards = oo.Hazards, Ppe = oo.Ppe, References = oo.References, Parts = oo.Parts, CrewRoles = oo.CrewRoles };
            ov.Apps = al.Count > 0 ? al : null;
        }
        // extra crew roles (30 Dec): null keeps what is stored
        if (d.CrewRoles != null)
        {
            if (ReferenceEquals(ov, oo)) ov = new ProcOverviewDoc { Summary = oo.Summary, Purpose = oo.Purpose, Prerequisites = oo.Prerequisites, Start = oo.Start, End = oo.End, Hazards = oo.Hazards, Ppe = oo.Ppe, References = oo.References, Parts = oo.Parts, Apps = oo.Apps };
            ov.CrewRoles = CrewRolesOf(d.CrewRoles);
        }
        return (null, secs, steps, ov);
    }

    /// <summary>A procedure's extra crew roles as stored: trimmed, at most 40 characters and 12 roles, no repeats, none of the three
    /// roles that have steps (Shift Lead, Panel, Field, whatever the workspace calls them); null when there are none.</summary>
    internal static List<string>? CrewRolesOf(IEnumerable<string?>? names)
    {
        var core = new[] { "shift lead", "supervisor", "panel", "panel operator", "field", "field operator", "lead" };
        var l = (names ?? Enumerable.Empty<string?>()).Select(x => Clean(x, 40)).Where(x => x.Length > 0 && !core.Contains(x.ToLowerInvariant()))
            .GroupBy(x => x.ToLowerInvariant()).Select(g => g.First()).Take(12).ToList();
        return l.Count > 0 ? l : null;
    }

    private static async Task<IResult> SendAsync(string ws, string id, SendBody req, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
        var p = await ProcAsync(db, c, id); if (p == null) return Gone();
        var cid = Clean(req.Cid, 100);
        if (cid.Length > 0 && p.SendCid == cid && p.Status is "in_review" or "awaiting_approval") return Results.Ok(new { status = p.Status }); // the same request twice
        if (p.Status != "draft") return Conflict("It has already been sent for review.");
        if (!CanEdit(c, p)) return No($"Only {p.Author?.Name ?? "its author"} can send this draft for review.");
        if (p.Route == "approved") return Conflict("An approved document is published after its checks, not sent for review.");
        if (req.Version != p.Version) return Conflict("The draft changed since you previewed it. Preview it again, then send it.");
        if (p.Steps.Count == 0) return Bad("Add at least one step before you send it.");
        // a step still flagged from the import is a reminder in the send dialog, never a block (brief section 5, gap 6)
        if (p.Steps.FirstOrDefault(s => s.Text.Trim().Length == 0) is { } empty) return Bad($"Step {(empty.No.Length > 0 ? empty.No : empty.Ref)} has no wording yet.");
        if (p.Sections.FirstOrDefault(s => !p.Steps.Any(x => x.Section == s.Key)) is { } bare) return Bad($"Section {bare.Key} has no steps.");
        // empty Overview headings are recommended, shown as a reminder in the send dialog; they never stop sending (brief section 5, gap 5)
        // reviewers, approvers and times are chosen in the Send for Review window (brief 9.4t); without them, those already on the draft
        var rv = p.Reviewers; var ap = p.Approvers;
        // a minor revision (typo-only) may go straight to approval, on the company's lighter route; never without approval
        var minor = p.RevOf.Length > 0 && (req.Minor ?? p.Minor);
        if (req.Reviewers != null || req.Approvers != null)
        {
            var (perr, r2, a2) = CheckPeople(await MembersAsync(db, ws), minor ? Array.Empty<string>() : req.Reviewers, req.Approvers, p.Author?.Email ?? "", need: !minor);
            if (perr != null) return Bad(perr);
            rv = r2; ap = a2;
        }
        if (minor)
        {
            var needAp = MinorApproversOf(await RulesOfAsync(db, ws));
            if (ap.Count < needAp) return Bad(needAp == 1 ? "Add an approver." : $"A minor revision needs {needAp} approvers.");
            if (req.Version != p.Version) return Conflict("The draft changed since you previewed it. Preview it again, then send it.");
            var at = DateTime.UtcNow; var adays = Math.Clamp(req.ApproveDays ?? p.ApproveDays, 1, 60);
            var mres = await db.Procedures.UpdateOneAsync(SameDraft(p.Id, p.Version), Builders<Procedure>.Update
                .Set(x => x.Status, "awaiting_approval").Set(x => x.StatusAt, at).Set(x => x.Minor, true).Set(x => x.SendCid, cid)
                .Set(x => x.Seen, "").Set(x => x.Shadow, "").Set(x => x.OwnerEdits, new List<ProcOwnerEditDoc>())
                .Set(x => x.Approvers, ap).Set(x => x.Approver, ap[0]).Set(x => x.Approvals, new()).Set(x => x.ApproveDays, adays)
                .Set(x => x.ApproveDue, AddWorkDays(at, adays)).Set(x => x.ReviewNote, Clean(req.Note, 2000)).Set(x => x.OpenItems, 0)
                .Set(x => x.Version, p.Version + 1));
            if (mres.MatchedCount == 0) return Conflict("The draft changed since you previewed it. Preview it again, then send it.");
            await LogAsync(db, c, p, "", "to_approval", cid: cid, detail: "Minor revision: " + string.Join(", ", ap.Select(a => a.Name)));
            await access.AuditAsync(http.User, ws, "proc.send", $"{p.Id}: {p.Title} (minor revision, for approval)");
            p.Status = "awaiting_approval"; p.Approvers = ap; p.Approver = ap[0]; p.ApproveDue = AddWorkDays(at, adays);
            await NotifyAsync(db, access, p, "to_approval", c.Me, stage: "approve", extra: DueOf(p.ApproveDue, at));
            return Results.Ok(new { status = "awaiting_approval" });
        }
        if (rv.Count == 0 || ap.Count == 0) return Bad("Add at least one reviewer and one approver.");
        var rd = Math.Clamp(req.ReviewDays ?? p.ReviewDays, 1, 60); var ad = Math.Clamp(req.ApproveDays ?? p.ApproveDays, 1, 60);
        var seen = SeenNow(p);
        var now = DateTime.UtcNow;
        var res = await db.Procedures.UpdateOneAsync(SameDraft(p.Id, p.Version), Builders<Procedure>.Update
            .Set(x => x.Status, "in_review").Set(x => x.StatusAt, now).Set(x => x.Reviewer, rv[0]).Set(x => x.SendCid, cid)
            .Set(x => x.Seen, seen.Seen).Set(x => x.Shadow, seen.Shadow).Set(x => x.OwnerEdits, new List<ProcOwnerEditDoc>())
            .Set(x => x.Reviewers, rv).Set(x => x.Approvers, ap).Set(x => x.ReviewDays, rd).Set(x => x.ApproveDays, ad).Set(x => x.ReviewNote, Clean(req.Note, 2000))
            .Set(x => x.ReviewDue, AddWorkDays(now, rd)).Set(x => x.RevDone, new List<string>()).Set(x => x.OpenItems, 0)
            .Set(x => x.Agrees, p.Agrees.Where(a => a.Sug.Length > 0).ToList()) // agreements on last round's unfinished changes go
            .Set(x => x.Version, p.Version + 1));
        if (res.MatchedCount == 0) return Conflict("The draft changed since you previewed it. Preview it again, then send it.");
        await LogAsync(db, c, p, "", "send", cid: cid, detail: string.Join(", ", rv.Select(r => r.Name)));
        await access.AuditAsync(http.User, ws, "proc.send", $"{p.Id}: {p.Title}");
        p.Status = "in_review"; p.Reviewers = rv; p.Approvers = ap; p.ReviewDue = AddWorkDays(now, rd); p.RevDone = new();
        await NotifyAsync(db, access, p, "review_asked", c.Me, stage: "review", extra: DueOf(p.ReviewDue, now));
        return Results.Ok(new { status = "in_review" });
    }
}
