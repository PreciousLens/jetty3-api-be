using System.Security.Cryptography;
using System.Text;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>The technical review (AI; brief 9.4a check 4, build note "behind an interface and a feature flag"). It runs only when
/// the server has the AI service's key (TechHost) and the company has switched it on in Company rules. The author attaches the
/// files of the supporting documents (P&amp;IDs, cause and effect charts, vendor manuals); the review reads them with the draft and
/// answers with findings that each cite their source. Nothing changes the procedure until the author accepts a finding on the
/// check page. Every run is logged in procTechRuns: who ran it, on which version, each document read (with its sha256), the
/// prompt version, the model and its whole answer.
///   GET  /{id}/tech        the documents, whether it can run, and the latest run
///   PUT  /{id}/tech/files  attach a file to a supporting document line, or take it off
///   POST /{id}/tech/run    run it (in the background: the page asks GET until it has finished)</summary>
public static partial class ProcedureEndpoints
{
    public record TechFileBody(string? Text, string? FileId);

    private static readonly string[] TechTypes = { "application/pdf", "image/png", "image/jpeg", "image/gif", "image/webp", "text/plain", "text/csv" };
    private const long TechImageMax = 5L * 1024 * 1024, TechTotalMax = 20L * 1024 * 1024;
    private static readonly TimeSpan TechTimeout = TimeSpan.FromMinutes(8);

