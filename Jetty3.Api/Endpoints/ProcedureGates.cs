using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Approved-import check gates (build step m; brief 9.3). An imported approved document skips review and approval
/// but passes gates before it goes live:
/// gate 1, the app: every step the importer wasn't sure of carries a flag until the importer marks it checked in the editor
/// (a draft save may clear a flag, never add one), and publishing is refused while any is left;
/// gate 2, the importer: publishing needs the tick "I checked every step against the signed document";
/// further gates, other people: as many checkers as the company asks for the procedure type (CheckersFor, default 1), each a different
/// member who can review or approve and none of them the importer. Publish makes it Waiting for checks (or Approved straight
/// away when the type asks for no checkers). Each checker confirms or raises a problem; the last confirmation makes it
/// Approved and live (with the dates written on the signed document); a problem sends it back to the importer as a draft.
/// All are POST /{id}/gates actions: publish, confirm, problem.</summary>
public static partial class ProcedureEndpoints
{
    public record GateBody(string? Act, string? Cid, int? Version, bool? Checked, string[]? Checkers, string? Why);

    private static bool IsImporter(Ctx c, Procedure p) => IsMe(c, p.Author) || Same(p.CreatedBy, c.Email);
    private static ProcGateDoc? MyGate(Ctx c, Procedure p) => p.Gates.FirstOrDefault(g => g.Kind == "person" && Same(g.Email, c.Email));
    private static bool CanCheck(Ctx c, Procedure p) => p.Status == "waiting_for_checks" && c.Docs && MyGate(c, p) is { State: "pending" };

    private static void MapGates(RouteGroupBuilder g)
    {
        g.MapPost("/{id}/gates", (string ws, string id, GateBody req, MongoStore db, AccessService access, HttpContext http) => GatesAsync(ws, id, req, db, access, http));
    }

    private static object GateAns(Ctx c, Procedure p, int need) => new { status = p.Status, version = p.Version, gates = GatesJson(c, p, need) };

    private static object GatesJson(Ctx c, Procedure p, int need) => new
    {
        gates = p.Gates.Select(x => new { kind = x.Kind, name = x.Name, email = x.Email, state = x.State, at = x.At == null ? null : Utc(x.At) }),
        problem = p.Problem == null ? null : new { by = new { name = p.Problem.Name, email = p.Problem.Email }, text = p.Problem.Text, at = Utc(p.Problem.At) },
        checkers = need, canCheck = CanCheck(c, p),
        approvedOn = p.ApprovedOn.Length > 0 ? p.ApprovedOn : null, approvedBy = p.ApprovedBy.Select(Person), nextReview = p.NextReview.Length > 0 ? p.NextReview : null,
    };

    /// <summary>live now: the approved procedure it revises, and any older approved procedure with the same document number, are superseded by it</summary>
    /// <summary>the older approved revisions are superseded once a new one goes live; answers with them (for the "now live" notice)</summary>
    private static async Task<List<Procedure>> SupersedeOlderAsync(MongoStore db, Procedure p, DateTime now)
    {
        if (p.Status != "approved" || (p.Code.Length == 0 && p.RevOf.Length == 0)) return new();
        var F = Builders<Procedure>.Filter;
        var which = p.Code.Length > 0 ? F.Eq(x => x.Code, p.Code) : F.Eq(x => x.Id, p.RevOf);
        if (p.Code.Length > 0 && p.RevOf.Length > 0) which |= F.Eq(x => x.Id, p.RevOf);
        var old = await db.Procedures.Find(F.Eq(x => x.WorkspaceId, p.WorkspaceId) & which & F.Ne(x => x.Id, p.Id) & F.Eq(x => x.Status, "approved") & F.Eq(x => x.Deleted, false)).ToListAsync();
        foreach (var o in old)
            await db.Procedures.UpdateOneAsync(x => x.Id == o.Id && x.Status == "approved", Builders<Procedure>.Update.Set(x => x.Status, "superseded").Set(x => x.StatusAt, now));
        if (old.Count == 0) return old;
        p.PrevRev = old.OrderByDescending(o => o.StatusAt).First().Rev;
        await db.Procedures.UpdateOneAsync(x => x.Id == p.Id, Builders<Procedure>.Update.Set(x => x.PrevRev, p.PrevRev));
        return old;
    }

