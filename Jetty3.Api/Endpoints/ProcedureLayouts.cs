using System.Text.RegularExpressions;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Remembered import layouts (brief 9.4aq d). When a Word document is imported, the app remembers how a document laid
/// out that way was read: the step table's header row and which column is the step number, the action, the information,
/// the action party and the sign-off; which front-page label holds the title, number, revision and approval date; and how
/// sections are numbered. The next document with the same layout (same fingerprint, worked out in the browser from its
/// table header rows and front-page labels) is read the same way. Per company (workspace), automatic, no toggle.
/// Labels only: no step text, no values from the document. GET /import-layouts/{fp}, PUT /import-layouts/{fp}.</summary>
public static partial class ProcedureEndpoints
{
    public record LayoutStepB(string[]? Hdr, int? Sn, int? Act, int? Info, int? Party, int? Sign);
    public record LayoutBody(LayoutStepB? Step, Dictionary<string, string>? Fields, string? Num);

    private static readonly Regex LayoutFp = new("^[a-f0-9]{32}$", RegexOptions.Compiled);
    private static readonly string[] LayoutFields = { "title", "code", "rev", "approvedOn" };
    private const int MaxLayouts = 200, MaxLayoutCols = 12;

    private static object LayoutJson(ProcLayout l) => new
    {
        fp = l.Fp,
        step = l.Step == null ? null : new { hdr = l.Step.Hdr, sn = l.Step.Sn, act = l.Step.Act, info = l.Step.Info, party = l.Step.Party, sign = l.Step.Sign },
        fields = l.Fields, num = l.Num, uses = l.Uses,
    };

    private static void MapLayouts(RouteGroupBuilder g)
    {
        g.MapGet("/import-layouts/{fp}", async (string ws, string fp, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            if (!c.Can("write")) return No("You can't import procedures in this workspace.");
            if (!LayoutFp.IsMatch(fp)) return Bad("Unknown layout");
            http.Response.Headers["Cache-Control"] = "no-store";
            var l = await db.ProcLayouts.Find(x => x.Id == ProcLayout.Key(c.Ws, fp)).FirstOrDefaultAsync();
            return Results.Ok(new { layout = l == null ? null : LayoutJson(l) });
        });

        g.MapPut("/import-layouts/{fp}", async (string ws, string fp, LayoutBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            if (!c.Can("write")) return No("You can't import procedures in this workspace.");
            if (!LayoutFp.IsMatch(fp)) return Bad("Unknown layout");
            ProcLayoutStep? step = null;
            if (req.Step != null)
            {
                var hdr = (req.Step.Hdr ?? Array.Empty<string>()).Take(MaxLayoutCols + 1).Select(h => Clean(h, 60)).ToList();
                if (hdr.Count is < 2 or > MaxLayoutCols) return Bad("A step table header has 2 to 12 columns.");
                int Col(int? i) => i is { } v && v >= 0 && v < hdr.Count ? v : -1;
                step = new ProcLayoutStep { Hdr = hdr, Sn = Col(req.Step.Sn), Act = Col(req.Step.Act), Info = Col(req.Step.Info), Party = Col(req.Step.Party), Sign = Col(req.Step.Sign) };
                if (step.Sn < 0 || step.Act < 0 || step.Sn == step.Act) return Bad("A step table needs its step number and action columns.");
                var used = new[] { step.Sn, step.Act, step.Info, step.Party, step.Sign }.Where(i => i >= 0).ToList();
                if (used.Count != used.Distinct().Count()) return Bad("Two parts of the step can't share a column.");
            }
            var fields = new Dictionary<string, string>();
            foreach (var (k, v) in req.Fields ?? new())
            {
                if (!LayoutFields.Contains(k)) continue;
                var lab = Clean(v, 60); if (lab.Length > 0) fields[k] = lab;
            }
            var num = req.Num is "alpha" or "dec" ? req.Num : "";
            if (step == null && fields.Count == 0) return Bad("Nothing to remember.");
            var id = ProcLayout.Key(c.Ws, fp);
            var old = await db.ProcLayouts.Find(x => x.Id == id).FirstOrDefaultAsync();
            // what this import didn't learn is kept from before (a document read with a step table but no front labels keeps the labels)
            var l = new ProcLayout
            {
                Id = id, Ws = c.Ws, Fp = fp, Step = step ?? old?.Step,
                Fields = old == null ? fields : old.Fields.Where(x => !fields.ContainsKey(x.Key)).Concat(fields).ToDictionary(x => x.Key, x => x.Value),
                Num = num.Length > 0 ? num : old?.Num ?? "", Uses = (old?.Uses ?? 0) + 1, By = c.Email, At = DateTime.UtcNow,
            };
            await db.ProcLayouts.ReplaceOneAsync(x => x.Id == id, l, new ReplaceOptions { IsUpsert = true });
            if (old == null)
            {
                // a company keeps its most recently used layouts
                var all = await db.ProcLayouts.Find(x => x.Ws == c.Ws).SortByDescending(x => x.At).Project(x => x.Id).ToListAsync();
                if (all.Count > MaxLayouts) await db.ProcLayouts.DeleteManyAsync(Builders<ProcLayout>.Filter.In(x => x.Id, all.Skip(MaxLayouts)));
            }
            return Results.Ok(new { layout = LayoutJson(l) });
        });
    }
}