    private static bool TechOn(TechHost tech, ProcCheckRules? r) => tech.Available && r?.Tech == true;
    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static void MapTech(RouteGroupBuilder g)
    {
        g.MapGet("/{id}/tech", async (string ws, string id, MongoStore db, AccessService access, TechHost tech, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            if (!c.Docs) return No("The technical review is for people who write procedures.");
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(await TechJsonAsync(db, c, p, tech));
        });

        g.MapPut("/{id}/tech/files", async (string ws, string id, TechFileBody req, MongoStore db, AccessService access, TechHost tech, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            if (!CanEdit(c, p)) return No($"Only {p.Author?.Name ?? "its author"} can change this draft.");
            var text = Clean(req.Text, 500);
            if (!(p.Overview?.References ?? new()).Any(r => RefLine(r) == text)) return Conflict("That supporting document isn't in the procedure any more. The page has been refreshed.");
            var files = (p.RefFiles ?? new()).Where(f => f.Text != text).ToList();
            var fid = Clean(req.FileId, 100);
            if (fid.Length > 0)
            {
                var f = await db.Files.Find(x => x.Id == fid).Project(x => new DryFile { Id = x.Id, Name = x.FileName, Type = x.ContentType, Size = x.Size }).FirstOrDefaultAsync();
                if (f == null) return Bad("That file isn't here. Upload it again.");
                files.Add(new ProcRefFileDoc { Text = text, File = f });
            }
            var res = await db.Procedures.UpdateOneAsync(x => x.Id == p.Id && x.Status == "draft", Builders<Procedure>.Update.Set(x => x.RefFiles, files));
            if (res.MatchedCount == 0) return Conflict("It isn't a draft any more.");
            p.RefFiles = files;
            return Results.Ok(await TechJsonAsync(db, c, p, tech));
        });

        g.MapPost("/{id}/tech/run", async (string ws, string id, MongoStore db, AccessService access, TechHost tech, HttpContext http, ILoggerFactory logs) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            if (!CanEdit(c, p)) return No($"Only {p.Author?.Name ?? "its author"} can run the technical review on this draft.");
            if (!TechOn(tech, await RulesOfAsync(db, c.Ws)) || tech.Reviewer is not { } reviewer) return No("The technical review is switched off for your company.");
            // one at a time per procedure: a run still going is given back instead of starting another
            var since = DateTime.UtcNow - TechTimeout - TimeSpan.FromMinutes(1);
            if (await db.ProcTechRuns.Find(x => x.ProcedureId == p.Id && x.State == "running" && x.At > since).AnyAsync())
                return Results.Ok(await TechJsonAsync(db, c, p, tech));

            var (docs, read) = await TechDocsAsync(db, p);
            if (!read.Any(d => d.Read)) return Bad("Attach at least one supporting document first. The review checks the steps against them.");
            var text = TechText(p, docs);
            var run = new ProcTechRun
            {
                WorkspaceId = c.Ws, ProcedureId = p.Id, Rev = p.Rev, Version = p.Version, By = new ProcPersonDoc { Name = c.Name, Email = c.Email },
                Reviewer = reviewer.Name, PromptVersion = TechPrompt.Version, Docs = read, ProcSha = Sha(Encoding.UTF8.GetBytes(text)),
            };
            await db.ProcTechRuns.InsertOneAsync(run);
            var log = logs.CreateLogger("TechReview");
            var steps = p.Steps.ToList(); var secs = p.Sections.ToList();
            _ = Task.Run(async () =>
            {
                var U = Builders<ProcTechRun>.Update;
                try
                {
                    using var cts = new CancellationTokenSource(TechTimeout);
                    var o = await reviewer.ReviewAsync(new TechInput(text, docs), cts.Token);
                    var found = o.Findings.Select(f => new ProcTechFindingDoc
                    {
                        Step = f.Step, At = TechAt(steps, secs, f.Step), Kind = f.Kind, Title = Clean(f.Title, 200), Why = Clean(f.Why, 1000),
                        Source = Clean(f.Source, 300), Fix = Clean(f.Fix, 1000), Add = Clean(f.Add, 1000),
                    }).ToList();
                    await db.ProcTechRuns.UpdateOneAsync(x => x.Id == run.Id, U.Set(x => x.State, "done").Set(x => x.DoneAt, DateTime.UtcNow).Set(x => x.Model, o.Model)
                        .Set(x => x.Output, o.Raw).Set(x => x.Findings, found).Set(x => x.StopReason, o.StopReason).Set(x => x.InTok, o.InTok).Set(x => x.OutTok, o.OutTok));
                }
                catch (Exception e)
                {
                    var t = e as TechReviewException;
                    var msg = t?.Message ?? (e is OperationCanceledException ? "The review took too long. Try again." : "The AI service couldn't be reached. Try again later.");
                    log.LogWarning("technical review {Run} failed: {Kind}", run.Id, e.GetType().Name); // never the content or the key
                    await db.ProcTechRuns.UpdateOneAsync(x => x.Id == run.Id, U.Set(x => x.State, "failed").Set(x => x.DoneAt, DateTime.UtcNow).Set(x => x.Error, msg)
                        .Set(x => x.Output, t?.Raw ?? "").Set(x => x.Model, t?.Model ?? "").Set(x => x.StopReason, t?.Stop ?? e.GetType().Name).Set(x => x.InTok, t?.InTok ?? 0).Set(x => x.OutTok, t?.OutTok ?? 0));
                }
            });
            return Results.Ok(await TechJsonAsync(db, c, p, tech));
        });
    }

    /// <summary>the files attached to the supporting documents, as the review sends them, and how each was (or wasn't) read</summary>
    private static async Task<(List<TechDoc> docs, List<ProcTechReadDoc> read)> TechDocsAsync(MongoStore db, Procedure p)
    {
        var docs = new List<TechDoc>(); var read = new List<ProcTechReadDoc>(); long total = 0;
        foreach (var r in (p.Overview?.References ?? new()).Select(RefLine).Where(x => x.Length > 0).Distinct())
        {
            var rf = (p.RefFiles ?? new()).FirstOrDefault(f => f.Text == r);
            var d = new ProcTechReadDoc { Text = r };
            read.Add(d);
            if (rf == null) { d.Why = "No file attached"; continue; }
            d.FileId = rf.File.Id; d.Name = rf.File.Name; d.Type = rf.File.Type; d.Size = rf.File.Size;
            var type = rf.File.Type.Split(';')[0].Trim().ToLowerInvariant();
            if (!TechTypes.Contains(type)) { d.Why = "The review can't read this kind of file. Attach it as a PDF."; continue; }
            var f = await db.Files.Find(x => x.Id == rf.File.Id).FirstOrDefaultAsync();
            if (f == null) { d.Why = "The file isn't here any more. Attach it again."; continue; }
            if (type.StartsWith("image/") && f.Data.Length > TechImageMax) { d.Why = "The picture is over 5 MB."; continue; }
            if (total + f.Data.Length > TechTotalMax) { d.Why = "Over the 20 MB the review reads at once."; continue; }
            total += f.Data.Length; d.Sha256 = Sha(f.Data); d.Read = true;
            docs.Add(type.StartsWith("text/") ? new TechDoc(r, type, null, Encoding.UTF8.GetString(f.Data)) : new TechDoc(r, type, f.Data, null));
        }
        return (docs, read);
    }

    /// <summary>the draft written out for the review: overview, supporting documents, then each section's steps by their stored
    /// number ("[4.3.5]"), with who does it, warnings, readings and tables</summary>
    private static string TechText(Procedure p, List<TechDoc> docs)
    {
        var o = p.Overview ?? new ProcOverviewDoc(); var b = new StringBuilder();
        b.AppendLine($"{p.Code} {p.Title}".Trim()); if (p.Type.Length > 0) b.AppendLine($"Type: {p.Type}");
        void List(string h, IEnumerable<string> xs) { var l = xs.Where(x => !string.IsNullOrWhiteSpace(x)).ToList(); if (l.Count == 0) return; b.AppendLine(h + ":"); foreach (var x in l) b.AppendLine("- " + x); }
        if (o.Summary.Length > 0) b.AppendLine("Description: " + o.Summary);
        List("Purpose", o.Purpose); List("Before you start", o.Prerequisites);
        if (o.Start.Length > 0) b.AppendLine("Start condition: " + o.Start);
        if (o.End.Length > 0) b.AppendLine("End condition: " + o.End);
        List("Hazards and controls", o.Hazards.Select(HazLine));
        if (o.Ppe.Length > 0) b.AppendLine("PPE: " + o.Ppe);
        List("Supporting documents", o.References.Select(RefLine).Select(r => docs.Any(d => d.Title == r) ? r + " (attached)" : r + " (not attached)"));
        b.AppendLine();
        foreach (var s in p.Sections)
        {
            b.AppendLine($"Section {s.Key} {s.Title}");
            List("Initial conditions", s.Init ?? new());
            foreach (var x in p.Steps.Where(x => x.Section == s.Key))
            {
                foreach (var n in x.Notes ?? new()) b.AppendLine($"  {n.K.ToUpperInvariant()}: {n.T}");
                if (x.Caution.Length > 0 && x.Notes == null) b.AppendLine($"  CAUTION: {x.Caution}");
                var who = string.Join(", ", (x.Roles is { Count: > 0 } rl ? rl : new List<string> { x.Role }).Select(r => r == "super" && x.Other.Length > 0 ? x.Other : r));
                b.AppendLine($"[{x.Ref}] ({who}) {x.Text}");
                if (x.Info.Length > 0) b.AppendLine($"    Info: {x.Info}");
                if (x.Reading is { } rd) b.AppendLine($"    Reading: {rd.Label} {(rd.NoMin ? "" : rd.Min.ToString())}–{(rd.NoMax ? "" : rd.Max.ToString())} {rd.Unit}".TrimEnd());
                if (x.HoldPoint) b.AppendLine("    Hold point");
                foreach (var row in x.Table ?? new()) b.AppendLine("    | " + string.Join(" | ", row) + " |");
            }
            List("Final conditions", s.Fin ?? new());
            b.AppendLine();
        }
        return b.ToString();
    }

    /// <summary>where a finding points: the step or section with that number, else the overview</summary>
    private static string TechAt(List<ProcStepDoc> steps, List<ProcSectionDoc> secs, string step) =>
        steps.FirstOrDefault(s => s.Ref == step) is { } st ? StepId(st) : secs.FirstOrDefault(s => s.Key == step) is { } sc ? SecId(sc) : "ov";

    private static async Task<object> TechJsonAsync(MongoStore db, Ctx c, Procedure p, TechHost tech)
    {
        var rules = await RulesOfAsync(db, c.Ws);
        var refs = (p.Overview?.References ?? new()).Select(RefLine).Where(x => x.Length > 0).Distinct().ToList();
        var run = await db.ProcTechRuns.Find(x => x.ProcedureId == p.Id).SortByDescending(x => x.At).FirstOrDefaultAsync();
        // a run whose server stopped before it finished is shown as failed
        if (run is { State: "running" } && run.At < DateTime.UtcNow - TechTimeout - TimeSpan.FromMinutes(1)) { run.State = "failed"; run.Error = "The review didn't finish. Try again."; }
        return new
        {
            available = tech.Available, on = TechOn(tech, rules), canRun = CanEdit(c, p) && TechOn(tech, rules),
            docs = refs.Select(r => new
            {
                text = r,
                file = (p.RefFiles ?? new()).FirstOrDefault(f => f.Text == r) is { } f ? FileJson(f.File) : null,
            }),
            run = run == null ? null : new
            {
                id = run.Id, state = run.State, at = Utc(run.At), doneAt = run.DoneAt == null ? null : Utc(run.DoneAt), by = Person(run.By),
                version = run.Version, stale = run.Version != p.Version, error = run.Error.Length > 0 ? run.Error : null,
                read = run.Docs.Select(d => new { text = d.Text, read = d.Read, why = d.Why.Length > 0 ? d.Why : null }),
                findings = run.State != "done" ? null : run.Findings.Select(f => new
                {
                    key = "tech:" + Sha(Encoding.UTF8.GetBytes($"{f.Step}|{f.Title}|{f.Source}"))[..16],
                    at = f.At, step = f.Step, kind = f.Kind, title = f.Title, why = f.Why, source = f.Source,
                    fix = f.Fix.Length > 0 ? f.Fix : null, add = f.Add.Length > 0 ? f.Add : null,
                }),
            },
        };
    }
}
