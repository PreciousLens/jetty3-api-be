using System.Globalization;
using System.Security.Claims;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Notifications (brief 9.4aw). A notice is made here only, on the server, when something happens: never from the browser.
/// Each person it would go to is checked with the same rule as opening the procedure, and the list is filtered again when read,
/// so nobody sees a notice about a procedure they can't open. In-app notices always go; email and Teams messages are only composed,
/// into an outbox where they stay "held", and only when the server's Notify:Channels switch is on (off everywhere until NLNG IT
/// approves them). Nothing here sends email or Teams messages.
/// GET /notices · POST /notices/{nid}/read · POST /notices/read-all · GET /notices/settings · PUT /notices/settings</summary>
public static partial class ProcedureEndpoints
{
    /// <summary>the server's switch for email and Teams (config Notify:Channels, default false)</summary>
    internal static bool NoticeChannels { get; set; }
    private static int _noticeIndexes;
    public record NoticeChanB(bool? Email, bool? Teams);
    public record NoticeSettingsBody(Dictionary<string, NoticeChanB>? Mine, Dictionary<string, NoticeChanB>? Company);

    /// <summary>A notice to each person the event goes to who can open the procedure. Never fails the action that caused it.</summary>
    private static async Task NotifyAsync(MongoStore db, AccessService access, Procedure p, string type, ProcPersonDoc? actor,
        IEnumerable<string>? named = null, string stage = "", string step = "", string reff = "", string runId = "",
        Dictionary<string, string>? extra = null, string? key = null)
    {
        try
        {
            await NoticeIndexesAsync(db);
            var to = ProcNoticeRules.Recipients(type, p, actor?.Email, named);
            if (to.Count == 0) return;
            var P = new Dictionary<string, string> { ["title"] = p.Title, ["code"] = p.Code };
            if (p.Rev.Length > 0) P["rev"] = p.Rev;
            foreach (var kv in extra ?? new()) P[kv.Key] = kv.Value;
            var rules = NoticeChannels ? await RulesOfAsync(db, p.WorkspaceId) : null;
            var now = DateTime.UtcNow;
            foreach (var email in to)
            {
                if (!await CanOpenAsync(db, access, p, email)) continue;
                var n = new ProcNotice
                {
                    Id = "n" + Guid.NewGuid().ToString("N")[..16], WorkspaceId = p.WorkspaceId, To = email, Type = type, ProcedureId = p.Id,
                    Stage = stage, Step = step, Ref = reff, RunId = runId, Actor = ProcNoticeRules.SystemTypes.Contains(type) ? null : actor, P = P, At = now, Key = key,
                };
                try { await db.ProcNotices.InsertOneAsync(n); }
                catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey) { continue; } // a reminder already made
                if (!NoticeChannels || TestAccounts.IsTest(email)) continue; // a test account (§6) gets in-app notices only
                var mine = await db.ProcNoticePrefs.Find(x => x.Id == ProcNoticePrefs.Key(p.WorkspaceId, email)).FirstOrDefaultAsync();
                var (byEmail, byTeams) = ProcNoticeRules.Channels(type, true, rules?.Notices?.GetValueOrDefault(type), mine);
                var text = ProcNoticeRules.Sentence(type, n.Actor?.Name, P, reff);
                // composed and held: there is no sender. Releasing these needs NLNG IT's approval and a sender written for it.
                if (byEmail) await db.ProcNoticeOut.InsertOneAsync(new ProcNoticeOut { Id = n.Id + "e", WorkspaceId = p.WorkspaceId, NoticeId = n.Id, Channel = "email", To = email, Subject = p.Title, Body = text, At = now });
                if (byTeams) await db.ProcNoticeOut.InsertOneAsync(new ProcNoticeOut { Id = n.Id + "t", WorkspaceId = p.WorkspaceId, NoticeId = n.Id, Channel = "teams", To = email, Subject = p.Title, Body = text, At = now });
            }
        }
        catch { /* a notice is never worth failing the action for */ }
    }

    /// <summary>whether this person could open the procedure now: their role in the workspace, the module, and the reading rule</summary>
    private static async Task<bool> CanOpenAsync(MongoStore db, AccessService access, Procedure p, string email)
    {
        // "local" keeps the first-administrator fallback (for Entra sign-ins) from ever applying to someone who isn't signed in
        var who = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("email", email), new Claim("amr_j3", "local") }, "notice"));
        var c = await CtxAsync(db, access, who, p.WorkspaceId);
        return c != null && ProcNoticeRules.CanOpen(c.Docs, p.Status, p.Deleted);
    }

    private static async Task NoticeIndexesAsync(MongoStore db)
    {
        if (Interlocked.Exchange(ref _noticeIndexes, 1) == 1) return;
        try
        {
            var K = Builders<ProcNotice>.IndexKeys;
            await db.ProcNotices.Indexes.CreateOneAsync(new CreateIndexModel<ProcNotice>(K.Ascending(x => x.To).Ascending(x => x.WorkspaceId).Descending(x => x.At)));
            await db.ProcNotices.Indexes.CreateOneAsync(new CreateIndexModel<ProcNotice>(K.Ascending(x => x.To).Ascending(x => x.Key),
                new CreateIndexOptions<ProcNotice> { Unique = true, PartialFilterExpression = Builders<ProcNotice>.Filter.Exists(x => x.Key) }));
        }
        catch { _noticeIndexes = 0; }
    }

    /// <summary>the notices this person may see: procedures they can still open (one read for the page's procedures)</summary>
    private static async Task<List<ProcNotice>> VisibleAsync(MongoStore db, Ctx c, List<ProcNotice> list)
    {
        var ids = list.Select(n => n.ProcedureId).Distinct().ToList();
        var ok = (await db.Procedures.Find(x => ids.Contains(x.Id) && x.WorkspaceId == c.Ws).Project(x => new { x.Id, x.Status, x.Deleted }).ToListAsync())
            .Where(x => ProcNoticeRules.CanOpen(c.Docs, x.Status, x.Deleted)).Select(x => x.Id).ToHashSet();
        return list.Where(n => ok.Contains(n.ProcedureId)).ToList();
    }

    /// <summary>"Rev 2 is now live and replaces Rev 1": to everyone who ran an older revision (its crews and whoever started each run)</summary>
    private static async Task LiveNoticeAsync(MongoStore db, AccessService access, Procedure p, List<Procedure> olds, ProcPersonDoc? actor)
    {
        if (olds.Count == 0) return;
        try
        {
            var ids = olds.Select(o => o.Id).ToList();
            var runs = await db.ProcRuns.Find(x => ids.Contains(x.ProcedureId)).SortByDescending(x => x.StartedAt).Limit(1000)
                .Project(x => new { x.Crew, x.StartedBy }).ToListAsync();
            var who = runs.SelectMany(r => (r.Crew ?? new()).Values.Select(v => v.Email).Append(r.StartedBy?.Email ?? "")).ToList();
            await NotifyAsync(db, access, p, "live", actor, who, stage: "view", extra: new() { ["prevRev"] = p.PrevRev });
        }
        catch { /* never fails the approval */ }
    }

    /// <summary>the people who can be @-mentioned on a procedure in review: its owner, reviewers and approvers</summary>
    private static IEnumerable<ProcPersonDoc> NoticePeople(Procedure p) =>
        new[] { p.Author, p.Owner }.Where(x => x != null).Select(x => x!).Concat(p.Reviewers).Concat(p.Approvers);

    /// <summary>the due date for "Due 3 Jan · 2 days left" (the screen counts the days left when it shows it)</summary>
    private static Dictionary<string, string> DueOf(DateTime? due, DateTime now) => due is { } d
        ? new() { ["due"] = Utc(d), ["days"] = Math.Max(0, (int)Math.Ceiling((d - now).TotalDays)).ToString(CultureInfo.InvariantCulture) }
        : new();

    private static object NoticeJson(ProcNotice n) => new
    {
        id = n.Id, type = n.Type, proc = n.ProcedureId, stage = n.Stage, step = n.Step, @ref = n.Ref, run = n.RunId,
        actor = Person(n.Actor), p = n.P, at = Utc(n.At), read = n.ReadAt != null,
    };

    private static void MapNotices(RouteGroupBuilder g)
    {
        // newest first, a page at a time: ?before=<the last one's time>
        g.MapGet("/notices", async (string ws, string? before, int? limit, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var take = Math.Clamp(limit ?? 20, 1, 50);
            var F = Builders<ProcNotice>.Filter;
            var mine = F.Eq(x => x.To, c.Email) & F.Eq(x => x.WorkspaceId, ws);
            DateTime? cur = DateTime.TryParse(before, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var b) ? b : null;
            var items = new List<ProcNotice>(); var more = false;
            for (var round = 0; round < 5 && items.Count < take; round++)
            {
                var f = cur is { } t ? mine & F.Lt(x => x.At, t) : mine;
                var batch = await db.ProcNotices.Find(f).SortByDescending(x => x.At).Limit(take * 2).ToListAsync();
                if (batch.Count == 0) { more = false; break; }
                cur = batch[^1].At; more = batch.Count == take * 2;
                items.AddRange(await VisibleAsync(db, c, batch));
                if (!more) break;
            }
            if (items.Count > take) { items = items.Take(take).ToList(); more = true; }
            var unread = (await VisibleAsync(db, c, await db.ProcNotices.Find(mine & F.Eq(x => x.ReadAt, null)).SortByDescending(x => x.At).Limit(500).ToListAsync())).Count;
            return Results.Ok(new { items = items.Select(NoticeJson), unread, next = more && items.Count > 0 ? Utc(items[^1].At) : null });
        });

        g.MapPost("/notices/{nid}/read", async (string ws, string nid, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var res = await db.ProcNotices.UpdateOneAsync(x => x.Id == nid && x.To == c.Email && x.WorkspaceId == ws && x.ReadAt == null,
                Builders<ProcNotice>.Update.Set(x => x.ReadAt, DateTime.UtcNow));
            return res.MatchedCount == 0 && !await db.ProcNotices.Find(x => x.Id == nid && x.To == c.Email && x.WorkspaceId == ws).AnyAsync()
                ? Gone("That notification isn't here.") : Results.Ok(new { ok = true });
        });

        g.MapPost("/notices/read-all", async (string ws, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            await db.ProcNotices.UpdateManyAsync(x => x.To == c.Email && x.WorkspaceId == ws && x.ReadAt == null, Builders<ProcNotice>.Update.Set(x => x.ReadAt, DateTime.UtcNow));
            return Results.Ok(new { ok = true });
        });

        g.MapGet("/notices/settings", async (string ws, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            return Results.Ok(await SettingsJsonAsync(db, c));
        });

        // a person's own choices; the company's too for people who own procedures. In-app can't be turned off.
        g.MapPut("/notices/settings", async (string ws, NoticeSettingsBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            if (req.Company != null && !c.Can("own")) return No("Only people who own procedures can change the company's settings.");
            if (req.Mine != null)
            {
                var id = ProcNoticePrefs.Key(ws, c.Email);
                var old = await db.ProcNoticePrefs.Find(x => x.Id == id).FirstOrDefaultAsync() ?? new ProcNoticePrefs { Id = id };
                foreach (var (k, v) in req.Mine)
                {
                    if (!ProcNoticeRules.Types.Contains(k) || v == null) continue;
                    if (v.Email is { } e) old.Email[k] = e;
                    if (v.Teams is { } t) old.Teams[k] = t;
                }
                await db.ProcNoticePrefs.ReplaceOneAsync(x => x.Id == id, old, new ReplaceOptions { IsUpsert = true });
            }
            if (req.Company != null)
            {
                var rules = await RulesOfAsync(db, ws);
                var cur = rules?.Notices ?? new Dictionary<string, ProcNoticeChanDoc>();
                var what = new List<string>();
                foreach (var (k, v) in req.Company)
                {
                    if (!ProcNoticeRules.Types.Contains(k) || v == null) continue;
                    var was = cur.GetValueOrDefault(k) ?? ProcNoticeRules.Default(k);
                    var now = new ProcNoticeChanDoc { Email = v.Email ?? was.Email, Teams = v.Teams ?? was.Teams };
                    if (now.Email != was.Email) what.Add($"{ProcNoticeRules.Label(k).Event}: email {(now.Email ? "on" : "off")}");
                    if (now.Teams != was.Teams) what.Add($"{ProcNoticeRules.Label(k).Event}: Teams {(now.Teams ? "on" : "off")}");
                    cur[k] = now;
                }
                if (what.Count > 0)
                {
                    var log = new ProcRulesLogDoc { Name = c.Name, Email = c.Email, At = DateTime.UtcNow, What = "Notifications · " + string.Join("; ", what) };
                    await db.ProcCheckRules.UpdateOneAsync(x => x.Id == ws, Builders<ProcCheckRules>.Update.Set(x => x.Notices, cur).Push(x => x.Log, log), new UpdateOptions { IsUpsert = true });
                }
            }
            return Results.Ok(await SettingsJsonAsync(db, c));
        });
    }

    private static async Task<object> SettingsJsonAsync(MongoStore db, Ctx c)
    {
        var rules = await RulesOfAsync(db, c.Ws);
        var mine = await db.ProcNoticePrefs.Find(x => x.Id == ProcNoticePrefs.Key(c.Ws, c.Email)).FirstOrDefaultAsync();
        return new
        {
            // channels: email and Teams can be used at all (the server's switch); until then the screen shows them switched off
            channels = NoticeChannels, canCompany = c.Can("own"),
            events = ProcNoticeRules.Types.Select(t =>
            {
                var co = rules?.Notices?.GetValueOrDefault(t) ?? ProcNoticeRules.Default(t);
                var (le, lw) = ProcNoticeRules.Label(t);
                return new
                {
                    type = t, group = ProcNoticeRules.Group(t), @event = le, who = lw,
                    company = new { email = co.Email, teams = co.Teams },
                    mine = new { email = co.Email && (mine?.Email.TryGetValue(t, out var e) != true || e), teams = co.Teams && (mine?.Teams.TryGetValue(t, out var w) != true || w) },
                };
            }),
        };
    }

    /* ---------- reminders: due in 2 days and overdue (ProcNoticeWorker runs this every hour) ---------- */

    internal static async Task RemindDueAsync(MongoStore db, AccessService access, DateTime now)
    {
        var soon = now.AddDays(2);
        var list = await db.Procedures.Find(x => !x.Deleted && ((x.Status == "in_review" && x.ReviewDue != null && x.ReviewDue <= soon)
            || (x.Status == "awaiting_approval" && x.ApproveDue != null && x.ApproveDue <= soon))).Limit(500).ToListAsync();
        foreach (var p in list)
        {
            var review = p.Status == "in_review";
            var due = (review ? p.ReviewDue : p.ApproveDue)!.Value;
            var late = due < now;
            var type = late ? "overdue" : "due";
            var days = Math.Max(0, (int)Math.Ceiling((due - now).TotalDays));
            var extra = new Dictionary<string, string> { ["due"] = Utc(due), ["days"] = days.ToString(CultureInfo.InvariantCulture), ["what"] = review ? "review" : "approval" };
            // once per person, stage and due date: a new round or a new date reminds again
            await NotifyAsync(db, access, p, type, null, stage: review ? "review" : "approve", extra: extra, key: $"{type}:{p.Id}:{p.Status}:{due:yyyyMMddHH}");
        }
    }
}

/// <summary>Makes the due-soon and overdue reminders every hour. In-app only, like every notice for now.</summary>
public sealed class ProcNoticeWorker(IServiceScopeFactory scopes, ILogger<ProcNoticeWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(1), stop); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await ProcedureEndpoints.RemindDueAsync(scope.ServiceProvider.GetRequiredService<MongoStore>(), scope.ServiceProvider.GetRequiredService<AccessService>(), DateTime.UtcNow);
            }
            catch (Exception e) { log.LogWarning(e, "Procedure reminders failed; trying again in an hour"); }
            try { await Task.Delay(TimeSpan.FromHours(1), stop); } catch (OperationCanceledException) { return; }
        }
    }
}
