using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jetty3.Api.Services;
using Microsoft.AspNetCore.DataProtection;

namespace Jetty3.Api.Tests;

/// <summary>The Cadence follow-up email (redesign of 28 Dec): what each mode says, that it is Outlook-safe, when it is skipped,
/// and what a follow-up link may do without signing in. Made-up people and actions only.</summary>
public class FollowUpMailTests
{
    private static readonly int Mon28 = FollowUps.Dn(new DateOnly(2026, 12, 28));
    private const string Obi = "Obi Test", ObiMail = "obi@example.com";

    private static JsonObject It(string id, string title, string? date, string created = "2026-12-01", string owner = Obi, string status = "todo", string phase = "dry") =>
        new() { ["id"] = id, ["title"] = title, ["owner"] = owner, ["date"] = date, ["created"] = created, ["status"] = status, ["phase"] = phase, ["sn"] = 7, ["log"] = new JsonArray() };

    private static JsonObject Doc(bool carried = true, params JsonObject[] extra)
    {
        var items = new JsonArray
        {
            It("n1", "Confirm nitrogen supply", "2026-12-29", created: "2026-12-28"),
            It("o1", "Walk down PSV line-up", "2026-12-29", phase: "cool"),
            new JsonObject { ["id"] = "d1", ["title"] = "Closed today", ["owner"] = Obi, ["status"] = "done", ["doneAt"] = "2026-12-28", ["date"] = "2026-12-28" },
            It("l1", "Issue punch list", "2027-01-01"),
            It("x1", "Someone else's action", "2026-12-29", owner: "Ada Other"),
        };
        if (carried) items.Add(It("c1", "Close <permit> & sign", "2026-12-24"));
        foreach (var e in extra) items.Add(e);
        return new JsonObject
        {
            ["meta"] = new JsonObject { ["title"] = "Jetty 3 Start-Up", ["pEmail"] = new JsonObject { [Obi] = ObiMail, ["Ada Other"] = "ada@example.com" } },
            ["cadence"] = new JsonObject { ["items"] = items },
        };
    }

    private static (FollowUps.Mail M, string Html) Mail(JsonObject doc, string mode)
    {
        var m = FollowUps.MailFor(doc, FollowUps.RulesOf(doc), Obi, mode, Mon28);
        return (m, FollowUps.MailHtml(doc, m, "https://t7.example", "j3", id => "TOKEN-" + (id ?? "all")));
    }

    [Fact]
    public void End_of_day_email_matches_the_new_design()
    {
        var (m, h) = Mail(Doc(), "evening");
        Assert.Equal("Jetty 3 cadence · 3 actions for tomorrow · 1 carried over", m.Subject);
        Assert.DoesNotContain(m.Subject, h);                       // no bold subject at the top of the body
        Assert.Contains("Hi Obi,", h);
        Assert.Contains("Here are your actions from today's Jetty 3 cadence meeting.", h);
        Assert.Contains("<span style=\"color:#667085\">Today</span>&nbsp;&nbsp;<b style=\"color:#22693f\">1 closed</b>&nbsp;&nbsp;&middot;&nbsp;&nbsp;<b style=\"color:#9a3128\">1 carried over</b>", h);
        Assert.Contains("<b style=\"color:#475467\">Tomorrow</b> <span style=\"color:#98a2b3\">&middot; Tue 29 Dec &middot; 3 actions</span>", h);
        Assert.Contains(">Carried over</td>", h); Assert.Contains(">New</td>", h);
        Assert.True(h.IndexOf("Close &lt;permit&gt; &amp; sign", StringComparison.Ordinal) < h.IndexOf("Confirm nitrogen supply", StringComparison.Ordinal), "carried over comes first");
        Assert.DoesNotContain("#7", h); Assert.DoesNotContain("was due", h);   // the line under the title is the phase only
        Assert.Contains(">Cooldown</div>", h);
        Assert.DoesNotContain("Coming up", h); Assert.DoesNotContain("Issue punch list", h);
        Assert.DoesNotContain("Someone else", h);
        Assert.Contains("href=\"https://t7.example/?fu=TOKEN-n1&amp;v=act\"", h);
        Assert.Contains("href=\"https://t7.example/?fu=TOKEN-n1&amp;v=done\"", h);
        Assert.Contains("href=\"https://t7.example/?fu=TOKEN-all&amp;v=mine\"", h);
        Assert.Contains("<v:roundrect", h); Assert.Contains("Update my actions", h);
        foreach (var gone in new[] { "All my actions", "Open board", "Update all", "v=board" }) Assert.DoesNotContain(gone, h);
        Assert.Contains("New actions count as accepted unless you ask for a new date. Links are personal and expire in 7 days &middot; Change these emails in Settings.", h);
    }

