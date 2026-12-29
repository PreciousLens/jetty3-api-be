using Jetty3.Api.Data;
using MongoDB.Driver;

namespace Jetty3.Api.Services;

/// <summary>Two stand-in people for trying a procedure's review and approval on live without real colleagues (brief §6).
/// Only an administrator can switch to them (POST /api/auth/test-as); nobody can sign in as them otherwise (no password, no
/// Entra account). Their addresses are on ".invalid", a domain reserved so that no mail can ever be delivered to it, and the
/// notices never compose an email or Teams message for them. People who aren't administrators never see them in a list.</summary>
public static class TestAccounts
{
    public const string Domain = "t7-test.invalid";
    public const string Reviewer = "test.reviewer@" + Domain, Approver = "test.approver@" + Domain;
    public static readonly IReadOnlyDictionary<string, (string Email, string Name)> ByKey = new Dictionary<string, (string, string)>
    {
        ["reviewer"] = (Reviewer, "Test Reviewer"),
        ["approver"] = (Approver, "Test Approver"),
    };

    public static bool IsTest(string? email) => (email ?? "").Trim().EndsWith("@" + Domain, StringComparison.OrdinalIgnoreCase);

    /// <summary>No mail server exists for a ".invalid" address (RFC 2606); the mailer refuses them outright as well.</summary>
    public static bool Undeliverable(string? email) => (email ?? "").Trim().TrimEnd('>').EndsWith(".invalid", StringComparison.OrdinalIgnoreCase);

    /// <summary>Lists shown to people who aren't administrators leave the test accounts out.</summary>
    public static IEnumerable<T> HideFrom<T>(this IEnumerable<T> xs, bool isAdmin, Func<T, string?> email) => isAdmin ? xs : xs.Where(x => !IsTest(email(x)));

    /// <summary>The account's directory row and its Jetty 3 role, made the first time an administrator switches to it. Signatory
    /// is the role that reviews and approves procedures (and does nothing else) by default.</summary>
    public static async Task EnsureAsync(MongoStore db, string key, string by)
    {
        var (email, name) = ByKey[key];
        if (!await db.Users.Find(x => x.Email == email).AnyAsync())
            await db.UpsertUserAsync(new AppUser { Email = email, DisplayName = name, Role = Roles.Viewer, Department = "Test account", DepartmentByAdmin = true, CreatedBy = by });
        var id = WorkspaceMember.Key(Ws.Jetty3, email);
        if (!await db.Members.Find(x => x.Id == id).AnyAsync())
        {
            var m = new WorkspaceMember { WorkspaceId = Ws.Jetty3, Email = email, Role = WsRoles.Signatory, UpdatedBy = by };
            m.EnsureId();
            await db.Members.InsertOneAsync(m);
        }
    }
}
