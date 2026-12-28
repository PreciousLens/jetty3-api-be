using System.Text.Json.Nodes;
using System.Threading.Channels;
using Jetty3.Api.Data;
using Microsoft.AspNetCore.DataProtection;
using MongoDB.Driver;

namespace Jetty3.Api.Services;

/// <summary>Saves that may need an email straight away (an action assigned to someone, an action marked done).</summary>
public sealed class NotifyQueue
{
    public sealed record Change(string Ws, string Before, string After, string Actor);
    private readonly Channel<Change> _ch = Channel.CreateBounded<Change>(new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest });
    public void Enqueue(string ws, string before, string after, string actor) => _ch.Writer.TryWrite(new Change(ws, before, after, actor));
    public IAsyncEnumerable<Change> ReadAllAsync(CancellationToken ct) => _ch.Reader.ReadAllAsync(ct);
}

/// <summary>Once a minute: each workspace's Cadence follow-up emails when their time comes (Settings › Workspace › Cadence rules),
/// recorded in state.meta.fuSent; the 07:00 morning nudge and the Monday summary for people who asked for them
/// (Settings › You › Notifications). Nothing is sent, and no run is recorded, until a mail server is configured (Mail:Host).</summary>
public sealed class FollowUpWorker(IServiceProvider sp, IConfiguration cfg, IMailer mail, IDataProtectionProvider dp, ILogger<FollowUpWorker> log) : BackgroundService
{
    private bool _saidOff;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!cfg.GetValue("FollowUps:Enabled", true)) { log.LogInformation("Cadence follow-ups are switched off (FollowUps:Enabled)"); return; }
        await Task.Delay(TimeSpan.FromSeconds(20), ct);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try { await TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogError(e, "Follow-up check failed"); }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (!mail.Enabled)
        {
            if (!_saidOff) { log.LogWarning("Mail:Host is not set: Cadence follow-up emails, nudges and notices are not being sent"); _saidOff = true; }
            return;
        }
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MongoStore>();
        var now = FollowUps.LocalNow(cfg); var today = FollowUps.Dn(DateOnly.FromDateTime(now)); var mins = now.Hour * 60 + now.Minute;
        var prefs = (await db.Prefs.Find(FilterDefinition<UserPref>.Empty).ToListAsync(ct)).ToDictionary(x => x.Email, x => x.Json);
        var appUrl = FollowUps.AppUrl(cfg);
        var docs = new List<WorkspaceDocs.Doc>();
        foreach (var ws in await WorkspaceDocs.IdsAsync(db)) if (await WorkspaceDocs.ReadAsync(db, ws) is { } d) docs.Add(d);

        foreach (var d in docs)
        {
            var r = FollowUps.RulesOf(d.Data);
            var daily = r.Type == "morning" ? "morning" : "evening";
            if (FollowUps.CadenceDay(r, today) && Due(mins, FollowUps.SendAt(r, daily))) await RunAsync(db, d, r, daily, today, prefs, appUrl, ct);
            if (r.Weekly && FollowUps.CkWd(today) == r.WDay && Due(mins, FollowUps.SendAt(r, "weekly"))) await RunAsync(db, d, r, "weekly", today, prefs, appUrl, ct);
            if (FollowUps.CadenceDay(r, today) && Due(mins, 7 * 60)) await NudgesAsync(db, d, today, prefs, appUrl, ct);
        }
        if (FollowUps.CkWd(today) == 0 && Due(mins, 7 * 60)) await WeeklyAsync(db, docs, today, prefs, appUrl, ct);
    }

    /// <summary>The time has come, and it isn't hours late (after a restart nothing goes out in the middle of the night).</summary>
    private static bool Due(int mins, int at) => mins >= at && mins - at <= 240;

    /// <summary>First instance to write the key sends; everyone else skips.</summary>
    private static async Task<bool> ClaimAsync(MongoStore db, string key, CancellationToken ct)
    {
        try { await db.NotifyLog.InsertOneAsync(new NotificationLog { Key = key, SentAt = DateTime.UtcNow }, cancellationToken: ct); return true; }
        catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey) { return false; }
    }

    private async Task RunAsync(MongoStore db, WorkspaceDocs.Doc d, FollowUps.Rules r, string mode, int today, Dictionary<string, string> prefs, string appUrl, CancellationToken ct)
    {
        var iso = FollowUps.Iso(today);
        if ((d.Data["meta"]?["fuSent"] as JsonArray)?.OfType<JsonObject>().Any(x => FollowUps.Str(x["day"]) == iso && FollowUps.Str(x["mode"]) == mode) == true) return;
        if (!await ClaimAsync(db, $"fu|{d.Ws}|{iso}|{mode}", ct)) return;
        var list = new List<(FollowUps.Mail, string)>();
        foreach (var m in FollowUps.People(d.Data, r, mode, today))
        {
            if (m.Email.Length == 0) { list.Add((m, "skipped")); continue; }
            var n = FollowUps.NotifOf(prefs.GetValueOrDefault(m.Email));
            if (!n.Fu || (m.Empty && !n.FuNone)) continue;
            try
            {
                var html = FollowUps.MailHtml(d.Data, m, appUrl, d.Ws, id => FollowUps.Token(dp, d.Ws, id, m.Name, m.Email));
                await mail.SendAsync(m.Email, m.Subject, html, ct);
                list.Add((m, "sent"));
            }
            catch (Exception e) { log.LogError(e, "Follow-up email to {Email} failed", m.Email); list.Add((m, "skipped")); }
        }
        var run = FollowUps.RunRecord(r, mode, today, list);
        await WorkspaceDocs.ChangeAsync(db, d.Ws, o =>
        {
            var meta = o["meta"] as JsonObject ?? new JsonObject(); o["meta"] = meta;
            var sent = meta["fuSent"] as JsonArray ?? new JsonArray(); meta["fuSent"] = sent;
            if (sent.OfType<JsonObject>().Any(x => FollowUps.Str(x["day"]) == iso && FollowUps.Str(x["mode"]) == mode)) return false;
            sent.Add(run.DeepClone()); return true;
        }, "T7 follow-ups");
        log.LogInformation("{Ws}: {Mode} follow-up sent to {N} people", d.Ws, mode, list.Count(x => x.Item2 == "sent"));
    }

    /// <summary>07:00: today's actions, for people who switched on the morning nudge and chose email (Teams and text aren't connected yet).</summary>
    private async Task NudgesAsync(MongoStore db, WorkspaceDocs.Doc d, int today, Dictionary<string, string> prefs, string appUrl, CancellationToken ct)
    {
        var iso = FollowUps.Iso(today); var ws = FollowUps.WsName(d.Data);
        var names = FollowUps.Items(d.Data).Where(it => FollowUps.St(it) != "update").SelectMany(FollowUps.Owners).Distinct();
        foreach (var name in names)
        {
            var email = FollowUps.EmailOf(d.Data, name); if (email.Length == 0) continue;
            var n = FollowUps.NotifOf(prefs.GetValueOrDefault(email));
            if (!n.Nudge || n.Chan != "email") continue;
            var mine = FollowUps.Items(d.Data).Where(it => FollowUps.St(it) != "update" && FollowUps.Owners(it).Contains(name) && FollowUps.Open(it) && FollowUps.Due(it) is { } du && du <= today)
                .OrderBy(FollowUps.Due).ToList();
            if (mine.Count == 0 || !await ClaimAsync(db, $"nudge|{email}|{d.Ws}|{iso}", ct)) continue;
            var body = $"Good morning {FollowUps.Enc(FollowUps.First(name))}. Today on {FollowUps.Enc(ws)}:<ul style=\"padding-left:18px;margin:8px 0\">" +
                string.Concat(mine.Select(it => $"<li style=\"margin:3px 0\">{FollowUps.Enc(FollowUps.Str(it["title"]))}{(FollowUps.Due(it) < today ? $" <span style=\"color:#9a3128\">· was due {FollowUps.FDW(FollowUps.Due(it)!.Value)}</span>" : "")}</li>")) + "</ul>";
            var href = $"{appUrl}/?fu={Uri.EscapeDataString(FollowUps.Token(dp, d.Ws, null, name, email))}&v=mine";
            try { await mail.SendAsync(email, $"{ws}: {mine.Count} action{(mine.Count == 1 ? "" : "s")} today", FollowUps.NoticeHtml($"Today's actions · {FollowUps.FDW(today)}", body, href, "My actions"), ct); }
            catch (Exception e) { log.LogError(e, "Nudge to {Email} failed", email); }
        }
    }

    /// <summary>Mondays 07:00: a summary of each workspace the person has actions in (open, overdue, due this week).</summary>
    private async Task WeeklyAsync(MongoStore db, List<WorkspaceDocs.Doc> docs, int today, Dictionary<string, string> prefs, string appUrl, CancellationToken ct)
    {
        foreach (var (email, json) in prefs)
        {
            if (!FollowUps.NotifOf(json).Weekly) continue;
            var rows = new List<string>();
            foreach (var d in docs)
            {
                var names = FollowUps.NamesOf(d.Data, email, "");
                if (names.Count == 0) continue;
                var mine = FollowUps.Items(d.Data).Where(it => FollowUps.St(it) != "update" && FollowUps.Owners(it).Any(names.Contains) && FollowUps.Open(it)).ToList();
                if (mine.Count == 0) continue;
                var late = mine.Count(it => FollowUps.Due(it) < today); var week = mine.Count(it => FollowUps.Due(it) is { } du && du >= today && du <= today + 6);
                rows.Add($"<tr><td style=\"padding:6px 8px;border-top:1px solid #eef1f4\"><b>{FollowUps.Enc(FollowUps.FullTitle(d.Data))}</b></td><td style=\"padding:6px 8px;border-top:1px solid #eef1f4;text-align:right\">{mine.Count} open</td>" +
                         $"<td style=\"padding:6px 8px;border-top:1px solid #eef1f4;text-align:right;color:{(late > 0 ? "#9a3128" : "#667085")}\">{late} overdue</td><td style=\"padding:6px 8px;border-top:1px solid #eef1f4;text-align:right\">{week} this week</td></tr>");
            }
            if (rows.Count == 0 || !await ClaimAsync(db, $"weekly|{email}|{FollowUps.Iso(today)}", ct)) continue;
            var body = $"Your actions this week:<table role=\"presentation\" cellspacing=\"0\" cellpadding=\"0\" style=\"width:100%;margin-top:8px;font-size:13px\">{string.Concat(rows)}</table>";
            try { await mail.SendAsync(email, $"T7 weekly summary · week of {FollowUps.FD(today)}", FollowUps.NoticeHtml("Weekly summary", body, appUrl, "Open T7"), ct); }
            catch (Exception e) { log.LogError(e, "Weekly summary to {Email} failed", email); }
        }
    }
}

