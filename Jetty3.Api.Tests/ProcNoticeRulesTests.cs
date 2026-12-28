using Jetty3.Api.Data;
using Jetty3.Api.Services;

namespace Jetty3.Api.Tests;

/// <summary>Who is told about each Procedures event (brief 9.4aw), and that nobody is told about a procedure they can't open.
/// Made-up people and procedures only.</summary>
public class ProcNoticeRulesTests
{
    private static ProcPersonDoc P(string name) => new() { Name = name, Email = name.ToLowerInvariant().Replace(' ', '.') + "@example.com" };
    private static readonly ProcPersonDoc Owner = P("Olu Owner"), Rev1 = P("Ada Reviewer"), Rev2 = P("Ben Reviewer"), Ap1 = P("Cy Approver"), Ap2 = P("Dee Approver");

    private static Procedure Proc(string status = "in_review") => new()
    {
        Id = "test-proc", WorkspaceId = "ws1", Title = "Test start-up", Status = status, Author = Owner, Owner = Owner,
        Reviewers = new() { Rev1, Rev2 }, Approvers = new() { Ap1, Ap2 }, Approver = Ap1,
    };

    [Fact]
    public void Asked_to_review_goes_to_each_reviewer_not_the_owner()
    {
        Assert.Equal(new[] { Rev1.Email, Rev2.Email }, ProcNoticeRules.Recipients("review_asked", Proc(), Owner.Email));
    }

    [Fact]
    public void Reviewer_finished_and_all_finished_go_to_the_owner()
    {
        Assert.Equal(new[] { Owner.Email }, ProcNoticeRules.Recipients("reviewer_done", Proc(), Rev1.Email));
        Assert.Equal(new[] { Owner.Email }, ProcNoticeRules.Recipients("all_done", Proc("resolving"), null));
    }

    [Fact]
    public void Sent_for_approval_goes_to_the_approver_whose_turn_it_is()
    {
        var p = Proc("awaiting_approval");
        Assert.Equal(new[] { Ap1.Email }, ProcNoticeRules.Recipients("to_approval", p, Owner.Email));
        p.Approver = Ap2;
        Assert.Equal(new[] { Ap2.Email }, ProcNoticeRules.Recipients("to_approval", p, Owner.Email));
    }

    [Fact]
    public void Approved_and_returned_go_to_the_owner_and_reviewers_not_the_approver()
    {
        var want = new[] { Owner.Email, Rev1.Email, Rev2.Email };
        Assert.Equal(want, ProcNoticeRules.Recipients("approved", Proc("approved"), Ap1.Email));
        Assert.Equal(want, ProcNoticeRules.Recipients("returned", Proc("resolving"), Ap1.Email));
    }

    [Fact]
    public void Reply_and_mention_go_to_the_people_named_never_the_writer()
    {
        Assert.Equal(new[] { Rev1.Email }, ProcNoticeRules.Recipients("reply", Proc(), Owner.Email, new[] { Rev1.Email }));
        Assert.Empty(ProcNoticeRules.Recipients("reply", Proc(), Rev1.Email, new[] { Rev1.Email })); // a reply on your own change
        Assert.Equal(new[] { Rev2.Email }, ProcNoticeRules.Recipients("mention", Proc(), Rev1.Email, new[] { "BEN.reviewer@example.com ", Rev1.Email }));
    }

    [Fact]
    public void Due_and_overdue_go_to_whoever_it_is_waiting_for()
    {
        var p = Proc(); p.RevDone = new() { Rev1.Email };
        Assert.Equal(new[] { Rev2.Email }, ProcNoticeRules.Recipients("due", p, null));
        Assert.Equal(new[] { Ap1.Email }, ProcNoticeRules.Recipients("overdue", Proc("awaiting_approval"), null));
        Assert.Empty(ProcNoticeRules.Recipients("due", Proc("resolving"), null));
    }

