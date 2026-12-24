using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Company procedure rules for the checker (build step o, brief 9.4a, screen 59). GET /check-rules gives the
/// workspace's rules (each rule on or off and its importance, the defined action verbs, the vague words, the word limit)
/// and whether the technical review is switched on. PUT /check-rules changes them: people who own procedures only. Every
/// change is logged (who, when, what changed). The checker itself runs in the browser; the rules only tune it.
/// The technical review (AI) is not built here: it stays switched off (TechReviewOn) until the company decides to use an
/// outside AI service, which sends procedure content out and needs its own agreement and key.</summary>
public static partial class ProcedureEndpoints
{
    public record RulesBody(Dictionary<string, bool>? On, Dictionary<string, string>? Level, string[]? Verbs, string[]? Vague, int? MaxWords);

    private static readonly string[] RuleKeys = { "headings", "steady", "verb", "oneAction", "vague", "short", "warnAction", "values", "valves", "warnHold" };
    private static readonly string[] RuleLevels = { "important", "recommended", "advice" };
    /// <summary>the technical review (AI) is off; switching it on is a decision for the company, not a setting here</summary>
    private const bool TechReviewOn = false;

    private static void MapRules(RouteGroupBuilder g)
    {
        g.MapGet("/check-rules", async (string ws, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            if (!c.Docs) return No("Company rules are for people who write procedures.");
            http.Response.Headers["Cache-Control"] = "no-store";
            var r = await db.ProcCheckRules.Find(x => x.Id == c.Ws).FirstOrDefaultAsync();
            return Results.Ok(RulesJson(c, r));
        });
        g.MapPut("/check-rules", async (string ws, RulesBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            if (!c.Can("own")) return No("Only people who own procedures can change the company rules.");
            var old = await db.ProcCheckRules.Find(x => x.Id == c.Ws).FirstOrDefaultAsync() ?? new ProcCheckRules { Id = c.Ws };
            List<string> Words(string[]? xs, int len) => (xs ?? Array.Empty<string>()).Where(x => x != null).Select(x => Clean(x, len)).Where(x => x.Length > 0)
                .GroupBy(x => x.ToLowerInvariant()).Select(g => g.First()).Take(200).ToList();
            var nu = new ProcCheckRules
            {
                Id = c.Ws,
                On = (req.On ?? new()).Where(kv => RuleKeys.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value),
                Level = (req.Level ?? new()).Where(kv => RuleKeys.Contains(kv.Key) && RuleLevels.Contains(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value),
                Verbs = Words(req.Verbs, 40), Vague = Words(req.Vague, 40),
                MaxWords = req.MaxWords is { } mw && mw >= 5 && mw <= 60 ? mw : 20,
                Log = old.Log,
            };
            var what = RulesDiff(old, nu);
            if (what.Count == 0) return Results.Ok(RulesJson(c, old));
            nu.Log = old.Log.Append(new ProcRulesLogDoc { Name = c.Name, Email = c.Email, At = DateTime.UtcNow, What = string.Join("; ", what) }).TakeLast(200).ToList();
            await db.ProcCheckRules.ReplaceOneAsync(x => x.Id == c.Ws, nu, new ReplaceOptions { IsUpsert = true });
            return Results.Ok(RulesJson(c, nu));
        });
    }

    private static object RulesJson(Ctx c, ProcCheckRules? r) => new
    {
        rules = r == null ? null : new { on = r.On, level = r.Level, verbs = r.Verbs, vague = r.Vague, maxWords = r.MaxWords },
        canEdit = c.Can("own"), tech = TechReviewOn,
        log = (r?.Log ?? new()).AsEnumerable().Reverse().Take(20).Select(x => new { by = new { name = x.Name, email = x.Email }, at = Utc(x.At), what = x.What }),
    };

    /// <summary>what changed, in words, for the log</summary>
    private static List<string> RulesDiff(ProcCheckRules a, ProcCheckRules b)
    {
        var w = new List<string>();
        foreach (var k in RuleKeys)
        {
            bool ao = !a.On.TryGetValue(k, out var x) || x, bo = !b.On.TryGetValue(k, out var y) || y;
            if (ao != bo) w.Add($"{k} {(bo ? "on" : "off")}");
            var al = a.Level.GetValueOrDefault(k, ""); var bl = b.Level.GetValueOrDefault(k, "");
            if (al != bl) w.Add($"{k} {(bl.Length > 0 ? bl : "default importance")}");
        }
        void Lists(string name, List<string> p, List<string> q)
        {
            var add = q.Where(z => !p.Contains(z, StringComparer.OrdinalIgnoreCase)).ToList(); var del = p.Where(z => !q.Contains(z, StringComparer.OrdinalIgnoreCase)).ToList();
            if (add.Count > 0) w.Add($"{name} added: {string.Join(", ", add)}");
            if (del.Count > 0) w.Add($"{name} removed: {string.Join(", ", del)}");
        }
        Lists("verbs", a.Verbs, b.Verbs); Lists("vague words", a.Vague, b.Vague);
        if (a.MaxWords != b.MaxWords) w.Add($"word limit {b.MaxWords}");
        return w;
    }
}
