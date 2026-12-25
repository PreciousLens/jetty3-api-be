using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Saved steps and feedback from the field (build step n, brief 9.4).
/// GET /saved-steps lists the workspace's saved steps with how many procedures use each; POST /saved-steps saves a step
/// as one. A draft's steps point to the saved step they were made from (ProcStepDoc.Saved).
/// PUT /saved-steps/{sid} changes a saved step (gaps build, step r; brief 9.4: "editing a saved step updates every procedure
/// that uses it, and each one then goes for review"): every draft that uses it is updated at once (its version goes up, so
/// an editor open on it reloads rather than overwriting the change); procedures in review, waiting for approval or checks,
/// and approved ones are never changed in place: they take the new wording in their next revision (ProcedureRevise.cs).
/// Feedback from the field: the comments written on steps during runs of the previous revision (the procedure the draft
/// was copied from, or else the newest approved or superseded procedure with the same number) are shown on the matching
/// step of the draft. PUT /{id}/field records that the author added one as a note or dismissed it.</summary>
public static partial class ProcedureEndpoints
{
    public record SavedBody(string? Cid, string? Name, string? Text, string[]? Roles, string? Other, string? Info, EdReadingB? Reading);
    public record FieldBody(string? Id, string? State);

    private const int MaxSaved = 500, MaxField = 300;

