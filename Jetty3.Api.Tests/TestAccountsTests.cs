using Jetty3.Api.Services;

namespace Jetty3.Api.Tests;

/// <summary>The Procedures test accounts (brief §6): authors, reviewers, approvers and a run crew at fixed addresses on a domain that can't receive mail, hidden from people who
/// aren't administrators. Made-up people only.</summary>
public class TestAccountsTests
{
    [Fact]
    public void Every_account_is_on_the_reserved_invalid_domain()
    {
        Assert.Equal(new[] { "approver1", "approver2", "approver3", "author1", "author2", "operator1", "operator2", "reviewer1", "reviewer2", "reviewer3", "supervisor" },
            TestAccounts.ByKey.Keys.OrderBy(x => x));
        Assert.Equal(("test.reviewer1@t7-test.invalid", "Test Reviewer 1"), TestAccounts.ByKey["reviewer1"]);
        Assert.Equal(("test.approver3@t7-test.invalid", "Test Approver 3"), TestAccounts.ByKey["approver3"]);
        Assert.All(TestAccounts.ByKey.Values, t => Assert.True(TestAccounts.Undeliverable(t.Email) && TestAccounts.IsTest(t.Email)));
        Assert.Equal(TestAccounts.All.Length, TestAccounts.All.Select(x => x.Email).Distinct().Count());
    }

    [Theory]
    [InlineData("test.author1@t7-test.invalid", "own,see,write")]
    [InlineData("test.author2@t7-test.invalid", "see,write")]
    [InlineData("test.reviewer2@t7-test.invalid", "review,see")]
    [InlineData("TEST.APPROVER3@T7-TEST.INVALID", "approve,see")]
    [InlineData("test.operator1@t7-test.invalid", "perform,see")]
    [InlineData("test.supervisor@t7-test.invalid", "closeout,perform,redo,release,see,verify")]
    [InlineData("someone.else@t7-test.invalid", "see")]
    public void Each_account_has_only_its_own_procedure_rights(string email, string rights) =>
        Assert.Equal(rights, string.Join(",", TestAccounts.PermsFor(email)!.OrderBy(x => x)));

    [Fact]
    public void Real_people_keep_their_role_rights() => Assert.Null(TestAccounts.PermsFor("ada.reviewer@example.com"));

    [Theory]
    [InlineData("test.reviewer1@t7-test.invalid", true)]
    [InlineData("TEST.APPROVER2@T7-TEST.INVALID ", true)]
    [InlineData("ada.reviewer@example.com", false)]
    [InlineData("someone@t7-test.invalid.example.com", false)]
    [InlineData("t7-test.invalid@example.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsTest_matches_only_the_test_domain(string? email, bool expected) => Assert.Equal(expected, TestAccounts.IsTest(email));

    [Theory]
    [InlineData("test.reviewer@t7-test.invalid", true)]
    [InlineData("anyone@anything.invalid", true)]
    [InlineData("Test Reviewer <test.reviewer@t7-test.invalid>", true)]
    [InlineData("ada.reviewer@example.com", false)]
    [InlineData("invalid@example.com", false)]
    public void The_mailer_refuses_any_invalid_address(string to, bool refused) => Assert.Equal(refused, TestAccounts.Undeliverable(to));

    [Fact]
    public void Lists_hide_them_from_people_who_arent_administrators()
    {
        var people = new[] { "ada.reviewer@example.com", TestAccounts.Reviewer, "ben.reviewer@example.com", TestAccounts.Approver };
        Assert.Equal(new[] { "ada.reviewer@example.com", "ben.reviewer@example.com" }, people.HideFrom(false, x => x));
        Assert.Equal(people, people.HideFrom(true, x => x));
    }
}