    /// <summary>approved on the date written on the signed document; the next review counts from that date</summary>
    private static void GoLive(Procedure p, DateTime now)
    {
        p.Status = "approved"; p.StatusAt = now; p.Checker = null; p.Problem = null;
        var on = DateTime.TryParseExact(p.ApprovedOn, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : now;
        if (p.ApprovedOn.Length == 0) p.ApprovedOn = now.ToString("yyyy-MM-dd");
        var next = on.AddMonths(ReviewMonthsOf(p.Type));
        p.NextReview = (next < now ? now : next).ToString("yyyy-MM-dd");
    }

    private static async Task<IResult> GatesAsync(string ws, string id, GateBody req, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
        var act = Clean(req.Act, 20); if (act is not ("publish" or "confirm" or "problem")) return Bad("Unknown action.");
        var cid = Clean(req.Cid, 100);
        var rules = await RulesOfAsync(db, c.Ws);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            if (p.Route != "approved") return Conflict("Only an imported approved document has check gates.");
            object GateAns(Ctx c, Procedure p) => ProcedureEndpoints.GateAns(c, p, CheckersFor(rules, p.Type));
            var now = DateTime.UtcNow; var detail = ""; var log = act;
            if (act == "publish")
            {
                if (cid.Length > 0 && p.SendCid == cid && p.Status != "draft") return Results.Ok(GateAns(c, p)); // the same request twice
                if (p.Status != "draft") return Conflict(p.Status == "waiting_for_checks" ? "It has already been published for checks." : "It isn't a draft.");
                if (!CanEdit(c, p)) return No($"Only {p.Author?.Name ?? "its importer"} can do this.");
                if (req.Version is { } v && v != p.Version) return Conflict("The procedure changed since you opened it. Reload it and try again.");
                {
                    if (p.Steps.Count == 0) return Bad("The procedure has no steps.");
                    // a step still flagged from the import is a reminder in the publish dialog, never a block (brief section 5, gap 6)
                    if (p.Steps.FirstOrDefault(s => s.Text.Trim().Length == 0) is { } empty) return Bad($"Step {(empty.No.Length > 0 ? empty.No : empty.Ref)} has no wording yet.");
                    if (req.Checked != true) return Bad("Tick that you checked every step against the signed document.");
                    var need = CheckersFor(rules, p.Type);
                    var names = (req.Checkers ?? Array.Empty<string>()).Where(x => x != null).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                    if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count) return Bad("Each checker must be a different person.");
                    // a checker is optional (29 Dec): with none it goes live straight away; the company's number is the most that can be asked
                    if (names.Count > Math.Max(need, 1)) return Bad(Math.Max(need, 1) == 1 ? "Choose at most one person to check it." : $"Choose at most {need} people to check it.");
                    var members = await MembersAsync(db, ws);
                    var who = new List<ProcPersonDoc>();
                    foreach (var e in names)
                    {
                        var m = members.FirstOrDefault(x => Same(x.Email, e)); if (m == null) return Bad("A checker isn't a member of this workspace.");
                        if (Same(m.Email, p.Author?.Email) || Same(m.Email, p.CreatedBy) || Same(m.Email, c.Email)) return Bad("The importer can't also check it.");
                        if (!m.Review && !m.Approve) return Bad($"{m.Name} can't check procedures in this workspace.");
                        who.Add(new ProcPersonDoc { Name = m.Name, Email = m.Email, Pos = m.Pos });
                    }
                    p.Gates = new List<ProcGateDoc> { new() { Kind = "importer", Name = c.Name, Email = c.Email, State = "confirmed", At = now } };
                    p.Gates.AddRange(who.Select(w => new ProcGateDoc { Kind = "person", Name = w.Name, Email = w.Email, State = "pending" }));
                    p.Problem = null; p.SendCid = cid;
                    // the uploaded document is the signed copy when it is a PDF (brief 9.4c: kept automatically, no field)
                    if (p.SignedPdf.Length == 0 && p.SourceFile.Length > 0 && await db.Files.Find(x => x.Id == p.SourceFile).Project(x => x.ContentType).FirstOrDefaultAsync() == "application/pdf")
                        p.SignedPdf = p.SourceFile;
                    if (who.Count == 0) { GoLive(p, now); log = "approved"; detail = "no other checks"; }
                    else { p.Status = "waiting_for_checks"; p.StatusAt = now; p.Checker = who[0]; detail = string.Join(", ", who.Select(w => w.Name)); }
                }
            }
            else
            {
                if (p.Status != "waiting_for_checks")
                {
                    if (MyGate(c, p) is { State: "confirmed" } && act == "confirm") return Results.Ok(GateAns(c, p)); // the same request twice
                    return Conflict(p.Status == "approved" ? "It has already gone live." : p.Status == "draft" ? "It has gone back to the importer." : "It isn't waiting for checks.");
                }
                var mine = MyGate(c, p); if (mine == null || !c.Docs) return No("Only its checkers can do this.");
                if (mine.State == "confirmed") return act == "confirm" ? Results.Ok(GateAns(c, p)) : Conflict("You have already confirmed it.");
                if (act == "confirm")
                {
                    mine.State = "confirmed"; mine.At = now;
                    var next = p.Gates.FirstOrDefault(x => x.Kind == "person" && x.State == "pending");
                    if (next == null) { GoLive(p, now); log = "approved"; detail = "checks done"; }
                    else { p.Checker = new ProcPersonDoc { Name = next.Name, Email = next.Email }; detail = $"waiting for {next.Name}"; }
                }
                else
                {
                    var why = Clean(req.Why, MaxReason); if (why.Length == 0) return Bad("Say what doesn't match the signed document.");
                    p.Problem = new ProcProblemDoc { Name = c.Name, Email = c.Email, Text = why, At = now };
                    p.Status = "draft"; p.StatusAt = now; p.Checker = null; p.Gates = new();
                    detail = why;
                }
            }
            var ver = p.Version; var was = act == "publish" ? "draft" : "waiting_for_checks";
            var F = Builders<Procedure>.Filter;
            var filter = F.Eq(x => x.Id, p.Id) & F.Eq(x => x.Status, was) & (ver == 0 ? F.Or(F.Eq("version", 0), F.Exists("version", false)) : F.Eq(x => x.Version, ver));
            var up = Builders<Procedure>.Update.Set(x => x.Status, p.Status).Set(x => x.StatusAt, p.StatusAt)
                .Set(x => x.Gates, p.Gates).Set(x => x.Problem, p.Problem).Set(x => x.Checker, p.Checker).Set(x => x.SendCid, p.SendCid).Set(x => x.SignedPdf, p.SignedPdf)
                .Set(x => x.ApprovedOn, p.ApprovedOn).Set(x => x.NextReview, p.NextReview).Set(x => x.Version, ver + 1);
            var res = await db.Procedures.UpdateOneAsync(filter, up);
            if (res.MatchedCount == 0)
            {
                if (act == "publish") return Conflict("The procedure changed since you opened it. Reload it and try again.");
                continue; // another checker acted at the same moment: read again and retry
            }
            p.Version = ver + 1;
            var olds = await SupersedeOlderAsync(db, p, now);
            await LogAsync(db, c, p, "", log, "", cid, detail);
            await access.AuditAsync(http.User, ws, "proc.gates." + act, $"{p.Id}: {p.Title}");
            if (p.Status == "approved") await LiveNoticeAsync(db, access, p, olds, c.Me);
            return Results.Ok(GateAns(c, p));
        }
        return Conflict("Others are working on it right now. Try again.");
    }
}