    [Fact]
    public void Morning_email_covers_yesterday_and_today()
    {
        var (m, h) = Mail(Doc(), "morning");
        Assert.Equal("Jetty 3 cadence · 1 action today · 1 carried over", m.Subject);
        Assert.Contains("Here are your actions from yesterday's Jetty 3 cadence meeting.", h);
        Assert.Contains(">Yesterday</span>", h);
        Assert.Contains("<b style=\"color:#475467\">Today</b> <span style=\"color:#98a2b3\">&middot; Mon 28 Dec &middot; 1 action</span>", h);
        Assert.Contains("&amp;v=act&amp;m=morning", h);
        Assert.DoesNotContain("Coming up", h);
    }

    [Fact]
    public void Weekly_email_keeps_coming_up_and_shows_the_due_day()
    {
        var doc = Doc(true, It("w1", "Next week's action", "2027-01-05"), It("s1", "Later this month", "2027-01-15", created: "2026-12-29"));
        var (m, h) = Mail(doc, "weekly");
        Assert.Equal($"Jetty 3 weekly cadence · {m.Main.Count} actions next week", m.Subject);
        Assert.Contains("Here are your actions from this week's Jetty 3 cadence meeting.", h);
        Assert.Contains(">This week</span>", h);
        Assert.Contains("<b style=\"color:#475467\">Next week</b>", h);
        Assert.Contains(">Tue 5 Jan &middot; Dry-Run</div>", h);
        Assert.Contains("<b style=\"color:#475467\">Following two weeks</b>", h);
        Assert.Contains("Later this month", h); Assert.Contains("&nbsp;&middot; New</span>", h);
        Assert.Contains("&amp;m=weekly", h);
    }

    [Fact]
    public void Nothing_carried_over_drops_it_from_the_subject()
    {
        var (m, h) = Mail(Doc(carried: false), "evening");
        Assert.Equal("Jetty 3 cadence · 2 actions for tomorrow", m.Subject);
        Assert.Contains("0 carried over</b>", h);
        Assert.DoesNotContain(">Carried over</td>", h);
    }

    [Fact]
    public void An_email_with_nothing_due_is_marked_empty_so_it_is_skipped()
    {
        // only an action due next year: nothing for tomorrow, and "Coming up" isn't in the daily email any more
        var doc = new JsonObject
        {
            ["meta"] = new JsonObject { ["pEmail"] = new JsonObject { [Obi] = ObiMail } },
            ["cadence"] = new JsonObject { ["items"] = new JsonArray { It("f1", "Far away", "2027-01-04") } },
        };
        Assert.True(FollowUps.MailFor(doc, FollowUps.RulesOf(doc), Obi, "evening", Mon28).Empty);
        Assert.True(FollowUps.MailFor(doc, FollowUps.RulesOf(doc), Obi, "morning", Mon28).Empty);
        Assert.False(FollowUps.MailFor(Doc(), FollowUps.RulesOf(Doc()), Obi, "evening", Mon28).Empty);
        var none = new JsonObject { ["meta"] = new JsonObject(), ["cadence"] = new JsonObject { ["items"] = new JsonArray { It("f2", "Done long ago", "2026-11-01", status: "done") } } };
        Assert.True(FollowUps.MailFor(none, FollowUps.RulesOf(none), Obi, "weekly", Mon28).Empty);
    }

    [Theory]
    [InlineData("evening")]
    [InlineData("morning")]
    [InlineData("weekly")]
    public void Markup_is_outlook_safe(string mode)
    {
        var (_, h) = Mail(Doc(true, It("w1", "Next week's action", "2027-01-05"), It("s1", "Later this month", "2027-01-15")), mode);
        AssertOutlookSafe(h);
        // every link that shows text is wrapped so Outlook keeps its colour
        foreach (Match a in Regex.Matches(h, "<a [^>]*>(.*?)</a>")) Assert.Matches("^<(font|span) ", a.Groups[1].Value);
    }

    [Fact]
    public void Notice_emails_are_outlook_safe_too()
    {
        var h = FollowUps.NoticeHtml("New action for you", "Ada gave you an action.", "https://t7.example/x", "Open the action");
        AssertOutlookSafe(h);
        Assert.Contains("<v:roundrect", h); Assert.Contains("T7 Commissioning &amp; Start-Up", h);
    }

