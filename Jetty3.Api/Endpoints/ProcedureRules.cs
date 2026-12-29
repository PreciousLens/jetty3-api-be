using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Company procedure rules (build step o, brief 9.4a, 9.4, 9.3, 9.4t, screen 59). GET /check-rules gives the
/// workspace's rules: for the checker, each rule on or off and its importance, the defined action verbs, the vague words and
/// the word limit; the house style, how steps are numbered and the warning label names and meanings; and per procedure
/// type, how many people check an approved import and the default reviewers, approvers and times. PUT /check-rules changes
/// them: people who own procedures only. Every change is logged (who, when, what changed). The checker runs in the browser.
/// The technical review (AI) runs only when the server has the AI service's key and the company has switched it on here (Tech);
/// it sends procedure content and the attached supporting documents out, so it is off until the company decides (ProcedureTech.cs).</summary>
public static partial class ProcedureEndpoints
{
    public record LabelB(string? K, string? Name, string? Means);
    public record TypeDefB(string? Type, int? Checkers, string[]? Reviewers, string[]? Approvers, int? ReviewDays, int? ApproveDays);
    public record RulesBody(Dictionary<string, bool>? On, Dictionary<string, string>? Level, string[]? Verbs, string[]? Vague, int? MaxWords,
        string? Num = null, LabelB[]? Labels = null, TypeDefB[]? Types = null, bool? Tech = null, int? MinorApprovers = null);

    private static readonly string[] RuleKeys = { "headings", "steady", "verb", "oneAction", "vague", "short", "warnAction", "values", "valves", "warnHold" };
    private static readonly string[] RuleLevels = { "important", "recommended", "advice" };
    private static readonly string[] NumStyles = { "dec", "alpha", "chalpha" };
    private static readonly string[] LabelKinds = { "danger", "warning", "caution", "note" };

    private static Task<ProcCheckRules?> RulesOfAsync(MongoStore db, string ws) => db.ProcCheckRules.Find(x => x.Id == ws).FirstOrDefaultAsync()!;

    /// <summary>how many people must check an approved import of this type, besides the importer (0 to 2): the company's
    /// setting for the type, 1 when it has none</summary>
    /// <summary>how many approvers a minor revision needs: the company's setting, 1 to 3, 1 when it has none (never 0: approval can't be turned off)</summary>
    internal static int MinorApproversOf(ProcCheckRules? r) => r is { MinorApprovers: > 0 } ? Math.Clamp(r.MinorApprovers, 1, 3) : 1;

    private static int CheckersFor(ProcCheckRules? r, string type) => r?.Types.FirstOrDefault(t => t.Type == CanonType(type)) is { } t ? Math.Clamp(t.Checkers, 0, 2) : 1;