    [Fact]
    public void Live_import_and_line_up_go_to_the_people_named()
    {
        var crew = new[] { "op.one@example.com", "OP.ONE@example.com", "op.two@example.com", "" };
        Assert.Equal(new[] { "op.one@example.com", "op.two@example.com" }, ProcNoticeRules.Recipients("live", Proc("approved"), Ap1.Email, crew));
        Assert.Equal(new[] { Owner.Email }, ProcNoticeRules.Recipients("import_done", Proc("draft"), Owner.Email, new[] { Owner.Email })); // the importer is told about their own import
        Assert.Equal(new[] { "panel.op@example.com" }, ProcNoticeRules.Recipients("lu_not", Proc("approved"), "field.op@example.com", new[] { "panel.op@example.com" }));
        Assert.Empty(ProcNoticeRules.Recipients("lu_not", Proc("approved"), "panel.op@example.com", new[] { "panel.op@example.com" }));
    }

    [Theory]
    [InlineData(true, "draft", false, true)]
    [InlineData(true, "in_review", false, true)]
    [InlineData(false, "approved", false, true)]
    [InlineData(false, "in_review", false, false)] // an operator can't open a procedure in review: no notice
    [InlineData(false, "awaiting_approval", false, false)]
    [InlineData(false, "superseded", false, false)]
    [InlineData(true, "approved", true, false)] // deleted: nobody
    public void Nobody_is_told_about_a_procedure_they_cant_open(bool docs, string status, bool deleted, bool open)
    {
        Assert.Equal(open, ProcNoticeRules.CanOpen(docs, status, deleted));
    }

    [Fact]
    public void Email_and_Teams_stay_off_while_the_server_switch_is_off()
    {
        var on = new ProcNoticeChanDoc { Email = true, Teams = true };
        Assert.Equal((false, false), ProcNoticeRules.Channels("review_asked", false, on, null));
        // on: the defaults (email on for the review events, Teams off), then the company, then the person
        Assert.Equal((true, false), ProcNoticeRules.Channels("review_asked", true, null, null));
        Assert.Equal((false, false), ProcNoticeRules.Channels("approved", true, null, null));
        Assert.Equal((false, false), ProcNoticeRules.Channels("review_asked", true, new ProcNoticeChanDoc { Email = false }, new ProcNoticePrefs { Email = { ["review_asked"] = true } }));
        Assert.Equal((false, true), ProcNoticeRules.Channels("review_asked", true, on, new ProcNoticePrefs { Email = { ["review_asked"] = false } }));
    }

    [Fact]
    public void Mentions_are_matched_by_full_name()
    {
        var people = new[] { P("Ada Obi"), P("Ada Obiora"), P("Ben Reviewer") };
        Assert.Equal(new[] { "ada.obiora@example.com" }, ProcNoticeRules.Mentioned("thanks @Ada Obiora, see 4.1", people));
        Assert.Equal(new[] { "ada.obi@example.com", "ben.reviewer@example.com" }, ProcNoticeRules.Mentioned("@ada obi and @Ben Reviewer: agreed", people).OrderBy(x => x));
        Assert.Empty(ProcNoticeRules.Mentioned("email ada.obi@example.com", people));
    }

    [Fact]
    public void Sentences_read_as_the_brief_says()
    {
        var p = new Dictionary<string, string> { ["title"] = "Test start-up", ["rev"] = "2", ["prevRev"] = "1", ["steps"] = "106", ["flags"] = "2", ["changes"] = "1", ["comments"] = "3" };
        Assert.Equal("Test start-up Rev 2 is now live and replaces Rev 1.", ProcNoticeRules.Sentence("live", null, p));
        Assert.Equal("Import of Test start-up finished: 106 steps, 2 items to check.", ProcNoticeRules.Sentence("import_done", null, p));
        Assert.Equal("Ada Reviewer finished their review of Test start-up: 1 change, 3 comments.", ProcNoticeRules.Sentence("reviewer_done", "Ada Reviewer", p));
        Assert.Equal(120, ProcNoticeRules.Quote(new string('x', 300)).Length);
        var due = new Dictionary<string, string> { ["title"] = "Test start-up", ["due"] = "2027-01-06", ["days"] = "2", ["what"] = "review" };
        Assert.Equal("Your review of Test start-up is due in 2 days.", ProcNoticeRules.Sentence("due", null, due));
        Assert.Equal("reply", ProcNoticeRules.Group("mention"));
        Assert.Equal(10, ProcNoticeRules.Types.Select(ProcNoticeRules.Group).Distinct().Count()); // the ten rows of screen 84b
    }
}
