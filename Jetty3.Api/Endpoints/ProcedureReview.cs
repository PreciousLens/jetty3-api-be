using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Review and resolve (build step k). While a procedure is in review its named reviewers only suggest: nothing they
/// do changes the document. Each suggestion (new wording, limits, hold point, action parties, a note or picture, a new
/// step, deleting a step) and each comment thread is kept on the procedure. The author accepts (the change is applied to
/// the document, which is numbered again) or rejects with a reason, and resolves comments. When every reviewer has
/// finished it moves to Resolving comments; with nothing left open the author sends it for approval.
/// GET /{id}/review gives the page; POST /{id}/review does one action and answers with the page as it now is.
/// Every change checks the version it read, so two people acting at once never lose each other's work.</summary>
public static partial class ProcedureEndpoints
{
    public record ReviewBody(string? Act, string? Cid, string? Id, string? Step, string? Type, string? Text, string? Why,
        double? Min, double? Max, bool? Hp, string[]? Roles, string? Other, EdNoteB? Note, EdPicB? Pic);

    private static readonly string[] SugTypes = { "text", "limit", "hp", "roles", "add", "del", "note", "pic" };
    private const int MaxSugs = 600, MaxThreads = 600, MaxReplies = 100;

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
            return Results.Ok(ReviewJson(c, p));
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
    };

    private static object ReviewJson(Ctx c, Procedure p) => new
    {
        me = Me(c), now = Utc(DateTime.UtcNow), v = p.Version,
        can = new { suggest = CanSuggest(c, p), resolve = CanResolve(c, p), comment = CanComment(c, p), finish = CanSuggest(c, p) },
        proc = new
        {
            id = p.Id, code = p.Code, title = p.Title, type = p.Type, rev = p.Rev, status = p.Status, route = p.Route,
            statusAt = p.StatusAt == null ? null : Utc(p.StatusAt), reviewDue = p.ReviewDue == null ? null : Utc(p.ReviewDue), reviewDays = p.ReviewDays,
            author = p.Author == null ? null : Person(p.Author),
            reviewers = p.Reviewers.Select(r => new { name = r.Name, email = r.Email, done = RevDoneBy(p, r.Email) }),
            approvers = p.Approvers.Select(Person),
        },
        doc = DocJson(p),
        sugs = p.Sugs.Where(x => x.St != "withdrawn").Select(SugJson),
        threads = p.Threads.Select(t => new
        {
            id = t.Id, step = t.Step.Length > 0 ? t.Step : null, @ref = t.Ref, by = Person(t.By), at = Utc(t.At), text = t.Text, st = t.St,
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
                case "text": x = x with { Text = g.To }; break;
                case "limit":
                    if (x.Reading == null) return (null, "That step no longer records a value.");
                    if (g.Min > g.Max) return (null, "The lowest limit is above the highest.");
                    x = x with { Reading = x.Reading with { Min = g.Min, Max = g.Max } }; break;
                case "hp": x = x with { HoldPoint = g.Hp == true }; break;
                case "roles": x = x with { Roles = (g.Roles ?? new()).ToArray(), Other = g.Other }; break;
                case "note": x = x with { Notes = (x.Notes ?? Array.Empty<EdNoteB>()).Append(new EdNoteB(g.Note!.K, g.Note.T, g.Note.Span)).ToArray() }; break;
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
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            var now = DateTime.UtcNow; string? log = null, logRef = "", logDetail = "";
            var docChanged = false; List<ProcSectionDoc>? secs = null; List<ProcStepDoc>? steps = null; ProcOverviewDoc? ov = null;
            if (!InReview(p)) return Conflict(p.Status == "awaiting_approval" ? "It has been sent for approval." : "It isn't in review.");
            var refOf = p.Steps.GroupBy(StepId).ToDictionary(gg => gg.Key, gg => (gg.First().Ref, gg.First().Section));
            var secIdOf = p.Sections.ToDictionary(s => s.Key, SecId);

            switch (act)
            {
                case "suggest":
                {
                    if (!CanSuggest(c, p)) return No(RevDoneBy(p, c.Email) ? "You've finished your review." : "Only its reviewers can suggest changes.");
                    if (cid.Length > 0 && p.Sugs.Any(x => x.Cid == cid && Same(x.By.Email, c.Email))) return Results.Ok(ReviewJson(c, p));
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
                    var g = p.Sugs.FirstOrDefault(x => x.Id == req.Id); if (g == null) return Gone("That suggestion isn't here any more.");
                    if (g.St != "open") return g.St == (act == "accept" ? "accepted" : "rejected") ? Results.Ok(ReviewJson(c, p)) : Conflict(g.St == "withdrawn" ? "The reviewer withdrew it." : "It has already been answered.");
                    if (act == "reject")
                    {
                        var why = Clean(req.Why, MaxReason); if (why.Length == 0) return Bad("Say why you're rejecting it.");
                        g.St = "rejected"; g.Why = why;
                    }
                    else
                    {
                        var (d2, err) = ApplySug(ToEd(p), g); if (d2 == null) return Conflict(err!);
                        var had = FilesOf(p); if (g.Pic != null) had[g.Pic.File.Id] = g.Pic.File;
                        var (berr, s2, st2, o2) = Build(p, d2, had); if (berr != null) return Bad(berr);
                        secs = s2; steps = st2; ov = o2; docChanged = true; g.St = "accepted";
                        // a deleted step takes its open suggestions with it
                        if (g.Type == "del")
                            foreach (var x in p.Sugs.Where(x => x.St == "open" && x.Step == g.Step && x.Type != "add")) { x.St = "rejected"; x.Why = "The step was deleted."; x.DoneAt = now; x.DoneBy = me; }
                    }
                    g.DoneAt = now; g.DoneBy = me; log = act; logRef = g.Ref; logDetail = g.Type;
                    break;
                }
                case "comment":
                {
                    if (!CanComment(c, p)) return No("You can't comment on this procedure.");
                    if (cid.Length > 0 && p.Threads.Any(x => x.Cid == cid && Same(x.By.Email, c.Email))) return Results.Ok(ReviewJson(c, p));
                    if (p.Threads.Count >= MaxThreads) return Bad("There are too many comments on this procedure.");
                    var text = Clean(req.Text, MaxText); if (text.Length == 0) return Bad("Write the comment.");
                    var stepId = Clean(req.Step, 60); var r = "";
                    if (stepId.Length > 0) { if (!refOf.TryGetValue(stepId, out var at)) return Bad("That step isn't in the procedure any more."); r = at.Ref; }
                    p.Threads.Add(new ProcThreadDoc { Id = "t" + Guid.NewGuid().ToString("N")[..12], Cid = cid, Step = stepId, Ref = r, By = me, At = now, Text = text });
                    log = "comment"; logRef = r;
                    break;
                }
                case "reply":
                case "resolve":
                {
                    var t = p.Threads.FirstOrDefault(x => x.Id == req.Id); if (t == null) return Gone("That comment isn't here any more.");
                    if (act == "reply")
                    {
                        if (!CanComment(c, p)) return No("You can't comment on this procedure.");
                        if (cid.Length > 0 && t.Reps.Any(x => x.Cid == cid && Same(x.By.Email, c.Email))) return Results.Ok(ReviewJson(c, p));
                        if (t.St != "open") return Conflict("That comment has been resolved.");
                        if (t.Reps.Count >= MaxReplies) return Bad("There are too many replies on this comment.");
                        var text = Clean(req.Text, MaxText); if (text.Length == 0) return Bad("Write the reply.");
                        t.Reps.Add(new ProcReplyDoc { Cid = cid, By = me, At = now, Text = text }); log = "reply"; logRef = t.Ref;
                    }
                    else
                    {
                        if (!CanResolve(c, p)) return No($"Only {p.Author?.Name ?? "its author"} can resolve comments.");
                        if (t.St != "open") return Results.Ok(ReviewJson(c, p));
                        t.St = "resolved"; t.DoneAt = now; t.DoneBy = me; log = "resolve"; logRef = t.Ref;
                    }
                    break;
                }
                case "finish":
                {
                    if (!IsReviewer(c, p)) return No("Only its reviewers can finish a review.");
                    if (RevDoneBy(p, c.Email)) return Results.Ok(ReviewJson(c, p));
                    if (p.Status != "in_review") return Conflict("The review has closed.");
                    p.RevDone.Add(c.Email); log = "finish_review";
                    break;
                }
                case "to_approval":
                {
                    if (!CanResolve(c, p)) return No($"Only {p.Author?.Name ?? "its author"} can send it for approval.");
                    var waiting = p.Reviewers.Where(r => !RevDoneBy(p, r.Email)).Select(r => r.Name).ToList();
                    if (waiting.Count > 0) return Conflict($"Waiting for {string.Join(" and ", waiting)} to finish reviewing.");
                    var open = OpenOf(p); if (open > 0) return Conflict($"{open} item{(open == 1 ? " is" : "s are")} still open. Answer each one first.");
                    if (p.Approvers.Count == 0) return Bad("Add an approver first.");
                    p.Status = "awaiting_approval"; p.StatusAt = now; p.Approver = p.Approvers[0]; log = "to_approval"; logDetail = string.Join(", ", p.Approvers.Select(a => a.Name));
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
                .Set(x => x.OpenItems, OpenOf(p)).Set(x => x.Version, ver + 1);
            if (docChanged) up = up.Set(x => x.Sections, secs).Set(x => x.Steps, steps).Set(x => x.Overview, ov).Set(x => x.EditedAt, now);
            var res = await db.Procedures.UpdateOneAsync(filter, up);
            if (res.MatchedCount == 0) continue; // someone else acted at the same moment: read again and retry
            p.Version = ver + 1; p.OpenItems = OpenOf(p);
            if (docChanged) { p.Sections = secs!; p.Steps = steps!; p.Overview = ov; }
            if (log != null) await LogAsync(db, c, p, "", log, logRef, cid, logDetail);
            if (act is "finish" or "to_approval" or "accept" or "reject") await access.AuditAsync(http.User, ws, "proc." + act, $"{p.Id}: {p.Title}");
            return Results.Ok(ReviewJson(c, p));
        }
        return Conflict("Others are working on it right now. Try again.");
    }
}