/// <summary>Emails straight after a save: "an action is assigned to me" (to each new owner) and "an action I raised is marked done"
/// (to the person who raised it, so they can confirm it). People choose these in Settings › You › Notifications.</summary>
public sealed class ChangeNotifyWorker(IServiceProvider sp, NotifyQueue queue, IConfiguration cfg, IMailer mail, IDataProtectionProvider dp, ILogger<ChangeNotifyWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach (var c in queue.ReadAllAsync(ct))
        {
            if (!mail.Enabled) continue;
            try { await HandleAsync(c, ct); }
            catch (Exception e) { log.LogError(e, "Change notification failed"); }
        }
    }

    private async Task HandleAsync(NotifyQueue.Change c, CancellationToken ct)
    {
        if (JsonNode.Parse(c.Before) is not JsonObject before || JsonNode.Parse(c.After) is not JsonObject after) return;
        var old = FollowUps.Items(before).GroupBy(x => FollowUps.Str(x["id"])).ToDictionary(g => g.Key, g => g.First());
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MongoStore>();
        var prefs = (await db.Prefs.Find(FilterDefinition<UserPref>.Empty).ToListAsync(ct)).ToDictionary(x => x.Email, x => x.Json);
        var actorName = PersonName.Clean((await db.Users.Find(x => x.Email == c.Actor).FirstOrDefaultAsync(ct))?.DisplayName);
        var who = string.IsNullOrWhiteSpace(actorName) ? (c.Actor.Contains('@') ? AccessNames.FromEmail(c.Actor) : c.Actor) : actorName;
        var appUrl = FollowUps.AppUrl(cfg); var ws = FollowUps.WsName(after);
        // the owner's link opens the action's page without signing in; the raiser's (not an owner) opens the board after sign-in
        string Href(string id, string name, string email) => $"{appUrl}/?fu={Uri.EscapeDataString(FollowUps.Token(dp, c.Ws, id, name, email))}&v=act";
        string BoardHref(string id, string name) => $"{appUrl}/?fu={Uri.EscapeDataString(FollowUps.Token(dp, c.Ws, id, name))}&v=board";

        foreach (var it in FollowUps.Items(after))
        {
            var id = FollowUps.Str(it["id"]); if (id.Length == 0 || FollowUps.Str(it["title"]).Trim().Length == 0) continue;
            old.TryGetValue(id, out var was);
            var title = FollowUps.Str(it["title"]);
            // newly assigned
            var before0 = was == null ? [] : FollowUps.Owners(was);
            foreach (var name in FollowUps.Owners(it).Except(before0))
            {
                var email = FollowUps.EmailOf(after, name);
                if (email.Length == 0 || email == c.Actor || !FollowUps.NotifOf(prefs.GetValueOrDefault(email)).Assign || !FollowUps.Live(it)) continue;
                var due = FollowUps.Due(it);
                var body = $"{FollowUps.Enc(who)} gave you an action on {FollowUps.Enc(ws)}:<p style=\"margin:10px 0;font-weight:600\">{FollowUps.Enc(title)}</p>" +
                           $"<span style=\"color:#667085\">{FollowUps.Enc(FollowUps.PhaseName(it))}{(due != null ? " · due " + FollowUps.FDW(due.Value) : "")}</span>";
                await Send(email, $"{ws}: new action for you · {title}", FollowUps.NoticeHtml("New action for you", body, Href(id, name, email), "Open the action"), ct);
            }
            // marked done (waiting for the chair, or closed)
            var nowReq = it["doneReq"] is JsonObject && was?["doneReq"] is not JsonObject;
            var nowDone = FollowUps.St(it) == "done" && was != null && FollowUps.St(was) != "done";
            if (!nowReq && !nowDone) continue;
            var raiser = FollowUps.Str(it["raisedBy"]).Trim().ToLowerInvariant();
            if (raiser.Length == 0 || raiser == c.Actor || !FollowUps.NotifOf(prefs.GetValueOrDefault(raiser)).Done) continue;
            var by = nowReq ? FollowUps.Str(it["doneReq"]?["by"]) : who; var note = nowReq ? FollowUps.Str(it["doneReq"]?["note"]) : "";
            var b2 = $"{FollowUps.Enc(by)} marked this done on {FollowUps.Enc(ws)}:<p style=\"margin:10px 0;font-weight:600\">{FollowUps.Enc(title)}</p>" +
                     (note.Length > 0 ? $"<p style=\"margin:0 0 8px;color:#475467\">“{FollowUps.Enc(note)}”</p>" : "") +
                     (nowReq ? "It's waiting for the chair to confirm it." : "It's closed on the board.");
            await Send(raiser, $"{ws}: “{title}” marked done", FollowUps.NoticeHtml("An action you raised is marked done", b2, BoardHref(id, by), "Open the action"), ct);
        }
    }

    private async Task Send(string to, string subject, string html, CancellationToken ct)
    {
        try { await mail.SendAsync(to, subject, html, ct); }
        catch (Exception e) { log.LogError(e, "Notice to {Email} failed", to); }
    }
}

internal static class AccessNames
{
    public static string FromEmail(string e) => Jetty3.Api.Endpoints.AccessEndpoints.NameFromEmail(e);
}
