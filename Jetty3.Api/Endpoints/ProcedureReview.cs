using System.Globalization;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Review and resolve (build step k; suggesting mode, brief 9.4y–9.4af, in ProcedureTrack.cs). While a procedure is
/// in review its named reviewers only suggest: nothing they do changes the document. They edit a private copy; finishing
/// turns its differences into suggestions, kept on the procedure with the comment threads. The author accepts (the change
/// is applied to the document, which is numbered again) or rejects each one (one or many at once, no reason needed) and
/// can undo either; comments are resolved by the author or their writer. When every reviewer has finished it moves to
/// Resolving comments; with nothing left open the author sends it for approval.
/// GET /{id}/review gives the page; POST /{id}/review does one action and answers with the page as it now is.
/// Every change checks the version it read, so two people acting at once never lose each other's work.</summary>
public static partial class ProcedureEndpoints
{
    public record ReviewBody(string? Act, string? Cid, string? Id, string? Step, string? Type, string? Text, string? Why,
        double? Min, double? Max, bool? Hp, string[]? Roles, string? Other, EdNoteB? Note, EdPicB? Pic, string? Kind = null, string[]? Ids = null, TrackItemB[]? Items = null, bool? On = null, string[]? Approvers = null);

    private static readonly string[] SugTypes = { "text", "limit", "hp", "roles", "add", "del", "note", "pic" };
    private const int MaxSugs = 600, MaxThreads = 600, MaxReplies = 100, MaxAgrees = 3000;
    /// <summary>the key the editor gives this change (what an Agree on it before its reviewer finished points at)</summary>
    private static string SugKey(ProcSugDoc g) => g.Type switch { "add" => $"{g.NewId}:add", "del" or "move" or "text" => $"{g.Step}:{g.Type}", _ => $"{g.Step}:{g.Field}" };

    private static bool InReview(Procedure p) => p.Status is "in_review" or "resolving";
    private static bool IsReviewer(Ctx c, Procedure p) => p.Reviewers.Any(r => Same(r.Email, c.Email));
    private static bool RevDoneBy(Procedure p, string email) => p.RevDone.Any(e => Same(e, email));
    /// <summary>the author (or someone who owns procedures) answers the review</summary>
    private static bool CanResolve(Ctx c, Procedure p) => InReview(p) && c.Can("write") && (IsMe(c, p.Author) || c.Can("own"));
    private static bool CanSuggest(Ctx c, Procedure p) => p.Status == "in_review" && IsReviewer(c, p) && !RevDoneBy(p, c.Email);
    /// <summary>everyone taking part (author, reviewers, approvers, owners) can comment and reply while it is in review</summary>
    private static bool CanComment(Ctx c, Procedure p) => InReview(p) && (IsMe(c, p.Author) || IsReviewer(c, p) || p.Approvers.Any(a => Same(a.Email, c.Email)) || c.Can("own"));
    private static int OpenOf(Procedure p) => p.Sugs.Count(g => g.St == "open") + p.Threads.Count(t => t.St == "open");