    private static void MapLibrary(RouteGroupBuilder g)
    {
        g.MapGet("/saved-steps", async (string ws, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            if (!c.Docs) return No("Saved steps are for people who write procedures.");
            http.Response.Headers["Cache-Control"] = "no-store";
            var list = await db.ProcSavedSteps.Find(x => x.WorkspaceId == c.Ws && !x.Deleted).SortBy(x => x.Name).Limit(MaxSaved).ToListAsync();
            var used = await UsedCountsAsync(db, c.Ws);
            return Results.Ok(new { items = list.Select(x => SavedJson(x, used.GetValueOrDefault(x.Id))) });
        });
        g.MapPost("/saved-steps", async (string ws, SavedBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            if (!c.Can("write")) return No("Only people who write procedures can save steps.");
            var cid = Clean(req.Cid, 60);
            if (cid.Length > 0 && await db.ProcSavedSteps.Find(x => x.WorkspaceId == c.Ws && x.Cid == cid).FirstOrDefaultAsync() is { } again)
                return Results.Ok(SavedJson(again, 0));
            var name = Clean(req.Name, 120); var text = Clean(req.Text, MaxText);
            if (name.Length == 0) return Bad("Give the saved step a name.");
            if (text.Length == 0) return Bad("Write the step before saving it.");
            if (await db.ProcSavedSteps.CountDocumentsAsync(x => x.WorkspaceId == c.Ws && !x.Deleted) >= MaxSaved) return Bad("There are too many saved steps.");
            if (await db.ProcSavedSteps.Find(x => x.WorkspaceId == c.Ws && !x.Deleted && x.Name.ToLower() == name.ToLower()).AnyAsync())
                return Conflict($"There is already a saved step called \"{name}\".");
            var roles = StepRoles.Where(z => (req.Roles ?? Array.Empty<string>()).Contains(z)).ToList(); if (roles.Count == 0) roles.Add("field");
            ProcReadingDoc? rd = null;
            if (req.Reading is { } nr)
            {
                double? lo = nr.Min is { } a && double.IsFinite(a) ? a : null, hi = nr.Max is { } b && double.IsFinite(b) ? b : null;
                if (lo > hi) return Bad("The lowest limit is above the highest.");
                rd = new ProcReadingDoc { Label = Clean(nr.Label, 80), Unit = Clean(nr.Unit, 20), Min = lo ?? 0, Max = hi ?? 0, NoMin = lo == null, NoMax = hi == null };
            }
            var s = new ProcSavedStep
            {
                Id = "ss" + Guid.NewGuid().ToString("N")[..16], WorkspaceId = c.Ws, Name = name, Text = text, Roles = roles,
                Other = roles.Contains("super") ? Clean(req.Other, 60) : "", Info = Clean(req.Info, MaxText), Reading = rd,
                By = new ProcPersonDoc { Name = c.Name, Email = c.Email }, At = DateTime.UtcNow, Cid = cid,
            };
            await db.ProcSavedSteps.InsertOneAsync(s);
            return Results.Ok(SavedJson(s, 0));
        });
        g.MapPut("/saved-steps/{sid}", async (string ws, string sid, SavedBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            if (!c.Can("write")) return No("Only people who write procedures can change saved steps.");
            var s = await db.ProcSavedSteps.Find(x => x.Id == sid && x.WorkspaceId == c.Ws && !x.Deleted).FirstOrDefaultAsync();
            if (s == null) return Results.NotFound(new { message = "That saved step isn't here any more." });
            var name = Clean(req.Name, 120); var text = Clean(req.Text, MaxText);
            if (name.Length == 0) return Bad("Give the saved step a name.");
            if (text.Length == 0) return Bad("Write the step before saving it.");
            if (await db.ProcSavedSteps.Find(x => x.WorkspaceId == c.Ws && !x.Deleted && x.Id != sid && x.Name.ToLower() == name.ToLower()).AnyAsync())
                return Conflict($"There is already a saved step called \"{name}\".");
            var roles = req.Roles == null ? s.Roles : StepRoles.Where(z => req.Roles.Contains(z)).ToList(); if (roles.Count == 0) roles = new List<string> { "field" };
            ProcReadingDoc? rd = s.Reading;
            if (req.Reading is { } nr)
            {
                double? lo = nr.Min is { } a && double.IsFinite(a) ? a : null, hi = nr.Max is { } b && double.IsFinite(b) ? b : null;
                if (lo > hi) return Bad("The lowest limit is above the highest.");
                rd = new ProcReadingDoc { Label = Clean(nr.Label, 80), Unit = Clean(nr.Unit, 20), Min = lo ?? 0, Max = hi ?? 0, NoMin = lo == null, NoMax = hi == null };
            }
            var was = $"{s.Name}: {s.Text}";
            s.Name = name; s.Text = text; s.Roles = roles; s.Other = roles.Contains("super") ? (req.Other == null ? s.Other : Clean(req.Other, 60)) : "";
            s.Info = req.Info == null ? s.Info : Clean(req.Info, MaxText); s.Reading = rd; s.By = new ProcPersonDoc { Name = c.Name, Email = c.Email }; s.At = DateTime.UtcNow;
            await db.ProcSavedSteps.ReplaceOneAsync(x => x.Id == s.Id, s);
            // drafts that use it change now; the rest take it in their next revision
            var users = await db.Procedures.Find(x => x.WorkspaceId == c.Ws && !x.Deleted && x.Status != "superseded" && x.Steps.Any(st => st.Saved == sid)).ToListAsync();
            var drafts = 0; var later = new List<object>();
            foreach (var p in users)
            {
                if (p.Status != "draft") { later.Add(new { id = p.Id, title = p.Title, code = p.Code, rev = p.Rev, status = p.Status }); continue; }
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    var cur = attempt == 0 ? p : await db.Procedures.Find(x => x.Id == p.Id).FirstOrDefaultAsync();
                    if (cur == null || cur.Status != "draft") break;
                    var changed = false; foreach (var st in cur.Steps.Where(st => st.Saved == sid)) changed |= ApplySaved(st, s);
                    if (!changed) break;
                    var res = await db.Procedures.UpdateOneAsync(SameDraft(cur.Id, cur.Version), Builders<Procedure>.Update.Set(x => x.Steps, cur.Steps).Set(x => x.Version, cur.Version + 1).Set(x => x.EditedAt, DateTime.UtcNow));
                    if (res.MatchedCount == 0) continue; // saved by its author at the same moment: read it again
                    drafts++;
                    await LogAsync(db, c, cur, "", "saved_step", detail: $"Saved step \"{name}\" changed");
                    break;
                }
            }
            await access.AuditAsync(http.User, ws, "proc.saved_step.edit", $"{s.Id}: {was} -> {name}: {text}");
            var used = await UsedCountsAsync(db, c.Ws);
            return Results.Ok(new { item = SavedJson(s, used.GetValueOrDefault(s.Id)), drafts, later });
        });
        g.MapPut("/{id}/field", async (string ws, string id, FieldBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            if (!CanEdit(c, p)) return No($"Only {p.Author?.Name ?? "its author"} can change this draft.");
            var fid = Clean(req.Id, 60); var state = req.State ?? "";
            if (fid.Length == 0 || state is not ("used" or "dismissed" or "open")) return Bad("That couldn't be read.");
            var done = p.FieldDone.Where(x => x.Id != fid).ToList();
            if (state != "open") done.Add(new ProcFieldDoneDoc { Id = fid, State = state });
            var res = await db.Procedures.UpdateOneAsync(x => x.Id == p.Id && x.Status == "draft", Builders<Procedure>.Update.Set(x => x.FieldDone, done.TakeLast(MaxField).ToList()));
            if (res.MatchedCount == 0) return Conflict("It isn't a draft any more.");
            return Results.Ok(new { id = fid, state });
        });
    }

    private static object SavedJson(ProcSavedStep x, long used) => new
    {
        id = x.Id, name = x.Name, text = x.Text, roles = x.Roles, other = x.Other.Length > 0 ? x.Other : null, info = x.Info.Length > 0 ? x.Info : null,
        reading = x.Reading == null ? null : new { label = x.Reading.Label, unit = x.Reading.Unit, min = x.Reading.NoMin ? (double?)null : x.Reading.Min, max = x.Reading.NoMax ? (double?)null : x.Reading.Max },
        used,
    };

    /// <summary>how many procedures (not deleted, not superseded) use each saved step</summary>
    private static async Task<Dictionary<string, long>> UsedCountsAsync(MongoStore db, string ws)
    {
        var F = Builders<Procedure>.Filter;
        var f = F.Eq(x => x.WorkspaceId, ws) & F.Eq(x => x.Deleted, false) & F.Ne(x => x.Status, "superseded") & F.Exists("steps.saved");
        var docs = await db.Procedures.Find(f).Project(Builders<Procedure>.Projection.Include("steps.saved").Exclude("_id")).ToListAsync();
        return docs.SelectMany(d => d.GetValue("steps", new MongoDB.Bson.BsonArray()).AsBsonArray
                .Select(s => s.IsBsonDocument && s.AsBsonDocument.TryGetValue("saved", out var v) && v.IsString ? v.AsString : "")
                .Where(i => i.Length > 0).Distinct())
            .GroupBy(i => i).ToDictionary(g => g.Key, g => (long)g.Count());
    }

    /// <summary>names the saved steps a draft's steps point to; a link to a saved step that isn't in the workspace is dropped</summary>
    private static async Task SavedNamesAsync(MongoStore db, Ctx c, List<ProcStepDoc> steps)
    {
        var ids = steps.Where(s => s.Saved.Length > 0).Select(s => s.Saved).Distinct().ToList();
        if (ids.Count == 0) return;
        var names = (await db.ProcSavedSteps.Find(x => x.WorkspaceId == c.Ws && ids.Contains(x.Id)).Project(x => new { x.Id, x.Name }).ToListAsync())
            .ToDictionary(x => x.Id, x => x.Name);
        foreach (var s in steps.Where(s => s.Saved.Length > 0))
            if (names.TryGetValue(s.Saved, out var n)) s.SavedName = n; else { s.Saved = ""; s.SavedName = ""; }
    }

    /// <summary>the previous revision: the procedure it was copied from, or else the newest approved or superseded one with the same number</summary>
    private static async Task<Procedure?> PrevOfAsync(MongoStore db, Procedure p)
    {
        if (p.CopiedFrom.Length > 0 && await db.Procedures.Find(x => x.Id == p.CopiedFrom && x.WorkspaceId == p.WorkspaceId && !x.Deleted).FirstOrDefaultAsync() is { } from)
            return from;
        if (p.Code.Length == 0) return null;
        return await db.Procedures.Find(x => x.WorkspaceId == p.WorkspaceId && x.Code == p.Code && x.Id != p.Id && !x.Deleted && (x.Status == "approved" || x.Status == "superseded"))
            .SortByDescending(x => x.StatusAt).FirstOrDefaultAsync();
    }

    /// <summary>run comments from the previous revision, each on the draft's matching step (the same step id, which a copy keeps,
    /// or else the same number); comments whose step isn't in the draft any more are left out</summary>
    private static async Task<object> FieldJsonAsync(MongoStore db, Procedure p)
    {
        var prev = await PrevOfAsync(db, p);
        if (prev == null) return Array.Empty<object>();
        var cms = await db.ProcComments.Find(x => x.ProcedureId == prev.Id && x.WorkspaceId == p.WorkspaceId && x.Sys == "" && !x.Deleted && x.Text != "")
            .SortByDescending(x => x.At).Limit(MaxField).ToListAsync();
        if (cms.Count == 0) return Array.Empty<object>();
        var runIds = cms.Select(x => x.RunId).Distinct().ToList();
        var runs = (await db.ProcRuns.Find(x => runIds.Contains(x.Id)).Project(x => new { x.Id, x.StartedAt }).ToListAsync()).ToDictionary(x => x.Id, x => x.StartedAt);
        var prevId = prev.Steps.GroupBy(s => s.Ref).ToDictionary(g => g.Key, g => StepId(g.First()));
        var mine = p.Steps.Select(StepId).ToHashSet();
        var mineByRef = p.Steps.GroupBy(s => s.Ref).ToDictionary(g => g.Key, g => StepId(g.First()));
        var done = p.FieldDone.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Last().State);
        return cms.Select(x =>
        {
            var step = prevId.TryGetValue(x.Ref, out var pid) && mine.Contains(pid) ? pid : mineByRef.GetValueOrDefault(x.Ref);
            return step == null ? null : new
            {
                id = x.Id, step, by = Person(x.By), at = Utc(x.At), run = runs.TryGetValue(x.RunId, out var ra) && ra != null ? Utc(ra) : Utc(x.At),
                text = x.Text, rev = prev.Rev, state = done.GetValueOrDefault(x.Id, "open"),
            };
        }).Where(x => x != null).ToList();
    }
}