    private static void AssertOutlookSafe(string h)
    {
        Assert.DoesNotMatch("<div[^>]*background", h);
        Assert.DoesNotContain("inline-block", h);
        Assert.DoesNotContain("display:flex", h);
        Assert.DoesNotMatch("<(span|a)[^>]*background", h);
    }

    [Fact]
    public void A_link_without_sign_in_answers_only_the_owners_own_actions_and_only_three_ways()
    {
        var mine = new FollowUps.Link("j3", null, Obi, ObiMail);
        var one = new FollowUps.Link("j3", "n1", Obi, ObiMail);
        string[] own = [Obi], other = ["Ada Other"];
        foreach (var k in new[] { "done", "date", "upd" }) Assert.True(FollowUps.LinkAllows(mine, "j3", "n1", own, k));
        Assert.False(FollowUps.LinkAllows(mine, "j3", "n1", own, "sup"));       // Need support isn't on the link pages
        Assert.False(FollowUps.LinkAllows(mine, "j3", "n1", own, "delete"));
        Assert.False(FollowUps.LinkAllows(mine, "j3", "x1", other, "done"));    // someone else's action
        Assert.False(FollowUps.LinkAllows(one, "j3", "o1", own, "done"));       // a one-action link covers that action only
        Assert.True(FollowUps.LinkAllows(one, "j3", "n1", own, "done"));
        Assert.False(FollowUps.LinkAllows(mine, "w2", "n1", own, "done"));      // another workspace
        var doc = Doc();
        Assert.True(FollowUps.LinkHolds(doc, mine));
        Assert.False(FollowUps.LinkHolds(doc, mine with { E = "someone@example.com" })); // the board's email for Obi changed
        Assert.False(FollowUps.LinkHolds(doc, mine with { E = "" }));                     // a sign-in-only link
    }

    [Fact]
    public void Tokens_carry_the_email_and_expire()
    {
        var dp = new EphemeralDataProtectionProvider();
        var l = FollowUps.Read(dp, FollowUps.Token(dp, "j3", "n1", Obi, "Obi@Example.com"));
        Assert.Equal(new FollowUps.Link("j3", "n1", Obi, ObiMail), l);
        var old = FollowUps.Token(dp, "j3", null, Obi, ObiMail, TimeSpan.FromMilliseconds(1));
        Thread.Sleep(30);
        Assert.ThrowsAny<CryptographicException>(() => FollowUps.Read(dp, old));
        Assert.ThrowsAny<CryptographicException>(() => FollowUps.Read(dp, "not-a-token"));
    }

    [Fact]
    public void The_your_actions_page_lists_own_live_actions()
    {
        var waiting = It("wt", "Waiting for the chair", "2026-12-29"); waiting["doneReq"] = new JsonObject { ["by"] = Obi, ["at"] = "2026-12-28" };
        var withUpd = It("u1", "Has updates", "2026-12-29");
        withUpd["raisedBy"] = "chidi.eze@example.com"; withUpd["desc"] = "Do the thing.";
        withUpd["log"] = new JsonArray(new JsonObject { ["d"] = "2026-12-20", ["t"] = "Old (Obi Test)" }, new JsonObject { ["d"] = "2026-12-28", ["t"] = "<div>First (Obi Test)</div><div>Linde asked for the volume. (Daniel Test)</div>" });
        var doc = Doc(true, waiting, withUpd);
        var p = FollowUps.PageFor(doc, FollowUps.RulesOf(doc), new FollowUps.Link("j3", null, Obi, ObiMail), "evening", Mon28, e => e == "chidi.eze@example.com" ? "Chidi Eze" : e);
        Assert.Equal(("Today", 1, 1, "Tomorrow", "Tue 29 Dec"), (p.SumLbl, p.Closed, p.Carried, p.Head, p.HeadDate));
        Assert.Equal(new[] { "c1", "n1", "o1", "wt", "u1" }, p.Main.Select(x => x.Id).ToArray());
        Assert.Equal(new[] { "carried", "new", "", "", "" }, p.Main.Select(x => x.Tag).ToArray());
        Assert.Equal("done", p.Main.Single(x => x.Id == "wt").Wait);
        Assert.Equal(new[] { "l1" }, p.Later.Select(x => x.Id).ToArray());
        Assert.DoesNotContain(p.Main.Concat(p.Later), x => x.Id is "x1" or "d1");
        var u = p.Main.Single(x => x.Id == "u1");
        Assert.Equal(("Chidi Eze", "Do the thing.", "2026-12-28", "Linde asked for the volume.", "Daniel Test"), (u.RaisedBy, u.Desc, u.UpdAt, u.Upd, u.UpdBy));
        Assert.True(p.Confirm); Assert.False(p.Note);
    }
}
