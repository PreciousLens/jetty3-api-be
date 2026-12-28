using Jetty3.Api.Data;

namespace Jetty3.Api.Services;

/// <summary>Who is told about what in Procedures (brief 9.4aw), and on which channels. Plain rules with no database,
/// so they can be tested on their own; ProcedureNotices.cs applies them and checks each person can open the procedure.</summary>
public static class ProcNoticeRules
{
    /// <summary>every event, in the order the settings show them</summary>
    public static readonly string[] Types =
        { "review_asked", "reviewer_done", "all_done", "reply", "mention", "to_approval", "approved", "returned", "live", "due", "overdue", "import_done", "lu_not" };

    /// <summary>events whose email is on unless the company or the person turns it off; Teams starts off for every event</summary>
    public static readonly HashSet<string> EmailByDefault = new() { "review_asked", "reviewer_done", "all_done", "reply", "mention", "to_approval" };

    /// <summary>events the system makes itself: no actor, and the person it is about is told too</summary>
    public static readonly HashSet<string> SystemTypes = new() { "all_done", "due", "overdue", "import_done" };

    /// <summary>the settings' Event and Who columns</summary>
    public static (string Event, string Who) Label(string type) => type switch
    {
        "review_asked" => ("Asked to review", "Reviewers"),
        "reviewer_done" => ("A reviewer finishes", "Owner"),
        "all_done" => ("All reviewers finished", "Owner"),
        "reply" or "mention" => ("Reply or @mention", "That person"),
        "to_approval" => ("Sent for approval", "Approvers"),
        "approved" or "returned" => ("Approved or returned", "Owner and reviewers"),
        "live" => ("New revision goes live", "Everyone who runs it"),
        "due" or "overdue" => ("Due soon or overdue", "Reviewers and approvers"),
        "import_done" => ("Import finished", "Importer"),
        "lu_not" => ("Line-up item not as required", "Panel operator"),
        _ => (type, ""),
    };

    /// <summary>the settings show related events as one row (screen 84b): this is the row's first event</summary>
    public static string Group(string type) => type switch { "mention" => "reply", "returned" => "approved", "overdue" => "due", _ => type };

    /// <summary>The people an event goes to, before the access check: lower-case emails, each once, never the person who did it.
    /// <paramref name="named"/> is who the event names itself (a reply's thread writer, the people mentioned, a run's crew, the importer).</summary>
    public static List<string> Recipients(string type, Procedure p, string? actor, IEnumerable<string>? named = null)
    {
        IEnumerable<string?> who = type switch
        {
            "review_asked" => p.Reviewers.Select(r => r.Email),
            "reviewer_done" or "all_done" => new[] { OwnerOf(p) },
            "to_approval" => new[] { p.Approver?.Email ?? "" },
            "approved" or "returned" => p.Reviewers.Select(r => r.Email).Prepend(OwnerOf(p)),
            "due" or "overdue" => (IEnumerable<string?>)(p.Status switch
            {
                "in_review" => p.Reviewers.Where(r => !p.RevDone.Any(d => Same(d, r.Email))).Select(r => r.Email),
                "awaiting_approval" => new[] { p.Approver?.Email ?? "" },
                _ => Array.Empty<string>(),
            }),
            "reply" or "mention" or "live" or "import_done" or "lu_not" => named ?? Array.Empty<string>(),
            _ => Array.Empty<string>(),
        };
        var me = (actor ?? "").Trim().ToLowerInvariant();
        var keepActor = type == "import_done";
        return who.Select(e => (e ?? "").Trim().ToLowerInvariant()).Where(e => e.Length > 0 && (keepActor || e != me)).Distinct().ToList();
    }

    /// <summary>the same rule as reading a procedure: people who write, own, review or approve see every stage; everyone else only approved ones</summary>
    public static bool CanOpen(bool docs, string status, bool deleted) => !deleted && (docs || status == "approved");

