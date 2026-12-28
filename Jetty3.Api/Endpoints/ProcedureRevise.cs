using System.Text.RegularExpressions;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>New revision (brief 4, 9.7: "live procedures are never edited in place; a change is always a new revision that
/// goes through this same flow"). POST /{id}/revise starts the next revision of an approved procedure as a draft: the same
/// number, title and type, every section and step, and last time's reviewers and approvers; RevOf points to the approved
/// one. Only one revision of a procedure is open at a time: asking again opens the one already started. Saved steps used
/// in it are brought up to date from the library. When the revision is approved it supersedes the one it revises.
/// The revision number: a revision gets the next number when it is started ("3" → "4"); a new procedure's first approval
/// makes it Rev 1 (or the number after the newest approved one with the same document number).</summary>
public static partial class ProcedureEndpoints
{
    public record ReviseBody(string? Cid, bool? Minor = null);

    private static readonly Regex RevDecRe = new(@"^(\d+)\.\d+$"), RevNumRe = new(@"^(.*?)(\d+)$"), RevLetRe = new(@"^(.*?)([A-Za-z])$");

    /// <summary>the revision after this one: "3" → "4", "03" → "04", "R2" → "R3", "B" → "C", "Z" → "AA", "3.1" → "4"; none → "1"</summary>
    internal static string NextRev(string? rev)
    {
        var r = (rev ?? "").Trim();
        if (r.Length == 0) return "1";
        if (RevDecRe.Match(r) is { Success: true } d) return (long.Parse(d.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (RevNumRe.Match(r) is { Success: true } n && n.Groups[2].Value.Length <= 9)
        {
            var num = (long.Parse(n.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return n.Groups[1].Value + num.PadLeft(n.Groups[2].Value.Length, '0');
        }
        if (RevLetRe.Match(r) is { Success: true } l)
        {
            var ch = l.Groups[2].Value[0];
            if (ch is 'z' or 'Z') return l.Groups[1].Value + (char.IsUpper(ch) ? "AA" : "aa");
            return l.Groups[1].Value + (char)(ch + 1);
        }
        return "1";
    }

    /// <summary>a draft that is a revision of a draft-route procedure keeps the number it got when it was started; a new
    /// procedure gets the number after the newest approved one with the same document number, or 1</summary>
    private static async Task<string> ApprovedRevAsync(MongoStore db, Procedure p)
    {
        if (p.RevOf.Length > 0 && p.Rev.Length > 0) return p.Rev;
        if (p.Code.Length > 0 && await db.Procedures.Find(x => x.WorkspaceId == p.WorkspaceId && x.Code == p.Code && x.Id != p.Id && !x.Deleted && (x.Status == "approved" || x.Status == "superseded"))
                .SortByDescending(x => x.StatusAt).FirstOrDefaultAsync() is { } prev)
            return NextRev(prev.Rev);
        return "1";
    }

    private static void MapRevise(RouteGroupBuilder g)
    {
        g.MapPost("/{id}/revise", (string ws, string id, ReviseBody req, MongoStore db, AccessService access, HttpContext http) => ReviseAsync(ws, id, req, db, access, http));
    }

    private static async Task<IResult> ReviseAsync(string ws, string id, ReviseBody req, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
        if (!c.Can("own")) return No("Only people who own procedures can start a new revision.");
        var cid = Clean(req.Cid, 100);
        if (cid.Length > 0 && await db.Procedures.Find(x => x.WorkspaceId == ws && x.Cid == cid && x.CreatedBy == c.Email).FirstOrDefaultAsync() is { } again)
            return Results.Ok(new { id = again.Id, rev = again.Rev, existing = false }); // the same request sent twice
        var src = await ProcAsync(db, c, id); if (src == null) return Gone();
        if (src.Status != "approved") return Conflict(src.Status == "superseded" ? "A newer revision has replaced this one. Revise that one instead." : "Only an approved procedure can be revised.");
        // one open revision at a time: asking again opens it
        var open = await db.Procedures.Find(x => x.WorkspaceId == ws && x.RevOf == src.Id && !x.Deleted && x.Status != "approved" && x.Status != "superseded").FirstOrDefaultAsync();
        if (open != null) return Results.Ok(new { id = open.Id, rev = open.Rev, existing = true });
        await EnsureIndexesAsync(db);

        static T Copy<T>(T x) => MongoDB.Bson.Serialization.BsonSerializer.Deserialize<T>(MongoDB.Bson.BsonExtensionMethods.ToBsonDocument(x));
        var now = DateTime.UtcNow;
        var me = new ProcPersonDoc { Name = c.Name, Email = c.Email };
        var p = new Procedure
        {
            WorkspaceId = ws, Code = src.Code, Title = src.Title, Type = src.Type, Phase = src.Phase, Rev = NextRev(src.Rev), Status = "draft", StatusAt = now, EditedAt = now,
            Owner = src.Owner ?? me, Author = me, Route = "draft", Start = "revision", CopiedFrom = src.Id, RevOf = src.Id, CreatedBy = c.Email, Cid = cid, Minor = req.Minor == true,
            Reviewers = src.Reviewers.Where(r => !Same(r.Email, c.Email)).ToList(), Approvers = src.Approvers.Where(r => !Same(r.Email, c.Email)).ToList(),
            ReviewDays = src.ReviewDays, ApproveDays = src.ApproveDays, OverviewNum = src.OverviewNum, Num = src.Num,
            Overview = src.Overview == null ? null : Copy(src.Overview),
            // the supporting documents' attached files, for the technical review (the files themselves are shared, not copied)
            RefFiles = src.RefFiles?.Select(f => new ProcRefFileDoc { Text = f.Text, File = new DryFile { Id = f.File.Id, Name = f.File.Name, Type = f.File.Type, Size = f.File.Size } }).ToList(),
            Sections = src.Sections.Select(Copy).ToList(), Steps = src.Steps.Select(Copy).ToList(),
        };
        foreach (var st in p.Steps) { st.Flag = ""; st.Checked = ""; }
        var updated = await SavedRefreshAsync(db, ws, p.Steps);

        var baseId = Slug(p.Code.Length > 0 ? p.Code : p.Title); var nid = baseId;
        if (baseId is "people" or "files" or "new") nid = baseId = "procedure-" + baseId;
        for (var i = 2; await db.Procedures.Find(x => x.Id == nid).AnyAsync(); i++) nid = $"{baseId}-{i}";
        p.Id = nid;
        try { await db.Procedures.InsertOneAsync(p); }
        catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return Conflict("Someone started a revision at the same moment. Try again.");
        }
        await LogAsync(db, c, p, "", "revise", detail: $"Rev {src.Rev} → Rev {p.Rev}" + (p.Minor ? " (minor)" : "") + (updated > 0 ? $"; {updated} saved step{(updated == 1 ? "" : "s")} brought up to date" : ""));
        await access.AuditAsync(http.User, ws, "proc.revise", $"{p.Id}: {p.Title} (from {src.Id})");
        return Results.Ok(new { id = p.Id, rev = p.Rev, existing = false });
    }

    /// <summary>brings steps made from saved steps up to date with the library (wording, who does it, information, the
    /// reading); answers how many changed. A saved step that was deleted leaves its steps as they are, unlinked.</summary>
    private static async Task<int> SavedRefreshAsync(MongoStore db, string ws, List<ProcStepDoc> steps)
    {
        var ids = steps.Where(s => s.Saved.Length > 0).Select(s => s.Saved).Distinct().ToList();
        if (ids.Count == 0) return 0;
        var lib = (await db.ProcSavedSteps.Find(x => x.WorkspaceId == ws && ids.Contains(x.Id)).ToListAsync()).ToDictionary(x => x.Id);
        var n = 0;
        foreach (var s in steps.Where(s => s.Saved.Length > 0))
        {
            if (!lib.TryGetValue(s.Saved, out var x) || x.Deleted) { s.Saved = ""; s.SavedName = ""; continue; }
            if (ApplySaved(s, x)) n++;
        }
        return n;
    }

    /// <summary>makes a step match its saved step; answers whether anything changed</summary>
    private static bool ApplySaved(ProcStepDoc s, ProcSavedStep x)
    {
        var roles = x.Roles.Count > 0 ? x.Roles.ToList() : new List<string> { "field" };
        var rd = x.Reading == null ? null : new ProcReadingDoc { Label = x.Reading.Label, Unit = x.Reading.Unit, Min = x.Reading.Min, Max = x.Reading.Max, NoMin = x.Reading.NoMin, NoMax = x.Reading.NoMax };
        static string R(ProcReadingDoc? r) => r == null ? "" : $"{r.Label}|{r.Unit}|{(r.NoMin ? "" : r.Min)}|{(r.NoMax ? "" : r.Max)}";
        var other = roles.Contains("super") ? x.Other ?? "" : ""; // compare with what is applied, not the library's leftover
        var same = s.Text == x.Text && string.Join(",", s.Roles ?? new List<string> { s.Role }) == string.Join(",", roles) && (s.Other ?? "") == other && (s.Info ?? "") == (x.Info ?? "") && R(s.Reading) == R(rd) && s.SavedName == x.Name;
        s.Text = x.Text; s.Roles = roles; s.Role = roles[0]; s.Other = other; s.Info = x.Info ?? ""; s.Reading = rd; s.SavedName = x.Name;
        return !same;
    }
}
