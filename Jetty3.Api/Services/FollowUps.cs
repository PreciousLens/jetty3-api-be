using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;

namespace Jetty3.Api.Services;

/// <summary>Cadence follow-ups, ported from the agreed HTML build (cadence follow-ups, 9 Dec 2026): after each cadence every
/// action party gets one email with only their actions — a summary of the period just closed, the actions for the next period
/// (tagged New / Carried over) and what's coming up. Rules come from the workspace (state.meta.fu, Settings › Workspace ›
/// Cadence rules); each run is recorded in state.meta.fuSent, which the Follow-ups window (Sent tab) shows.
/// Day numbers, periods and wording match the page so the email and the preview in the app are the same.</summary>
public static partial class FollowUps
{
    // ---------- workspace rules (state.meta.fu) ----------
    public sealed record Rules(string Type, string Time, int After, bool Weekly, int WDay, string WTime, string Days, bool Confirm, bool Note);

    public static Rules RulesOf(JsonObject doc)
    {
        var f = doc["meta"]?["fu"] as JsonObject;
        string S(string k, string d) => f?[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : d;
        int N(string k, int d) => f?[k] is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : v.TryGetValue<double>(out var x) ? (int)x : v.TryGetValue<string>(out var s) && int.TryParse(s, out var j) ? j : d) : d;
        bool B(string k, bool d) => f?[k] is JsonValue v ? (v.TryGetValue<bool>(out var b) ? b : v.TryGetValue<string>(out var s) ? s == "true" : d) : d;
        return new Rules(S("type", "evening"), S("time", "16:30"), N("after", 30), B("weekly", true), N("wDay", 4), S("wTime", "15:00"), S("days", "all"), B("confirm", true), B("note", false));
    }