    /// <summary>Email and Teams for one person and event: the server's switch first (off until NLNG IT approves), then the company, then the person.
    /// In-app is always on.</summary>
    public static (bool Email, bool Teams) Channels(string type, bool serverOn, ProcNoticeChanDoc? company, ProcNoticePrefs? mine)
    {
        if (!serverOn) return (false, false);
        var co = company ?? Default(type);
        var email = co.Email && (mine?.Email.TryGetValue(type, out var e) != true || e);
        var teams = co.Teams && (mine?.Teams.TryGetValue(type, out var t) != true || t);
        return (email, teams);
    }
    public static ProcNoticeChanDoc Default(string type) => new() { Email = EmailByDefault.Contains(type), Teams = false };

    /// <summary>the sentence, for an email or Teams message (the screen builds its own with bold names)</summary>
    public static string Sentence(string type, string? actor, IReadOnlyDictionary<string, string> p, string reff = "")
    {
        string P(string k) => p.TryGetValue(k, out var v) ? (k == "due" && v.Length > 10 ? v[..10] : v) : ""; // the date of a due time
        var title = P("title"); var who = actor ?? "Someone";
        int N(string k) => int.TryParse(P(k), out var n) ? n : 0;
        string Count(string k, string one) { var n = N(k); return $"{n} {one}{(n == 1 ? "" : "s")}"; }
        return type switch
        {
            "review_asked" => $"{who} asked you to review {title}." + (P("due").Length > 0 ? $" Due {P("due")}." : ""),
            "reviewer_done" => $"{who} finished their review of {title}: {Count("changes", "change")}, {Count("comments", "comment")}.",
            "all_done" => $"All reviewers have finished {title}. You can start resolving.",
            "reply" => $"{who} replied to your {(P("on") == "comment" ? "comment" : "change")}{(reff.Length > 0 ? " on " + reff : "")}: \"{P("quote")}\"",
            "mention" => $"{who} mentioned you{(reff.Length > 0 ? " on " + reff : "")}: \"{P("quote")}\"",
            "to_approval" => $"{who} sent {title} for your approval.",
            "approved" => $"{who} approved {title}.",
            "returned" => $"{who} sent {title} back: \"{P("quote")}\"",
            "live" => $"{title} Rev {P("rev")} is now live" + (P("prevRev").Length > 0 ? $" and replaces Rev {P("prevRev")}." : "."),
            "due" => $"Your {(P("what") == "approval" ? "approval" : "review")} of {title} is due {(N("days") <= 0 ? "today" : N("days") == 1 ? "tomorrow" : $"in {N("days")} days")}.",
            "overdue" => $"Your {(P("what") == "approval" ? "approval" : "review")} of {title} is overdue: it was due {P("due")}.",
            "import_done" => $"Import of {title} finished: {Count("steps", "step")}, {Count("flags", "item")} to check.",
            "lu_not" => $"{who}: {P("item")} on {reff} is not as required" + (P("req").Length > 0 ? $" (required {P("req")})." : "."),
            _ => title,
        };
    }

    /// <summary>a short quote for a sentence: one line, at most 120 characters</summary>
    public static string Quote(string? s)
    {
        var t = string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return t.Length > 120 ? t[..119].TrimEnd() + "…" : t;
    }

    /// <summary>people named with @ in a comment: "@Ada Obi" in the text, matched against the procedure's people (longest names first)</summary>
    public static List<string> Mentioned(string? text, IEnumerable<ProcPersonDoc> people)
    {
        var s = text ?? ""; var found = new List<string>();
        if (!s.Contains('@')) return found;
        foreach (var x in people.Where(x => x.Name.Length > 0 && x.Email.Length > 0).OrderByDescending(x => x.Name.Length))
        {
            var at = s.IndexOf("@" + x.Name, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            var end = at + 1 + x.Name.Length;
            if (end < s.Length && char.IsLetterOrDigit(s[end])) continue; // "@Ada Obix" isn't Ada Obi
            found.Add(x.Email.Trim().ToLowerInvariant());
            s = s.Remove(at, end - at); // a longer name isn't found again as a shorter one
        }
        return found.Distinct().ToList();
    }

    private static string? OwnerOf(Procedure p) => p.Author?.Email ?? p.Owner?.Email;
    private static bool Same(string? a, string? b) => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
}
