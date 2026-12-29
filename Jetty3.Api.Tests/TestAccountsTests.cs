using Jetty3.Api.Services;

namespace Jetty3.Api.Tests;

/// <summary>The Procedures test accounts (brief §6): fixed addresses on a domain that can't receive mail, hidden from people who
/// aren't administrators. Made-up people only.</summary>
public class TestAccountsTests
{
    [Fact]
    public void The_two_accounts_are_on_the_reserved_invalid_domain()
    {
        Assert.Equal(new[] { "approver", "reviewer" }, TestAccounts.ByKey.Keys.OrderBy(x => x));
        Assert.Equal(("test.reviewer@t7-test.invalid", "Test Reviewer"), TestAccounts.ByKey["reviewer"]);
        Assert.Equal(("test.approver@t7-test.invalid", "Test Approver"), TestAccounts.ByKey["approver"]);
        Assert.All(TestAccounts.ByKey.Values, t => Assert.True(TestAccounts.Undeliverable(t.Email)));
    }

    [Theory]
    [InlineData("test.reviewer@t7-test.invalid", true)]
    [InlineData("TEST.APPROVER@T7-TEST.INVALID ", true)]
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