    // ---------- dates: day numbers as in the page (days since 1970-01-01, UTC) ----------
    private static readonly string[] Mon = { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };
    private static readonly string[] Wd = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
    public static readonly string[] WdMon = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
    private static readonly DateOnly Epoch = new(1970, 1, 1);
    public static int Dn(DateOnly d) => d.DayNumber - Epoch.DayNumber;
    public static DateOnly Ud(int n) => DateOnly.FromDayNumber(Epoch.DayNumber + n);
    public static int? Dn(string? iso) => DateOnly.TryParseExact(iso ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? Dn(d) : null;
    public static string Iso(int n) => Ud(n).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static string FD(int n) { var d = Ud(n); return $"{d.Day} {Mon[d.Month - 1]}"; }
    public static string FDW(int n) { var d = Ud(n); return $"{Wd[(int)d.DayOfWeek]} {d.Day} {Mon[d.Month - 1]}"; }
    /// <summary>Monday = 0 … Sunday = 6 (ckWd)</summary>
    public static int CkWd(int n) => ((int)Ud(n).DayOfWeek + 6) % 7;
    public static int HM(string t) { var p = (t ?? "16:30").Split(':'); return (int.TryParse(p[0], out var h) ? h : 0) * 60 + (p.Length > 1 && int.TryParse(p[1], out var m) ? m : 0); }
    public static string Clock(int x) => $"{(x / 60) % 24:00}:{x % 60:00}";

    /// <summary>The site's clock (cadence times are local, e.g. 16:30 in Bonny). FollowUps:TimeZone, default Africa/Lagos.</summary>
    public static DateTime LocalNow(IConfiguration cfg) => ToLocal(cfg, DateTime.UtcNow);
    public static DateTime ToLocal(IConfiguration cfg, DateTime utc)
    {
        var id = cfg["FollowUps:TimeZone"] ?? "Africa/Lagos";
        TimeZoneInfo tz;
        try { tz = TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch { try { tz = TimeZoneInfo.FindSystemTimeZoneById("W. Central Africa Standard Time"); } catch { tz = TimeZoneInfo.Utc; } }
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz);
    }
    /// <summary>"Wed 9 Dec 14:05" in the site's time (access requests)</summary>
    public static string DayTime(IConfiguration cfg, DateTime utc) { var l = ToLocal(cfg, utc); return $"{FDW(Dn(DateOnly.FromDateTime(l)))} {l:HH:mm}"; }
    public static int Today(IConfiguration cfg) => Dn(DateOnly.FromDateTime(LocalNow(cfg)));

    // ---------- the board ----------
    public static IEnumerable<JsonObject> Items(JsonObject doc) => (doc["cadence"]?["items"] as JsonArray)?.OfType<JsonObject>() ?? [];
    public static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n is JsonValue v2 && v2.TryGetValue<double>(out var d) ? d.ToString(CultureInfo.InvariantCulture) : "";
    public static string St(JsonObject it) => Str(it["status"]);
    /// <summary>ckOws: an Update card's owners list, otherwise its one owner</summary>
    public static List<string> Owners(JsonObject it)
    {
        if (St(it) == "update" && it["owners"] is JsonArray a) { var l = a.Select(Str).Where(x => x.Length > 0).ToList(); if (l.Count > 0) return l; }
        var o = Str(it["owner"]); return o.Length > 0 ? [o] : [];
    }
    public static int? Due(JsonObject it) => Dn(Str(it["date"]));
    public static bool Open(JsonObject it) => St(it) is "todo" or "missed" or "blocked";
    public static bool Live(JsonObject it) => St(it) is not ("done" or "cancelled");
    public static bool AwaitDone(JsonObject it) => it["doneReq"] is JsonObject && Live(it);
    public static bool AwaitDate(JsonObject it) => it["dateReq"] is JsonObject && Live(it);
    public static bool Needs(JsonObject it) => AwaitDone(it) || AwaitDate(it);
    private static readonly Dictionary<string, string> PhaseNames = new() { ["dry"] = "Dry-Run", ["spade"] = "Red Spades", ["cool"] = "Cooldown", ["perf"] = "Perf Test" };
    public static string PhaseName(JsonObject it) => PhaseNames.GetValueOrDefault(Str(it["phase"]), "Dry-Run");
    public static string WsName(JsonObject doc)
    {
        var t = Regex.Replace(Str(doc["meta"]?["title"]).Trim(), @"\s*start-?up\s*$", "", RegexOptions.IgnoreCase).Trim();
        return t.Length > 0 ? t : "Jetty 3";
    }
    public static string FullTitle(JsonObject doc) { var t = Str(doc["meta"]?["title"]).Trim(); return t.Length > 0 ? t : "Jetty 3 Start-Up"; }
    public static string EmailOf(JsonObject doc, string name) => Str(doc["meta"]?["pEmail"]?[name]).Trim().ToLowerInvariant();
    /// <summary>Board names for a signed-in person: through the board's email list, then by name ("Last, First" too).</summary>
    public static HashSet<string> NamesOf(JsonObject doc, string email, string displayName)
    {
        var res = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (doc["meta"]?["pEmail"] is JsonObject pe)
            foreach (var kv in pe) if (string.Equals(Str(kv.Value).Trim(), email, StringComparison.OrdinalIgnoreCase)) res.Add(kv.Key);
        var n = (displayName ?? "").Trim();
        if (n.Length > 0) { res.Add(n); if (n.Contains(',')) res.Add(string.Join(' ', n.Split(',').Select(x => x.Trim()).Reverse())); }
        var tidy = PersonName.Clean(n); if (tidy.Length > 0) res.Add(tidy);
        return res;
    }
    public static string First(string n) { var p = (n ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries); return p.Length > 0 ? p[0] : n ?? ""; }

    // ---------- periods an email covers ----------
    public sealed record Span(int P0, int P1, int N0, int N1, int S1, string PLbl, string NLbl, string Soon);
    private static bool Wkd(int d) => CkWd(d) < 5;
    private static int Next(Rules r, int d) { var n = d + 1; if (r.Days == "wkd") while (!Wkd(n)) n++; return n; }
    private static int Prev(Rules r, int d) { var n = d - 1; if (r.Days == "wkd") while (!Wkd(n)) n--; return n; }
    public static bool CadenceDay(Rules r, int d) => r.Days != "wkd" || Wkd(d);
    public static int SendAt(Rules r, string mode) => HM(mode == "weekly" ? r.WTime : r.Time) + r.After;
    public static Span SpanOf(Rules r, string mode, int t)
    {
        if (mode == "weekly") { var ws = t - CkWd(t); return new(ws, ws + 6, ws + 7, ws + 13, ws + 27, "This week", $"Next week · {FD(ws + 7)}–{FD(ws + 13)}", "Following two weeks"); }
        if (mode == "morning") { var y = Prev(r, t); return new(y, y, t, t, t + 7, "Yesterday", $"Today · {FDW(t)}", "Coming up"); }
        var n = Next(r, t); return new(t, t, n, n, n + 7, "Today", $"Tomorrow · {FDW(n)}", "Coming up");
    }

    // ---------- one person's email ----------
    public sealed record Entry(JsonObject It, string Tag);
    public sealed record Mail(string Name, string Mode, Span S, int Closed, int Carried, List<Entry> Main, List<Entry> Soon, string SendAt, int Day, string Subject, string Email, bool Empty);

    public static Mail MailFor(JsonObject doc, Rules r, string name, string mode, int today)
    {
        var s = SpanOf(r, mode, today);
        var L = Items(doc).Where(it => St(it) != "update" && Owners(it).Contains(name)).ToList();
        var closed = L.Count(it => St(it) == "done" && Dn(Str(it["doneAt"])) is { } d && d >= s.P0 && d <= s.P1);
        bool IsNew(JsonObject it) => Dn(Str(it["created"])) is { } c && c >= s.P0;
        var open = L.Where(it => Open(it) && !Needs(it) && Due(it) != null).ToList();
        var carried = open.Where(it => Due(it) <= s.P1).ToList();
        var main = carried.Select(it => new Entry(it, "carried")).Concat(open.Where(it => Due(it) >= s.N0 && Due(it) <= s.N1).Select(it => new Entry(it, IsNew(it) ? "new" : ""))).ToList();
        int Rk(string t) => t == "carried" ? 0 : t == "new" ? 1 : 2;
        main = main.OrderBy(x => Rk(x.Tag)).ThenBy(x => Due(x.It)).ToList();
        var soon = open.Where(it => Due(it) > s.N1 && Due(it) <= s.S1).OrderBy(Due).Select(it => new Entry(it, IsNew(it) ? "new" : "")).ToList();
        var ws = WsName(doc); var n = main.Count;
        var when = mode == "weekly" ? "next week" : mode == "morning" ? "today" : "for tomorrow";
        return new Mail(name, mode, s, closed, carried.Count, main, soon, Clock(SendAt(r, mode)), today,
            $"{ws} {(mode == "weekly" ? "weekly " : "")}cadence follow-up · {n} action{(n == 1 ? "" : "s")} {when}",
            EmailOf(doc, name), n == 0 && soon.Count == 0);
    }

    public static List<Mail> People(JsonObject doc, Rules r, string mode, int today)
    {
        var names = Items(doc).Where(it => St(it) != "update").SelectMany(Owners).Where(x => x.Length > 0).Distinct().ToList();
        return names.Select(n => MailFor(doc, r, n, mode, today)).OrderByDescending(m => m.Main.Count).ThenBy(m => m.Name, StringComparer.Ordinal).ToList();
    }

    // ---------- the run, as the page records it (state.meta.fuSent) ----------
    private static JsonObject Snap(JsonObject it) => new() { ["id"] = Str(it["id"]), ["title"] = Str(it["title"]), ["phase"] = it["phase"]?.DeepClone(), ["sn"] = it["sn"]?.DeepClone(), ["date"] = Str(it["date"]) };
    private static JsonArray Pairs(IEnumerable<Entry> l) => new(l.Select(x => (JsonNode)new JsonArray(Snap(x.It), x.Tag)).ToArray());

    /// <param name="status">per person: "sent", "skipped" (no email on file) or null to leave them out of the run</param>
    public static JsonObject RunRecord(Rules r, string mode, int today, IEnumerable<(Mail M, string Status)> list) => new()
    {
        ["id"] = "fr" + Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant(),
        ["day"] = Iso(today), ["time"] = Clock(SendAt(r, mode)), ["mode"] = mode,
        ["list"] = new JsonArray(list.Select(x => (JsonNode)new JsonObject
        {
            ["name"] = x.M.Name, ["email"] = x.M.Email, ["status"] = x.Status, ["subject"] = x.M.Subject, ["closed"] = x.M.Closed, ["carried"] = x.M.Carried,
            ["s"] = new JsonObject { ["pLbl"] = x.M.S.PLbl, ["nLbl"] = x.M.S.NLbl, ["soon"] = x.M.S.Soon },
            ["main"] = x.Status == "sent" ? Pairs(x.M.Main) : new JsonArray(), ["soon"] = x.Status == "sent" ? Pairs(x.M.Soon) : new JsonArray(),
        }).ToArray()),
    };

    // ---------- email links (personal, 7 days) ----------
    private const string Purpose = "T7.Cadence.FollowUp.v1";
    public sealed record Link(string W, string? I, string B);
    public static string Token(IDataProtectionProvider dp, string ws, string? id, string by, TimeSpan? life = null) =>
        dp.CreateProtector(Purpose).ToTimeLimitedDataProtector().Protect(JsonSerializer.Serialize(new Link(ws, id, by)), life ?? TimeSpan.FromDays(7));
    /// <summary>null = not a valid link; throws <see cref="CryptographicException"/> when it has expired or was tampered with.</summary>
    public static Link? Read(IDataProtectionProvider dp, string token) =>
        JsonSerializer.Deserialize<Link>(dp.CreateProtector(Purpose).ToTimeLimitedDataProtector().Unprotect(token));
    public static string AppUrl(IConfiguration cfg)
    {
        var u = cfg["App:PublicUrl"];
        if (string.IsNullOrWhiteSpace(u)) u = cfg["Cas:ServiceUrl"];
        if (string.IsNullOrWhiteSpace(u)) u = (cfg.GetSection("Cors:Origins").Get<string[]>() ?? []).FirstOrDefault(x => x.StartsWith("https://")) ?? "";
        return u.TrimEnd('/');
    }

    // ---------- email markup (the page's email, with inline styles for mail clients) ----------
    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    private const string Font = "font-family:Segoe UI,Inter,Arial,sans-serif";
    private static string Btn(string href, string text, bool primary = false) =>
        $"<a href=\"{E(href)}\" style=\"display:inline-block;{Font};font-size:12px;font-weight:600;text-decoration:none;border-radius:7px;padding:6px 11px;white-space:nowrap;" +
        (primary ? "background:#13369a;color:#ffffff;border:1px solid #13369a" : "background:#ffffff;color:#101828;border:1px solid #9aa5b1") + $"\">{text}</a>";

    public static string MailHtml(JsonObject doc, Mail m, string appUrl, string ws, Func<string?, string> token)
    {
        var meet = m.Mode == "weekly" ? "weekly cadence meeting" : "cadence meeting";
        var link = (string? id, string v) => $"{appUrl}/?fu={Uri.EscapeDataString(token(id))}&v={v}";
        string Tag(string t) => t == "carried" ? "<span style=\"font-size:11px;font-weight:600;padding:1px 6px;border-radius:5px;background:#fbe9e8;color:#9a3128\">Carried over</span>"
            : t == "new" ? "<span style=\"font-size:11px;font-weight:600;padding:1px 6px;border-radius:5px;background:#f1ecfb;color:#5a3fb0\">New</span>" : "";
        string Ref(JsonObject it) => E(string.Join(" · ", new[] { PhaseName(it), Str(it["sn"]) is { Length: > 0 } sn ? "#" + sn : "" }.Where(x => x.Length > 0)));
        string Card(Entry x)
        {
            var id = Str(x.It["id"]); var due = Due(x.It);
            var extra = x.Tag == "carried" && due != null ? " · was due " + FDW(due.Value) : m.Mode == "weekly" && due != null ? " · " + FDW(due.Value) : "";
            return $"<table role=\"presentation\" width=\"100%\" cellspacing=\"0\" cellpadding=\"0\" style=\"border:1px solid #e4e7ec;border-radius:9px;margin:0 0 8px;border-collapse:separate\"><tr>" +
                $"<td style=\"padding:10px 8px 10px 12px;{Font}\">{(x.Tag.Length > 0 ? $"<div style=\"margin:0 0 3px\">{Tag(x.Tag)}</div>" : "")}" +
                $"<a href=\"{E(link(id, "act"))}\" style=\"color:#101828;text-decoration:none;font-size:14px;line-height:1.4\">{E(Str(x.It["title"]) is { Length: > 0 } t ? t : "(untitled action)")}</a>" +
                $"<div style=\"font-size:12px;color:#667085;margin-top:2px\">{Ref(x.It)}{extra}</div></td>" +
                $"<td width=\"1\" style=\"padding:10px 12px 10px 0;text-align:right\">{Btn(link(id, "done"), "&#10003;&nbsp;Mark done")}</td></tr></table>";
        }
        var s = m.S;
        var sb = new StringBuilder();
        sb.Append($"<div style=\"background:#f5f7fb;padding:20px 0\"><div style=\"max-width:560px;margin:0 auto;background:#ffffff;border:1px solid #e4e7ec;border-radius:12px;padding:20px 20px 16px;{Font};color:#101828\">");
        sb.Append($"<div style=\"font-size:16px;font-weight:600;margin:0 0 12px\">{E(m.Subject)}</div>");
        sb.Append($"<p style=\"font-size:14px;margin:0 0 4px;line-height:1.5\">Hi {E(First(m.Name))},</p>");
        sb.Append($"<p style=\"font-size:14px;margin:0 0 4px;line-height:1.5\">Follow-up from {(m.Mode == "morning" ? "yesterday's" : m.Mode == "weekly" ? "this week's" : "today's")} {E(WsName(doc))} {meet}.</p>");
        sb.Append("<table role=\"presentation\" width=\"100%\" cellspacing=\"8\" cellpadding=\"0\" style=\"margin:8px -8px 0\"><tr>");
        sb.Append($"<td width=\"50%\" style=\"background:#e7f4ea;color:#22693f;border-radius:9px;padding:8px 11px;{Font}\"><div style=\"font-size:12px\">{s.PLbl}</div><div style=\"font-size:18px;font-weight:600\">{m.Closed} closed</div></td>");
        sb.Append($"<td width=\"50%\" style=\"background:#fbe9e8;color:#9a3128;border-radius:9px;padding:8px 11px;{Font}\"><div style=\"font-size:12px\">{s.PLbl}</div><div style=\"font-size:18px;font-weight:600\">{m.Carried} carried over</div></td></tr></table>");
        sb.Append($"<div style=\"font-size:13px;font-weight:600;margin:16px 0 7px\">{E(s.NLbl)} ({m.Main.Count})</div>");
        sb.Append(m.Main.Count > 0 ? string.Concat(m.Main.Select(Card)) : "<div style=\"color:#667085;font-size:13px;padding:6px 2px\">Nothing due.</div>");
        if (m.Soon.Count > 0)
        {
            sb.Append($"<div style=\"font-size:13px;font-weight:600;margin:16px 0 7px;color:#667085\">{E(s.Soon)} ({m.Soon.Count})</div>");
            foreach (var x in m.Soon)
                sb.Append($"<div style=\"font-size:13px;padding:7px 0;border-top:1px solid #eef1f4\"><span style=\"color:#667085;display:inline-block;min-width:86px\">{(Due(x.It) is { } d ? FDW(d) : "")}</span> " +
                          $"<a href=\"{E(link(Str(x.It["id"]), "act"))}\" style=\"color:#101828;text-decoration:none\">{E(Str(x.It["title"]))}</a> {(x.Tag == "new" ? Tag("new") : "")}</div>");
        }
        sb.Append($"<div style=\"border-top:1px solid #eef1f4;margin-top:12px;padding-top:12px\">{Btn(link(null, "mine"), "Update all")}" +
                  $"<span style=\"float:right;font-size:13px;line-height:30px\"><a href=\"{E(link(null, "mine"))}\" style=\"color:#13369a\">All my actions</a> · <a href=\"{E(link(null, "board"))}\" style=\"color:#13369a\">Open board</a></span></div>");
        sb.Append("<p style=\"font-size:11.5px;color:#667085;line-height:1.5;margin:12px 0 0\">New actions count as accepted unless you ask for a new date or reassign. Tap an action to do that. Links are personal and expire in 7 days.</p>");
        sb.Append($"<p style=\"font-size:11.5px;color:#98a2b3;margin:8px 0 0\">T7 Commissioning &amp; Start-Up · you can change these emails in Settings › You › Notifications.</p></div></div>");
        return sb.ToString();
    }