    /// <summary>n working days (Monday to Friday) after t</summary>
    private static DateTime AddWorkDays(DateTime t, int n)
    {
        var d = t;
        while (n > 0) { d = d.AddDays(1); if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) n--; }
        return d;
    }

    private static void MapReview(RouteGroupBuilder g)
    {
        g.MapGet("/{id}/review", async (string ws, string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(ReviewJson(c, p, await CopiesAsync(db, p)));
        });
        g.MapPost("/{id}/review", (string ws, string id, ReviewBody req, MongoStore db, AccessService access, HttpContext http) => ReviewActAsync(ws, id, req, db, access, http));
    }

    private static object SugJson(ProcSugDoc g) => new
    {
        id = g.Id, type = g.Type, step = g.Step, sec = g.Sec, @ref = g.Ref, by = Person(g.By), at = Utc(g.At), st = g.St,
        why = g.Why.Length > 0 ? g.Why : null, doneBy = g.DoneBy == null ? null : Person(g.DoneBy), doneAt = g.DoneAt == null ? null : Utc(g.DoneAt),
        from = g.From, to = g.To, fromMin = g.FromMin, fromMax = g.FromMax, min = g.Min, max = g.Max, hp = g.Hp,
        roles = g.Roles, fromRoles = g.FromRoles, other = g.Other.Length > 0 ? g.Other : null, newId = g.NewId.Length > 0 ? g.NewId : null,
        note = g.Note == null ? null : new { k = g.Note.K, t = g.Note.T, span = g.Note.Span },
        pic = g.Pic == null ? null : new { file = FileJson(g.Pic.File), cap = g.Pic.Cap },
        kind = g.Kind.Length > 0 ? g.Kind : "step", field = g.Field.Length > 0 ? g.Field : null, value = JsonOf(g.Value), prev = g.Type == "add" ? null : JsonOf(g.Prev),
        label = g.Label.Length > 0 ? g.Label : null, after = g.Type is "add" or "move" ? g.After : null,
        reps = g.Reps.Select(r => new { by = Person(r.By), at = Utc(r.At), text = r.Text }),
    };

    private static object ReviewJson(Ctx c, Procedure p, List<ProcReviewCopy> copies, int skipped = 0) => new
    {
        copies = copies.Select(CopyJson), skipped,
        me = Me(c), now = Utc(DateTime.UtcNow), v = p.Version,
        can = new { suggest = CanSuggest(c, p), resolve = CanResolve(c, p), comment = CanComment(c, p), finish = CanSuggest(c, p), approve = CanApprove(c, p), sendBack = CanSendBack(c, p) },
        proc = new
        {
            id = p.Id, code = p.Code, title = p.Title, type = p.Type, rev = p.Rev, status = p.Status, route = p.Route,
            statusAt = p.StatusAt == null ? null : Utc(p.StatusAt), reviewDue = p.ReviewDue == null ? null : Utc(p.ReviewDue), reviewDays = p.ReviewDays, reviewNote = p.ReviewNote.Length > 0 ? p.ReviewNote : null,
            author = p.Author == null ? null : Person(p.Author),
            reviewers = p.Reviewers.Select(r => new { name = r.Name, email = r.Email, done = RevDoneBy(p, r.Email) }),
            approvers = p.Approvers.Select(Person),
            approvals = p.Approvals.Select(a => new { name = a.Name, email = a.Email, at = Utc(a.At), comment = a.Comment.Length > 0 ? a.Comment : null }),
            approveDue = p.ApproveDue == null ? null : Utc(p.ApproveDue), approvedOn = p.ApprovedOn.Length > 0 ? p.ApprovedOn : null,
        },
        doc = DocJson(p),
        // what reviewers saw, the same with the accepted changes applied, and the owner's recorded edits (9.4ay): for the owner
        // resolving (their own edits) and approvers (what changed in review)
        seen = c.Docs && p.Status is "resolving" or "awaiting_approval" && p.Seen.Length > 0 ? JsonOf(p.Seen) : null,
        @base = c.Docs && p.Status is "resolving" or "awaiting_approval" && p.Shadow.Length > 0 ? JsonOf(p.Shadow) : null,
        ownerEdits = c.Docs && p.Status is "resolving" or "awaiting_approval" ? p.OwnerEdits.Select(e => new { kind = e.Kind, on = e.On, @ref = e.Ref, field = e.Field, by = Person(e.By), at = Utc(e.At) }) : null,
        sugs = p.Sugs.Where(x => x.St != "withdrawn").Select(SugJson),
        agrees = p.Agrees.Select(a => new { sug = a.Sug.Length > 0 ? a.Sug : null, of = a.Of.Length > 0 ? a.Of : null, key = a.Key.Length > 0 ? a.Key : null, by = Person(a.By), at = Utc(a.At) }),
        threads = p.Threads.Select(t => new
        {
            id = t.Id, step = t.Step.Length > 0 ? t.Step : null, kind = t.Kind.Length > 0 ? t.Kind : t.Step.Length > 0 ? "step" : null, @ref = t.Ref, by = Person(t.By), at = Utc(t.At), text = t.Text, st = t.St,
            doneBy = t.DoneBy == null ? null : Person(t.DoneBy), doneAt = t.DoneAt == null ? null : Utc(t.DoneAt),
            reps = t.Reps.Select(r => new { by = Person(r.By), at = Utc(r.At), text = r.Text }),
        }),
    };

    /// <summary>a suggestion applied to the document the editor's way; null with a message when it can't be</summary>
    private static (EdDocB? Doc, string? Err) ApplySug(EdDocB d, ProcSugDoc g)
    {
        var secs = (d.Sections ?? Array.Empty<EdSectionB>()).Select(s => (S: s, L: (s.Steps ?? Array.Empty<EdStepB>()).ToList())).ToList();
        (int S, int I) Find(string id) { for (var i = 0; i < secs.Count; i++) { var k = secs[i].L.FindIndex(x => x.Id == id); if (k >= 0) return (i, k); } return (-1, -1); }
        var (si, ix) = Find(g.Step);
        if (g.Type == "add")
        {
            var ns = new EdStepB(g.NewId, g.To, (g.Roles ?? new() { "field" }).ToArray(), g.Other, null, Array.Empty<EdNoteB>(), null, false, false, false, false, "prev",
                null, Array.Empty<EdPicB>(), Array.Empty<EdFileB>(), Array.Empty<string>(), null, false);
            if (si >= 0) secs[si].L.Insert(ix + 1, ns);
            else if (secs.FindIndex(s => s.S.Id == g.Sec) is var k && k >= 0) secs[k].L.Add(ns);
            else return (null, "The step it was to follow has been deleted, and so has its section.");
        }
        else
        {
            if (si < 0) return (null, "That step has been deleted.");
            var x = secs[si].L[ix];
            switch (g.Type)
            {
                case "text": x = x with { Text = g.To, Saved = x.Text == g.To ? x.Saved : null }; break; // new wording: a step of its own, no longer the saved step
                case "limit":
                    if (x.Reading == null) return (null, "That step no longer records a value.");
                    if (g.Min > g.Max) return (null, "The lowest limit is above the highest.");
                    x = x with { Reading = x.Reading with { Min = g.Min, Max = g.Max } }; break;
                case "hp": x = x with { HoldPoint = g.Hp == true }; break;
                case "roles": x = x with { Roles = (g.Roles ?? new()).ToArray(), Other = g.Other }; break;
                case "note": x = x with { Notes = (x.Notes ?? Array.Empty<EdNoteB>()).Append(new EdNoteB(g.Note!.K, g.Note.T, g.Note.Span, g.Note.Id)).ToArray() }; break;
                case "pic": x = x with { Pics = (x.Pics ?? Array.Empty<EdPicB>()).Append(new EdPicB(new EdFileB(g.Pic!.File.Id, g.Pic.File.Name, g.Pic.File.Type, g.Pic.File.Size), g.Pic.Cap)).ToArray() }; break;
                case "del":
                    if (secs[si].L.Count == 1) return (null, $"Deleting it would leave section {secs[si].S.Title} with no steps. Reject it, or ask for the section to be removed in a new revision.");
                    secs[si].L.RemoveAt(ix); x = null!; break;
            }
            if (x != null) secs[si].L[ix] = x;
        }
        return (d with { Sections = secs.Select(s => s.S with { Steps = s.L.ToArray() }).ToArray() }, null);
    }

    private static async Task<IResult> ReviewActAsync(string ws, string id, ReviewBody req, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
        var act = Clean(req.Act, 20); var cid = Clean(req.Cid, 100);
        if (act is "approve" or "send_back") return await ApproveActAsync(c, ws, id, req, db, access, http);
        var me = new ProcPersonDoc { Name = c.Name, Email = c.Email };
        // a picture must be one the caller uploaded (name and size from storage, never the client)
        DryFile? pic = null;
        if (act == "suggest" && req.Type == "pic")
        {
            var fid = Clean(req.Pic?.File?.Id, 60);
            pic = fid.Length == 0 ? null : await db.Files.Find(x => x.Id == fid && x.UploadedBy == c.Email)
                .Project(x => new DryFile { Id = x.Id, Name = x.FileName, Type = x.ContentType, Size = x.Size }).FirstOrDefaultAsync();
            if (pic == null) return Bad("Add the picture first.");
        }
        // Send for Approval can confirm or change the approvers (9.4ao, screen 72i): checked like at Send for Review
        var members = act == "to_approval" && req.Approvers != null ? await MembersAsync(db, ws) : null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            var now = DateTime.UtcNow; string? log = null, logRef = "", logDetail = "";
            var after = new List<Func<Task>>(); // notices to make once it is saved (9.4aw)
            // every acceptance and rejection on its own line in the audit trail (9.4ar), automatic ones included
            var decided = new List<(string Act, ProcSugDoc G)>();
            var docChanged = false; List<ProcSectionDoc>? secs = null; List<ProcStepDoc>? steps = null; ProcOverviewDoc? ov = null;
            var skipped = 0; var dropCopy = false;
            if (!InReview(p)) return Conflict(p.Status == "awaiting_approval" ? "It has been sent for approval." : "It isn't in review.");
            var refOf = p.Steps.GroupBy(StepId).ToDictionary(gg => gg.Key, gg => (gg.First().Ref, gg.First().Section));
            var secIdOf = p.Sections.ToDictionary(s => s.Key, SecId);
            async Task<IResult> Page() => Results.Ok(ReviewJson(c, p, await CopiesAsync(db, p)));
            // the document after some suggestions are applied (or undone), checked and numbered the editor's way
            (string? Err, bool Ok) Rebuild(EdDocB d2, Dictionary<string, DryFile> had)
            {
                var (berr, s2, st2, o2) = Build(p, d2, had); if (berr != null) return (berr, false);
                secs = s2; steps = st2; ov = o2; docChanged = true; p.Sections = s2; p.Steps = st2; p.Overview = o2; return (null, true);
            }
            Dictionary<string, DryFile> HadWith(IEnumerable<ProcSugDoc> gs) { var h = FilesOf(p); foreach (var g in gs) { foreach (var f in g.Files) h[f.Id] = f; if (g.Pic != null) h[g.Pic.File.Id] = g.Pic.File; } return h; }

            switch (act)
            {
                case "suggest":
                {
                    if (!CanSuggest(c, p)) return No(RevDoneBy(p, c.Email) ? "You've finished your review." : "Only its reviewers can suggest changes.");
                    if (cid.Length > 0 && p.Sugs.Any(x => x.Cid == cid && Same(x.By.Email, c.Email))) return await Page();
                    if (p.Sugs.Count >= MaxSugs) return Bad("There are too many suggestions on this procedure.");
                    var type = Clean(req.Type, 10); if (!SugTypes.Contains(type)) return Bad("That isn't a change that can be suggested.");
                    var stepId = Clean(req.Step, 60);
                    if (!refOf.TryGetValue(stepId, out var at)) return Bad("That step isn't in the procedure any more.");
                    var st = p.Steps.First(x => StepId(x) == stepId);
                    var g = new ProcSugDoc { Id = "g" + Guid.NewGuid().ToString("N")[..12], Cid = cid, Type = type, Step = stepId, Sec = secIdOf.GetValueOrDefault(at.Section, ""), Ref = at.Ref, By = me, At = now };
                    List<string> RolesOf(string[]? rs) => StepRoles.Where(z => (rs ?? Array.Empty<string>()).Contains(z)).ToList();
                    switch (type)
                    {
                        case "text":
                            g.From = st.Text; g.To = Clean(req.Text, MaxText);
                            if (g.To.Length == 0) return Bad("Write the new wording.");
                            if (g.To == st.Text) return Bad("The wording is the same.");
                            break;
                        case "limit":
                            if (st.Reading == null) return Bad("This step doesn't record a value.");
                            g.FromMin = st.Reading.NoMin ? null : st.Reading.Min; g.FromMax = st.Reading.NoMax ? null : st.Reading.Max;
                            g.Min = req.Min is { } lo && double.IsFinite(lo) ? lo : null; g.Max = req.Max is { } hi && double.IsFinite(hi) ? hi : null;
                            if (g.Min > g.Max) return Bad("The lowest limit is above the highest.");
                            if (g.Min == g.FromMin && g.Max == g.FromMax) return Bad("The limits are the same.");
                            break;
                        case "hp": g.Hp = !st.HoldPoint; break;
                        case "roles":
                            g.FromRoles = st.Roles is { Count: > 0 } fr ? fr.ToList() : new() { st.Role }; g.Roles = RolesOf(req.Roles);
                            if (g.Roles.Count == 0) return Bad("A step needs at least one action party.");
                            g.Other = g.Roles.Contains("super") ? Clean(req.Other, 60) : "";
                            if (g.Roles.SequenceEqual(g.FromRoles) && g.Other == st.Other) return Bad("The action parties are the same.");
                            break;
                        case "add":
                            g.To = Clean(req.Text, MaxText); if (g.To.Length == 0) return Bad("Write what the new step says.");
                            g.Roles = RolesOf(req.Roles); if (g.Roles.Count == 0) g.Roles.Add("field");
                            g.Other = g.Roles.Contains("super") ? Clean(req.Other, 60) : "";
                            g.NewId = "e" + Guid.NewGuid().ToString("N")[..10];
                            break;
                        case "del":
                            if (p.Sugs.Any(x => x.Type == "del" && x.Step == stepId && x.St == "open")) return Bad("Deleting this step has already been suggested.");
                            break;
                        case "note":
                            var t = Clean(req.Note?.T, MaxText); if (t.Length == 0) return Bad("Write the note.");
                            g.Note = new ProcNoteDoc { K = NoteKinds.Contains(req.Note?.K) ? req.Note!.K! : "note", T = t, Span = Math.Clamp(req.Note?.Span ?? 0, 0, 5) is var sp && sp > 1 ? sp : 0 };
                            break;
                        case "pic": g.Pic = new ProcPicDoc { File = pic!, Cap = Clean(req.Pic?.Cap, 500) }; break;
                    }
                    p.Sugs.Add(g); log = "suggest"; logRef = at.Ref; logDetail = type;
                    break;
                }
                case "withdraw":
                {
                    var g = p.Sugs.FirstOrDefault(x => x.Id == req.Id); if (g == null) return Gone("That suggestion isn't here any more.");
                    if (!Same(g.By.Email, c.Email)) return No("Only the reviewer who made a suggestion can withdraw it.");
                    if (g.St != "open") return Conflict(g.St == "withdrawn" ? "It has already been withdrawn." : $"{p.Author?.Name ?? "The author"} has already answered it.");
                    if (p.Status != "in_review") return Conflict("The review has closed.");
                    g.St = "withdrawn"; g.DoneAt = now; g.DoneBy = me; log = "withdraw"; logRef = g.Ref;
                    break;
                }
                case "accept":
                case "reject":
                {
                    if (!CanResolve(c, p)) return No($"Only {p.Author?.Name ?? "its author"} can accept or reject suggestions.");
                    // one change at a time (9.4ar): no bulk accept or reject
                    if (req.Ids is { Length: > 1 }) return Bad("Accept or reject one change at a time.");
                    var many = false;
                    if (req.Ids is { Length: 1 } one1 && string.IsNullOrEmpty(req.Id)) req = req with { Id = one1[0] };
                    var wanted = many ? req.Ids!.Select(x => Clean(x, 40)).Distinct().Take(MaxSugs).ToList() : new List<string> { Clean(req.Id, 40) };
                    var gs = wanted.Select(w => p.Sugs.FirstOrDefault(x => x.Id == w)).ToList();
                    if (!many)
                    {
                        var g1 = gs[0]; if (g1 == null) return Gone("That suggestion isn't here any more.");
                        if (g1.St != "open") return g1.St == (act == "accept" ? "accepted" : "rejected") ? await Page() : Conflict(g1.St == "withdrawn" ? "The reviewer withdrew it." : "It has already been answered.");
                    }
                    var todo = gs.Where(g => g is { St: "open" }).Select(g => g!).ToList();
                    if (todo.Count == 0) return await Page();
                    if (act == "reject")
                        foreach (var g in todo) { g.St = "rejected"; g.Why = Clean(req.Why, MaxReason); g.DoneAt = now; g.DoneBy = me; decided.Add(("reject", g)); }
                    else
                    {
                        var had = HadWith(todo); var cur = ToEd(p); var done = new List<ProcSugDoc>();
                        foreach (var g in todo)
                        {
                            if (g.St != "open") continue; // replaced by one accepted just before it
                            var track = g.Type is "text" or "add" or "del" or "move" or "patch" && (g.Type != "add" || g.Value.Length > 0);
                            var notes = track && g.Type == "patch" && g.Field == "notes" && g.Kind is "step" or "";
                            // the value it was suggested against: if that has changed since, it isn't applied (agreed rule 4)
                            var was = g.Prev;
                            if (track && g.Type is "text" or "patch" or "move" && !notes && was.Length > 0 && FieldJson(cur, g) != was)
                            {
                                var what = g.Kind == "ov" ? "The overview" : g.Kind == "sec" ? "This section" : "This step";
                                if (!many) return Conflict($"{what} has changed since {g.By.Name} suggested this. Reject it, or make the change yourself.");
                                skipped++; continue;
                            }
                            if (g.Type is "add" or "del" or "move" or "text" or "patch") g.Prev = FieldJson(cur, g);
                            var (d2, err) = notes ? SetField(cur, "step", g.Step, "notes", MergeNotes(g.Step, was, g.Value, g.Prev)) : track ? ApplyTrack(cur, g) : ApplySug(cur, g);
                            if (d2 == null) g.Prev = was;
                            if (d2 == null) { if (!many) return Conflict(err!); skipped++; continue; }
                            var (berr, ok) = Rebuild(d2, had);
                            if (!ok) { g.Prev = was; if (!many) return Bad(berr!); skipped++; continue; }
                            cur = ToEd(p);
                            g.Applied = FieldJson(cur, g); g.St = "accepted"; g.DoneAt = now; g.DoneBy = me; done.Add(g); decided.Add(("accept", g));
                            ShadowAccept(p, g, notes, track, was); // what the owner's own edits are measured against (9.4ay)
                            // a deleted step takes its open suggestions with it
                            if (g.Type == "del")
                                foreach (var x in p.Sugs.Where(x => x.St == "open" && x.Step == g.Step && x.Type != "add" && x.Id != g.Id)) { x.St = "rejected"; x.Why = "The step was deleted."; x.DoneAt = now; x.DoneBy = me; decided.Add(("reject", x)); }
                            // clashing changes close quietly (shown under All with the reason)
                            foreach (var x in p.Sugs.Where(x => x.St == "open" && Clashes(g, x))) { x.St = "rejected"; x.Why = $"Replaced by {g.By.Name}'s suggestion."; x.DoneAt = now; x.DoneBy = me; decided.Add(("reject", x)); }
                        }
                        if (done.Count == 0) return Conflict("None of them could be applied: the steps they change have changed or gone.");
                        todo = done;
                    }
                    log = act; logRef = todo.Count == 1 ? todo[0].Ref : ""; logDetail = todo.Count == 1 ? todo[0].Type : $"{todo.Count} suggestions";
                    break;
                }
                case "reopen":
                {
                    // undo: a suggestion back to open (an accepted one is taken out of the document first), or a resolved comment reopened
                    if (Clean(req.Id, 40) is var rid && p.Threads.FirstOrDefault(x => x.Id == rid) is { } t)
                    {
                        if (!(CanResolve(c, p) || (Same(t.By.Email, c.Email) && CanComment(c, p)))) return No("Only the author or the comment's writer can reopen it.");
                        if (t.St == "open") return await Page();
                        t.St = "open"; t.DoneAt = null; t.DoneBy = null; log = "reopen"; logRef = t.Ref;
                        break;
                    }
                    var g = p.Sugs.FirstOrDefault(x => x.Id == rid); if (g == null) return Gone("That suggestion isn't here any more.");
                    if (!CanResolve(c, p)) return No($"Only {p.Author?.Name ?? "its author"} can undo an answer.");
                    if (g.St == "open") return await Page();
                    if (g.St is not ("accepted" or "rejected")) return Conflict("The reviewer withdrew it.");
                    if (g.St == "accepted")
                    {
                        if (g.Type is not ("text" or "add" or "del" or "move" or "patch") || g.Applied.Length == 0) return Conflict("This one can't be undone here. Change it in a new revision.");
                        var (d2, err) = UndoTrack(ToEd(p), g); if (d2 == null) return Conflict(err!);
                        var (berr, ok) = Rebuild(d2, HadWith(new[] { g })); if (!ok) return Bad(berr!);
                        ShadowUndo(p, g);
                        g.Applied = "";
                    }
                    g.St = "open"; g.Why = ""; g.DoneAt = null; g.DoneBy = null; log = "reopen"; logRef = g.Ref; logDetail = g.Type;
                    break;
                }
                case "comment":
                {
                    if (!CanComment(c, p)) return No("You can't comment on this procedure.");
                    if (cid.Length > 0 && p.Threads.Any(x => x.Cid == cid && Same(x.By.Email, c.Email))) return await Page();
                    if (p.Threads.Count >= MaxThreads) return Bad("There are too many comments on this procedure.");
                    var text = Clean(req.Text, MaxText); if (text.Length == 0) return Bad("Write the comment.");
                    var stepId = Clean(req.Step, 60); var kind = Clean(req.Kind, 6); var r = "";
                    if (kind == "ov") { stepId = "ov"; r = "Overview"; }
                    else if (kind == "sec") { if (!secIdOf.ContainsValue(stepId)) return Bad("That section isn't in the procedure any more."); r = p.Sections.First(s => SecId(s) == stepId).Key; }
                    else if (stepId.Length > 0) { if (!refOf.TryGetValue(stepId, out var at)) return Bad("That step isn't in the procedure any more."); r = at.Ref; kind = "step"; }
                    else kind = "";
                    p.Threads.Add(new ProcThreadDoc { Id = "t" + Guid.NewGuid().ToString("N")[..12], Cid = cid, Step = stepId, Kind = kind, Ref = r, By = me, At = now, Text = text });
                    log = "comment"; logRef = r;
                    var named = ProcNoticeRules.Mentioned(text, NoticePeople(p));
                    if (named.Count > 0) after.Add(() => NotifyAsync(db, access, p, "mention", me, named, stage: "review", step: stepId, reff: r, extra: new() { ["quote"] = ProcNoticeRules.Quote(text) }));
                    break;
                }
                case "reply":
                case "resolve":
                {
                    var rid = Clean(req.Id, 40);
                    if (act == "reply")
                    {
                        if (!CanComment(c, p)) return No("You can't comment on this procedure.");
                        var text = Clean(req.Text, MaxText); if (text.Length == 0) return Bad("Write the reply.");
                        // a reply on a comment, or on a suggestion (a thread under it)
                        List<ProcReplyDoc>? reps = p.Threads.FirstOrDefault(x => x.Id == rid) is { } t0 ? (t0.St != "open" ? null : t0.Reps) : p.Sugs.FirstOrDefault(x => x.Id == rid)?.Reps;
                        if (reps == null) return p.Threads.Any(x => x.Id == rid) ? Conflict("That comment has been resolved.") : Gone("That comment isn't here any more.");
                        if (cid.Length > 0 && reps.Any(x => x.Cid == cid && Same(x.By.Email, c.Email))) return await Page();
                        if (reps.Count >= MaxReplies) return Bad("There are too many replies here.");
                        reps.Add(new ProcReplyDoc { Cid = cid, By = me, At = now, Text = text }); log = "reply";
                        logRef = p.Threads.FirstOrDefault(x => x.Id == rid)?.Ref ?? p.Sugs.FirstOrDefault(x => x.Id == rid)?.Ref ?? "";
                        // the writer of the change or comment is told; anyone named with @ too
                        var th = p.Threads.FirstOrDefault(x => x.Id == rid); var sg = th == null ? p.Sugs.FirstOrDefault(x => x.Id == rid) : null;
                        var writer = th?.By.Email ?? sg?.By.Email ?? ""; var at = th?.Step ?? sg?.Step ?? ""; var rr = logRef;
                        var quote = ProcNoticeRules.Quote(text);
                        var named = ProcNoticeRules.Mentioned(text, NoticePeople(p)).Where(e => !Same(e, writer)).ToList();
                        after.Add(() => NotifyAsync(db, access, p, "reply", me, new[] { writer }, stage: "review", step: at, reff: rr, extra: new() { ["quote"] = quote, ["on"] = th != null ? "comment" : "change" }));
                        if (named.Count > 0) after.Add(() => NotifyAsync(db, access, p, "mention", me, named, stage: "review", step: at, reff: rr, extra: new() { ["quote"] = quote }));
                    }
                    else
                    {
                        var t = p.Threads.FirstOrDefault(x => x.Id == rid); if (t == null) return Gone("That comment isn't here any more.");
                        if (!(CanResolve(c, p) || (Same(t.By.Email, c.Email) && CanComment(c, p)))) return No($"Only {p.Author?.Name ?? "its author"} or the comment's writer can resolve it.");
                        if (t.St != "open") return await Page();
                        t.St = "resolved"; t.DoneAt = now; t.DoneBy = me; log = "resolve"; logRef = t.Ref;
                    }
                    break;
                }
                case "agree":
                {
                    // 👍 on other reviewers' changes (a card's open changes at once); On=false takes it back
                    if (!IsReviewer(c, p) || !CanComment(c, p)) return No("Only its reviewers can agree with a change.");
                    var on = req.On != false; var n = 0;
                    var wanted = (req.Ids ?? Array.Empty<string>()).Select(x => Clean(x, 200)).Where(x => x.Length > 0).Distinct().Take(100).ToList();
                    if (wanted.Count == 0) return Bad("Say which change.");
                    foreach (var w in wanted)
                    {
                        string sug = "", of = "", key = "";
                        if (p.Sugs.FirstOrDefault(x => x.Id == w) is { } g)
                        {
                            if (Same(g.By.Email, c.Email)) return Bad("That's your own change.");
                            if (on && g.St != "open") return Conflict("It has already been answered.");
                            sug = g.Id;
                        }
                        else
                        {
                            var bar = w.IndexOf('|'); if (bar <= 0) return Gone("That change isn't here any more.");
                            of = w[..bar].Trim().ToLowerInvariant(); key = w[(bar + 1)..];
                            if (Same(of, c.Email)) return Bad("That's your own change.");
                            if (key.Length is 0 or > 80 || !p.Reviewers.Any(r => Same(r.Email, of))) return Gone("That change isn't here any more.");
                            // the reviewer finished meanwhile: their change is a suggestion now
                            if (RevDoneBy(p, of)) { var g2 = p.Sugs.FirstOrDefault(x => Same(x.By.Email, of) && x.St != "withdrawn" && SugKey(x) == key); if (g2 == null) return Gone("That change isn't here any more."); if (on && g2.St != "open") return Conflict("It has already been answered."); sug = g2.Id; of = ""; key = ""; }
                        }
                        bool Mine(ProcAgreeDoc a) => Same(a.By.Email, c.Email) && (sug.Length > 0 ? a.Sug == sug : a.Sug.Length == 0 && Same(a.Of, of) && a.Key == key);
                        if (on && !p.Agrees.Any(Mine))
                        {
                            if (p.Agrees.Count >= MaxAgrees) return Bad("There are too many agreements on this procedure.");
                            p.Agrees.Add(new ProcAgreeDoc { Sug = sug, Of = of, Key = key, By = me, At = now }); n++;
                        }
                        else if (!on) n += p.Agrees.RemoveAll(Mine);
                    }
                    if (n == 0) return await Page();
                    break;
                }
                case "finish":
                {
                    if (!IsReviewer(c, p)) return No("Only its reviewers can finish a review.");
                    if (RevDoneBy(p, c.Email)) return await Page();
                    if (p.Status != "in_review") return Conflict("The review has closed.");
                    // the reviewer's tracked changes become suggestions, each checked against the procedure as it is now
                    if (req.Items is { Length: > 0 } items)
                    {
                        if (p.Sugs.Count + items.Length > MaxSugs) return Bad("There are too many suggestions on this procedure.");
                        var (made, err) = await SugsFromItems(db, c, p, items, now); if (made == null) return Bad(err!);
                        foreach (var g in made)
                            if (g.Sec.Length == 0) g.Sec = g.Kind == "sec" ? g.Step : g.Kind == "step" && refOf.TryGetValue(g.Step, out var at) ? secIdOf.GetValueOrDefault(at.Section, "") : "";
                        p.Sugs.AddRange(made);
                        // agreements with these changes now point at the suggestions
                        foreach (var g in made) foreach (var a in p.Agrees.Where(a => a.Sug.Length == 0 && Same(a.Of, c.Email) && a.Key == SugKey(g))) { a.Sug = g.Id; a.Of = ""; a.Key = ""; }
                        logDetail = $"{made.Count} suggestion{(made.Count == 1 ? "" : "s")}";
                    }
                    p.RevDone.Add(c.Email); log = "finish_review"; dropCopy = true;
                    var nChanges = p.Sugs.Count(x => Same(x.By.Email, c.Email) && x.St != "withdrawn"); var nComments = p.Threads.Count(x => Same(x.By.Email, c.Email));
                    after.Add(() => NotifyAsync(db, access, p, "reviewer_done", me, stage: "review",
                        extra: new() { ["changes"] = nChanges.ToString(CultureInfo.InvariantCulture), ["comments"] = nComments.ToString(CultureInfo.InvariantCulture) }));
                    after.Add(() => p.Status == "resolving" ? NotifyAsync(db, access, p, "all_done", null, stage: "resolve") : Task.CompletedTask);
                    p.Agrees.RemoveAll(a => a.Sug.Length == 0 && Same(a.Of, c.Email)); // changes they undid before finishing
                    break;
                }
                case "to_approval":
                {
                    if (!CanResolve(c, p)) return No($"Only {p.Author?.Name ?? "its author"} can send it for approval.");
                    var waiting = p.Reviewers.Where(r => !RevDoneBy(p, r.Email)).Select(r => r.Name).ToList();
                    if (waiting.Count > 0) return Conflict($"Waiting for {string.Join(" and ", waiting)} to finish reviewing.");
                    var open = OpenOf(p); if (open > 0) return Conflict($"{open} item{(open == 1 ? " is" : "s are")} still open. Answer each one first.");
                    if (members != null)
                    {
                        if (req.Approvers!.All(string.IsNullOrWhiteSpace)) return Bad("Add at least one approver.");
                        var (perr, _, ap) = CheckPeople(members, p.Reviewers.Select(r => r.Email).ToArray(), req.Approvers, p.Author?.Email ?? "", need: true);
                        if (perr != null) return Bad(perr);
                        p.Approvers = ap;
                    }
                    if (p.Approvers.Count == 0) return Bad("Add an approver first.");
                    p.Status = "awaiting_approval"; p.StatusAt = now; p.Approver = p.Approvers[0]; p.Approvals = new(); p.ApproveDue = AddWorkDays(now, Math.Clamp(p.ApproveDays, 1, 60)); log = "to_approval"; logDetail = string.Join(", ", p.Approvers.Select(a => a.Name));
                    after.Add(() => NotifyAsync(db, access, p, "to_approval", me, stage: "approve", extra: DueOf(p.ApproveDue, now)));
                    break;
                }
                default: return Bad("Unknown action.");
            }

            // every reviewer done: the author resolves (who has it now, for the list)
            if (p.Status == "in_review")
            {
                var next = p.Reviewers.FirstOrDefault(r => !RevDoneBy(p, r.Email));
                if (next == null) { p.Status = "resolving"; p.StatusAt = now; p.Reviewer = null; } else p.Reviewer = next;
            }
            var ver = p.Version;
            var F = Builders<Procedure>.Filter;
            var filter = F.Eq(x => x.Id, p.Id) & F.In(x => x.Status, new[] { "in_review", "resolving" }) & (ver == 0 ? F.Or(F.Eq("version", 0), F.Exists("version", false)) : F.Eq(x => x.Version, ver));
            var up = Builders<Procedure>.Update.Set(x => x.Sugs, p.Sugs).Set(x => x.Threads, p.Threads).Set(x => x.RevDone, p.RevDone)
                .Set(x => x.Status, p.Status).Set(x => x.StatusAt, p.StatusAt).Set(x => x.Reviewer, p.Reviewer).Set(x => x.Approver, p.Approver)
                .Set(x => x.OpenItems, OpenOf(p)).Set(x => x.Version, ver + 1).Set(x => x.Approvals, p.Approvals).Set(x => x.ApproveDue, p.ApproveDue).Set(x => x.Agrees, p.Agrees).Set(x => x.Approvers, p.Approvers);
            if (docChanged) up = up.Set(x => x.Sections, secs).Set(x => x.Steps, steps).Set(x => x.Overview, ov).Set(x => x.EditedAt, now).Set(x => x.Shadow, p.Shadow);
            var res = await db.Procedures.UpdateOneAsync(filter, up);
            if (res.MatchedCount == 0) continue; // someone else acted at the same moment: read again and retry
            p.Version = ver + 1; p.OpenItems = OpenOf(p);
            if (docChanged) { p.Sections = secs!; p.Steps = steps!; p.Overview = ov; }
            if (dropCopy) await db.ProcReviewCopies.DeleteOneAsync(x => x.Id == ProcReviewCopy.Key(p.Id, c.Email));
            if (log != null) await LogAsync(db, c, p, "", log, logRef, cid, logDetail);
            if (act is "accept" or "reject")
                foreach (var (da, dg) in decided)
                    await access.AuditAsync(http.User, ws, "proc." + da, $"{p.Id}: {p.Title} · {(dg.Ref is { Length: > 0 } rf ? rf : dg.Kind)} · {dg.Type}{(dg.Field is { Length: > 0 } fld ? " " + fld : "")} suggested by {dg.By?.Name}{(dg.Why is { Length: > 0 } dw ? " · " + dw : "")}");
            else if (act is "finish" or "to_approval" or "reopen") await access.AuditAsync(http.User, ws, "proc." + act, $"{p.Id}: {p.Title}");
            foreach (var a in after) await a();
            return Results.Ok(ReviewJson(c, p, await CopiesAsync(db, p), skipped));
        }
        return Conflict("Others are working on it right now. Try again.");
    }
}
