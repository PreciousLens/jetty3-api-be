using Jetty3.Api.Data;
using MongoDB.Driver;

namespace Jetty3.Api.Services;

/// <summary>Stand-in people for trying a procedure's whole cycle on live without real colleagues (brief §6): authors,
/// reviewers, approvers and a run crew.
/// Only an administrator can switch to them (POST /api/auth/test-as); nobody can sign in as them otherwise (no password, no
/// Entra account). Their addresses are on ".invalid", a domain reserved so that no mail can ever be delivered to it, and the
/// notices never compose an email or Teams message for them. People who aren't administrators never see them in a list.</summary>
public static class TestAccounts
{
    public const string Domain = "t7-test.invalid";
    /// <summary>Each account: its key (what the page sends), address, name and the Procedures rights it has besides "see".
    /// Enough people to try every path: two authors, three reviewers, three approvers, and a crew to run an approved procedure.
    /// To add another, add a line.</summary>
    public static readonly (string Key, string Email, string Name, string[] Rights)[] All =
    {
        ("author1", "test.author1@" + Domain, "Test Author 1", new[] { "write", "own" }), // owns procedures: also starts revisions and can edit anyone's draft
        ("author2", "test.author2@" + Domain, "Test Author 2", new[] { "write" }),        // writes only their own drafts
        ("reviewer1", "test.reviewer1@" + Domain, "Test Reviewer 1", new[] { "review" }),
        ("reviewer2", "test.reviewer2@" + Domain, "Test Reviewer 2", new[] { "review" }),
        ("reviewer3", "test.reviewer3@" + Domain, "Test Reviewer 3", new[] { "review" }),
        ("approver1", "test.approver1@" + Domain, "Test Approver 1", new[] { "approve" }),
        ("approver2", "test.approver2@" + Domain, "Test Approver 2", new[] { "approve" }),
        ("approver3", "test.approver3@" + Domain, "Test Approver 3", new[] { "approve" }),
        ("operator1", "test.operator1@" + Domain, "Test Operator 1", new[] { "perform" }),
        ("operator2", "test.operator2@" + Domain, "Test Operator 2", new[] { "perform" }),
        ("supervisor", "test.supervisor@" + Domain, "Test Supervisor", new[] { "perform", "verify", "redo", "release", "closeout" }),
    };
    public static readonly IReadOnlyDictionary<string, (string Email, string Name)> ByKey = All.ToDictionary(x => x.Key, x => (x.Email, x.Name));
    public static string Reviewer => ByKey["reviewer1"].Email;
    public static string Approver => ByKey["approver1"].Email;

    /// <summary>A test account's Procedures rights, fixed whatever the workspace's role settings say: an author writes, a reviewer
    /// reviews, an approver approves, and each can see approved procedures. null for everyone else, and for an unknown
    /// address on the test domain (which gets "see" only).</summary>
    public static HashSet<string>? PermsFor(string? email)
    {
        var e = (email ?? "").Trim().ToLowerInvariant();
        if (!IsTest(e)) return null;
        var ps = new HashSet<string> { "see" };
        foreach (var a in All) if (a.Email == e) ps.UnionWith(a.Rights);
        return ps;
    }

    public static bool IsTest(string? email) => (email ?? "").Trim().EndsWith("@" + Domain, StringComparison.OrdinalIgnoreCase);

    /// <summary>No mail server exists for a ".invalid" address (RFC 2606); the mailer refuses them outright as well.</summary>
    public static bool Undeliverable(string? email) => (email ?? "").Trim().TrimEnd('>').EndsWith(".invalid", StringComparison.OrdinalIgnoreCase);

    /// <summary>Lists shown to people who aren't administrators leave the test accounts out.</summary>
    public static IEnumerable<T> HideFrom<T>(this IEnumerable<T> xs, bool isAdmin, Func<T, string?> email) => isAdmin ? xs : xs.Where(x => !IsTest(email(x)));

    /// <summary>The account's directory row and its Jetty 3 role, made the first time an administrator switches to it. The role is
    /// Viewer, so it can change nothing outside Procedures; its Procedures rights come from PermsFor.</summary>
    public static async Task EnsureAsync(MongoStore db, string key, string by)
    {
        var (email, name) = ByKey[key];
        if (!await db.Users.Find(x => x.Email == email).AnyAsync())
            await db.UpsertUserAsync(new AppUser { Email = email, DisplayName = name, Role = Roles.Viewer, Department = "Test account", DepartmentByAdmin = true, CreatedBy = by });
        var id = WorkspaceMember.Key(Ws.Jetty3, email);
        if (!await db.Members.Find(x => x.Id == id).AnyAsync())
        {
            var m = new WorkspaceMember { WorkspaceId = Ws.Jetty3, Email = email, Role = WsRoles.Viewer, UpdatedBy = by };
            m.EnsureId();
            await db.Members.InsertOneAsync(m);
        }
    }
}