    /// <summary>A short notice (assignment, marked done, nudge, weekly, access) in the same look.</summary>
    public static string NoticeHtml(string heading, string bodyHtml, string? buttonHref = null, string? buttonText = null) =>
        $"<div style=\"background:#f5f7fb;padding:20px 0\"><div style=\"max-width:560px;margin:0 auto;background:#ffffff;border:1px solid #e4e7ec;border-radius:12px;padding:20px;{Font};color:#101828\">" +
        $"<div style=\"font-size:12px;font-weight:600;color:#13369a;margin:0 0 10px\">T7 Commissioning &amp; Start-Up</div><div style=\"font-size:16px;font-weight:600;margin:0 0 10px\">{E(heading)}</div>" +
        $"<div style=\"font-size:14px;line-height:1.5\">{bodyHtml}</div>" + (buttonHref != null ? $"<div style=\"margin-top:16px\">{Btn(buttonHref, buttonText ?? "Open", true)}</div>" : "") +
        "<p style=\"font-size:11.5px;color:#98a2b3;margin:16px 0 0\">You can change these emails in Settings › You › Notifications.</p></div></div>";
    public static string Enc(string? s) => E(s);

    // ---------- an owner's response (from the email page or "Your response" in the panel) ----------
    public sealed record Result(string Msg, string Title, string Sub);
    private static void Log(JsonObject it, string t, string today, JsonObject? o = null)
    {
        var h = it["hist"] as JsonArray ?? new JsonArray(); it["hist"] = h;
        var e = new JsonObject { ["t"] = t, ["at"] = today };
        if (o != null) foreach (var kv in o.ToList()) { o.Remove(kv.Key); e[kv.Key] = kv.Value; }
        h.Add(e);
    }
    private static bool IsHtml(string t) => Regex.IsMatch(t, @"<(div|p|br|ul|ol|li|b|i|u|span|table|strong|em)\b", RegexOptions.IgnoreCase);
    private static string ToHtml(string t) => string.IsNullOrWhiteSpace(t) ? "" : IsHtml(t) ? t : string.Join("", t.Split('\n').Select(l => $"<div>{E(l)}</div>"));
    private static string Plain(string t) => WebUtility.HtmlDecode(Regex.Replace(t ?? "", "<[^>]+>", " "));

