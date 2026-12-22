using System.Security.Claims;
using System.Text.Json.Nodes;
using Jetty3.Api.Data;

namespace Jetty3.Api.Services;

/// <summary>
/// LOG ONLY (Dec 2026). The app saves the whole workspace document, so the save endpoints can only check that a role may
/// edit at all. A Contributor is meant to add actions and change only the ones they raised or own (Settings › Roles &amp;
/// permissions). After each Contributor save this compares the document before and after and logs, as a warning, anything
/// those permissions don't allow. Nothing is blocked: the log shows whether enforcing the rules would stop legitimate work
/// before anyone switches enforcement on. It never throws, so it can't break a save.
/// </summary>
public static class EditAudit
{
    /// <summary>Whole sections of the document and the permission that covers changing them.</summary>
    private static readonly (string Key, string Perm)[] Sections =
    [
        ("tasks", "schedule.1"), ("schPhases", "schedule.1"),
        ("risks", "risk.4"),
        ("org", "org.1"), ("wefs", "org.1"), ("blocks", "org.1"), ("owl", "org.1"), ("docs", "org.1"),
        ("cd", "cool.1"),
    ];

    public static async Task CheckAsync(string ws, string before, string after, ClaimsPrincipal user, AccessService access, ILogger log)
    {
        try
        {
            var role = await access.RoleInAsync(user, ws);
            if (WsRoles.Effective(role) != WsRoles.Contributor) return; // custom roles that work like a Contributor too
            if (JsonNode.Parse(before) is not JsonObject a || JsonNode.Parse(after) is not JsonObject b) return;
            var email = (user.Email() ?? "").Trim().ToLowerInvariant();
            var names = FollowUps.NamesOf(b, email, user.DisplayName());
            var found = new List<string>();

            var old = new Dictionary<string, JsonObject>();
            foreach (var it in FollowUps.Items(a)) { var id = FollowUps.Str(it["id"]); if (id.Length > 0) old.TryAdd(id, it); }
            bool Raised(JsonObject it) => email.Length > 0 && string.Equals(FollowUps.Str(it["raisedBy"]).Trim(), email, StringComparison.OrdinalIgnoreCase);
            string Title(JsonObject it) { var t = FollowUps.Str(it["title"]).Trim(); return t.Length > 60 ? t[..60] + "…" : t; }

            foreach (var it in FollowUps.Items(b))
            {
                var id = FollowUps.Str(it["id"]);
                if (!old.Remove(id, out var o))
                {
                    if (!await access.AllowedAsync(role, ws, "cadence.1")) found.Add($"added action {id}");
                    continue;
                }
                if (JsonNode.DeepEquals(o, it) || await access.AllowedAsync(role, ws, "cadence.4")) continue;
                // judged on the action as it was, so taking over someone else's action counts against it
                if (Raised(o) && await access.AllowedAsync(role, ws, "cadence.3")) continue;
                if (FollowUps.Owners(o).Any(names.Contains) && await access.AllowedAsync(role, ws, "cadence.2")) continue;
                found.Add($"changed someone else's action {id} \"{Title(o)}\"");
            }
            foreach (var (id, o) in old)
                if (!Raised(o) && !await access.AllowedAsync(role, ws, "cadence.5")) found.Add($"deleted action {id} \"{Title(o)}\"");

            foreach (var (key, perm) in Sections)
                if (!JsonNode.DeepEquals(a[key], b[key]) && !await access.AllowedAsync(role, ws, perm)) found.Add($"changed {key} (needs {perm})");

            if (found.Count > 0)
                log.LogWarning("EditAudit (log only, nothing blocked): {By} saved as Contributor in {Ws}: {Found}",
                    email, ws, string.Join("; ", found.Take(20)) + (found.Count > 20 ? $"; and {found.Count - 20} more" : ""));
        }
        catch (Exception e) { log.LogWarning(e, "EditAudit could not check a save in {Ws}", ws); }
    }
}