    private static void MapRules(RouteGroupBuilder g)
    {
        g.MapGet("/check-rules", async (string ws, MongoStore db, AccessService access, TechHost tech, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            if (!c.Docs) return No("Company rules are for people who write procedures.");
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(RulesJson(c, await RulesOfAsync(db, c.Ws), tech));
        });
        g.MapPut("/check-rules", async (string ws, RulesBody req, MongoStore db, AccessService access, TechHost tech, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            if (!c.Can("own")) return No("Only people who own procedures can change the company rules.");
            var old = await RulesOfAsync(db, c.Ws) ?? new ProcCheckRules { Id = c.Ws };
            List<string> Words(string[]? xs, int len) => (xs ?? Array.Empty<string>()).Where(x => x != null).Select(x => Clean(x, len)).Where(x => x.Length > 0)
                .GroupBy(x => x.ToLowerInvariant()).Select(g => g.First()).Take(200).ToList();
            // the house style and the types are kept as they were when an older page doesn't send them
            var labels = old.Labels;
            if (req.Labels != null)
            {
                labels = new();
                foreach (var l in req.Labels.Where(l => l != null))
                {
                    var k = Clean(l.K, 10); if (!LabelKinds.Contains(k) || labels.Any(x => x.K == k)) continue;
                    var name = Clean(l.Name, 30); if (name.Length == 0) return Bad("Give every warning label a name.");
                    labels.Add(new ProcLabelDoc { K = k, Name = name, Means = Clean(l.Means, 120) });
                }
                if (labels.Count > 0 && LabelKinds.Skip(1).Any(k => labels.All(x => x.K != k))) return Bad("Warning, caution and note each need a label.");
                if (labels.GroupBy(x => x.Name.ToLowerInvariant()).Any(g => g.Count() > 1)) return Bad("Two warning labels have the same name.");
            }
            var types = old.Types;
            if (req.Types != null)
            {
                types = new();
                var members = await MembersAsync(db, c.Ws);
                foreach (var t in req.Types.Where(t => t != null))
                {
                    var name = CanonType(Clean(t.Type, 80)); if (!TypeNames.Contains(name) || types.Any(x => x.Type == name)) continue;
                    var (perr, rv, ap) = CheckPeople(members, t.Reviewers, t.Approvers, "", need: false);
                    if (perr != null) return Bad($"{name}: {perr}");
                    types.Add(new ProcTypeDefDoc
                    {
                        Type = name, Checkers = Math.Clamp(t.Checkers ?? 1, 0, 2), Reviewers = rv, Approvers = ap,
                        ReviewDays = Math.Clamp(t.ReviewDays ?? 5, 1, 60), ApproveDays = Math.Clamp(t.ApproveDays ?? 3, 1, 60),
                    });
                }
            }
            var nu = new ProcCheckRules
            {
                Id = c.Ws,
                On = (req.On ?? new()).Where(kv => RuleKeys.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value),
                Level = (req.Level ?? new()).Where(kv => RuleKeys.Contains(kv.Key) && RuleLevels.Contains(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value),
                Verbs = Words(req.Verbs, 40), Vague = Words(req.Vague, 40),
                MaxWords = req.MaxWords is { } mw && mw >= 5 && mw <= 60 ? mw : 20,
                Num = req.Num == null ? old.Num : NumStyles.Contains(req.Num) && req.Num != "dec" ? req.Num : "",
                Labels = labels, Types = types, Log = old.Log,
                // the switch is kept as it was when an older page doesn't send it; it can only be switched on where the server has the key
                Tech = req.Tech == null ? old.Tech : req.Tech.Value && (tech.Available || old.Tech),
                MinorApprovers = req.MinorApprovers == null ? old.MinorApprovers : Math.Clamp(req.MinorApprovers.Value, 1, 3),
                Notices = old.Notices, // the notification channels are set on their own screen (ProcedureNotices.cs)
            };
            var what = RulesDiff(old, nu);
            if (what.Count == 0) return Results.Ok(RulesJson(c, old, tech));
            nu.Log = old.Log.Append(new ProcRulesLogDoc { Name = c.Name, Email = c.Email, At = DateTime.UtcNow, What = string.Join("; ", what) }).TakeLast(200).ToList();
            await db.ProcCheckRules.ReplaceOneAsync(x => x.Id == c.Ws, nu, new ReplaceOptions { IsUpsert = true });
            return Results.Ok(RulesJson(c, nu, tech));
        });
    }

    private static object RulesJson(Ctx c, ProcCheckRules? r, TechHost tech) => new
    {
        rules = r == null ? null : new { on = r.On, level = r.Level, verbs = r.Verbs, vague = r.Vague, maxWords = r.MaxWords },
        house = HouseJson(r),
        types = (r?.Types ?? new()).Select(t => new { type = t.Type, checkers = t.Checkers, reviewers = t.Reviewers.Select(Person), approvers = t.Approvers.Select(Person), reviewDays = t.ReviewDays, approveDays = t.ApproveDays }),
        typeNames = TypeNames, canEdit = c.Can("own"),
        // tech: the review runs; techAvail: the server has the AI service's key; techSet: the company's switch
        tech = TechOn(tech, r), techAvail = tech.Available, techSet = r?.Tech == true,
        minorApprovers = MinorApproversOf(r),
        log = (r?.Log ?? new()).AsEnumerable().Reverse().Take(20).Select(x => new { by = new { name = x.Name, email = x.Email }, at = Utc(x.At), what = x.What }),
    };

    /// <summary>the house style every procedure page uses: how steps are numbered and the warning labels (null = the defaults)</summary>
    private static object HouseJson(ProcCheckRules? r) => new
    {
        num = r is { Num.Length: > 0 } ? r.Num : "dec",
        labels = r is { Labels.Count: > 0 } ? r.Labels.Select(l => new { k = l.K, name = l.Name, means = l.Means }) : null,
    };

    /// <summary>a draft's type defaults for the Send for Review window (brief 9.4t): the company's reviewers, approvers and times for
    /// the type, without the author; null when the company has none for the type</summary>
    private static object? DefaultsJson(ProcCheckRules? r, Procedure p)
    {
        if (r?.Types.FirstOrDefault(t => t.Type == CanonType(p.Type)) is not { } t) return null;
        var me = p.Author?.Email ?? "";
        return new
        {
            type = t.Type, reviewers = t.Reviewers.Where(x => !Same(x.Email, me)).Select(Person), approvers = t.Approvers.Where(x => !Same(x.Email, me)).Select(Person),
            reviewDays = t.ReviewDays, approveDays = t.ApproveDays,
        };
    }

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
        string N(string n) => n switch { "alpha" => "A, A.01", "chalpha" => "4A, 4A.1", _ => "4.1, 4.1.1" };
        if ((a.Num.Length > 0 ? a.Num : "dec") != (b.Num.Length > 0 ? b.Num : "dec")) w.Add($"numbering {N(b.Num)}");
        string L(List<ProcLabelDoc> ls) => ls.Count == 0 ? "Warning, Caution, Note" : string.Join(", ", ls.Select(l => l.Name + (l.Means.Length > 0 ? $" ({l.Means})" : "")));
        if (L(a.Labels) != L(b.Labels)) w.Add($"warning labels {L(b.Labels)}");
        if (a.Tech != b.Tech) w.Add($"technical review (AI) {(b.Tech ? "on" : "off")}");
        if (MinorApproversOf(a) != MinorApproversOf(b)) w.Add($"minor revisions need {MinorApproversOf(b)} approver{(MinorApproversOf(b) == 1 ? "" : "s")}");
        string T(ProcTypeDefDoc t) => $"{t.Checkers} checker{(t.Checkers == 1 ? "" : "s")}; reviewers {string.Join(", ", t.Reviewers.Select(x => x.Name))}; approvers {string.Join(", ", t.Approvers.Select(x => x.Name))}; {t.ReviewDays} and {t.ApproveDays} days";
        foreach (var name in TypeNames)
        {
            var ta = a.Types.FirstOrDefault(t => t.Type == name); var tb = b.Types.FirstOrDefault(t => t.Type == name);
            var sa = ta == null ? "" : T(ta); var sb = tb == null ? "" : T(tb);
            if (sa != sb) w.Add(tb == null ? $"{name} defaults removed" : $"{name}: {sb}");
        }
        return w;
    }
}