    /// <summary>Set the status as the board does (ckSetStatus, done/blocked only).</summary>
    public static void SetStatus(JsonObject it, string st, int today, string? text = null)
    {
        var was = St(it); if (was == st) return;
        it["status"] = st; var T = Iso(today);
        if (st is "done" or "cancelled") { it.Remove("doneReq"); it.Remove("dateReq"); }
        if (st == "done")
        {
            var doneAt = was == "todo" && Due(it) is { } d && d <= today ? Str(it["date"]) : T;
            it["doneAt"] = doneAt;
            var p0 = Dn(Str(it["plan0"])); var late = p0 != null && Dn(doneAt) > p0 ? Dn(doneAt)!.Value - p0.Value : 0;
            Log(it, "done", T, new JsonObject { ["late"] = late });
        }
        else { it["doneAt"] = null; Log(it, st == "blocked" ? "block" : was == "done" ? "reopen" : "status", T, new JsonObject { ["from"] = was, ["to"] = st, ["text"] = st == "blocked" ? text ?? "" : "" }); }
    }

    public static Result Respond(JsonObject it, Rules r, string kind, string by, int today, string? note, string? to, string? why, string? text)
    {
        var T = Iso(today);
        if (!Live(it)) throw new ArgumentException("This action is already closed");
        switch (kind)
        {
            case "done":
                note = (note ?? "").Trim();
                if (r.Note && note.Length == 0) throw new ArgumentException("Add a note first");
                if (Needs(it)) throw new ArgumentException("This action is already waiting for the chair");
                if (note.Length > 0) Logs(it).Add(new JsonObject { ["d"] = T, ["t"] = $"{note} ({by})" });
                if (r.Confirm)
                {
                    it["doneReq"] = new JsonObject { ["by"] = by, ["at"] = T, ["note"] = note };
                    Log(it, "donereq", T, new JsonObject { ["by"] = by });
                    return new("Marked done. The chair will confirm it.", "Marked done", "The chair will confirm it.");
                }
                SetStatus(it, "done", today);
                return new("Marked done. The board is updated.", "Marked done", "The board is updated.");
            case "date":
                if (Dn(to) is not { } nd) throw new ArgumentException("Pick the new date");
                if (nd < today) throw new ArgumentException("Pick today or a later date");
                why = (why ?? "").Trim(); if (why.Length == 0) throw new ArgumentException("Add the reason first");
                if (Needs(it)) throw new ArgumentException("This action is already waiting for the chair");
                it["dateReq"] = new JsonObject { ["by"] = by, ["at"] = T, ["to"] = to, ["why"] = why };
                Log(it, "datereq", T, new JsonObject { ["by"] = by, ["to"] = to });
                return new($"Asked to move this to {FDW(nd)}. The chair will accept or decline it.", $"New date asked for: {FDW(nd)}", "The chair will accept or decline it.");
            case "upd":
                text = (text ?? "").Trim(); if (text.Length == 0) throw new ArgumentException("Write the update first");
                var L = Logs(it); var x = L.OfType<JsonObject>().FirstOrDefault(l => Str(l["d"]) == T);
                if (x != null) x["t"] = ToHtml(Str(x["t"])) + $"<div>{E(text)} ({E(by)})</div>";
                else L.Add(new JsonObject { ["d"] = T, ["t"] = $"{text} ({by})" });
                return new("Update added. It's on the action for the next cadence.", "Update added", "It's on the action for the next cadence.");
            case "sup":
                text = (text ?? "").Trim(); if (text.Length == 0) throw new ArgumentException("Say what help you need first");
                var cur = Str(it["sup"]);
                it["sup"] = (Plain(cur).Trim().Length > 0 ? ToHtml(cur) : "") + $"<div>{E(text)} ({E(by)}, {FD(today)})</div>";
                it["supAt"] = T; Log(it, "supreq", T, new JsonObject { ["by"] = by });
                if (St(it) != "blocked") { it["supPrev"] = St(it); SetStatus(it, "blocked", today, Plain(Str(it["sup"]))); }
                it["supNoAuto"] = false;
                return new("Support requested. The action is now red (Support) on the board.", "Support requested", "The action is now red (Support) on the board.");
            default: throw new ArgumentException("Unknown response");
        }
    }
    private static JsonArray Logs(JsonObject it) { var a = it["log"] as JsonArray ?? new JsonArray(); it["log"] = a; return a; }

    // ---------- personal notification settings (Settings › You › Notifications; prefs.notif) ----------
    public sealed record Notif(bool Fu, bool FuNone, bool Nudge, string Chan, bool Assign, bool Done, bool Weekly);
    public static Notif NotifOf(string? prefsJson)
    {
        JsonObject? n = null;
        try { n = (JsonNode.Parse(string.IsNullOrWhiteSpace(prefsJson) ? "{}" : prefsJson) as JsonObject)?["notif"] as JsonObject; } catch { }
        bool B(string k, bool d) => n?[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : d;
        return new Notif(B("fu", true), B("fuNone", false), B("nudge", false), Str(n?["chan"]) is { Length: > 0 } c ? c : "teams", B("assign", true), B("done", true), B("weekly", false));
    }
}
