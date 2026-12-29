using System.Net.Http.Json;
using System.Text.Json;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

public record LocalLoginRequest(string Username, string Password);
public record DevLoginRequest(string Email);
public record TestAsRequest(string? Who);
public record CasLoginRequest(string Ticket, string Service, string? State);
public record TwoFactorRequest(string Ticket, string Code);

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app, bool devLoginEnabled)
    {
        // Public settings the React app needs before anyone signs in (no secrets here).
        app.MapGet("/api/config", (IConfiguration cfg) =>
        {
            var casId = cfg["Cas:ClientId"];
            var casBase = (cfg["Cas:BaseUrl"] ?? "").TrimEnd('/');
            var entraId = cfg["Spa:ClientId"] ?? cfg["AzureAd:ClientId"];
            var tenant = cfg["AzureAd:TenantId"];
            var apiClient = cfg["AzureAd:ClientId"];
            var scope = cfg["Spa:ApiScope"] ?? (string.IsNullOrEmpty(apiClient) ? null : $"api://{apiClient}/access_as_user");
            var authMode = !string.IsNullOrWhiteSpace(casId) && !string.IsNullOrWhiteSpace(casBase) ? "cas"
                : (devLoginEnabled && string.IsNullOrEmpty(entraId) ? "dev" : "entra");
            var casService = cfg["Cas:ServiceUrl"];
            return Results.Ok(new
            {
                authMode,
                clientId = authMode == "cas" ? casId : entraId,
                tenantId = tenant,
                apiScope = scope,
                casBaseUrl = authMode == "cas" ? casBase : null,
                casAppName = cfg["Cas:AppName"],
                // Registered CAS callback (must match the app’s webhook/service URL exactly).
                casServiceUrl = authMode == "cas" && !string.IsNullOrWhiteSpace(casService) ? casService : null,
                localLogin = cfg.GetValue("Auth:EnablePartnerLogin", true),
                appName = cfg["App:Name"] ?? "T7 Commissioning & Start-Up",
                // Dev-only escape hatch when CAS is also configured (hold Shift+click or ?dev=1).
                allowDevLogin = devLoginEnabled,
                partnerTwoFactor = cfg.GetValue("Auth:PartnerTwoFactor", true),
            });
        }).AllowAnonymous();

        // Partner / contractor accounts: username = e-mail, password set by the administrator in Settings › People.
        // With Auth:PartnerTwoFactor (on by default) the password alone gives a 5-minute ticket; the code from an
        // authenticator app then gives the real token. First sign-in: the app shows a QR code to set the authenticator up.
        app.MapPost("/api/auth/local", async (LocalLoginRequest req, AccessService access, LocalTokenService tokens, IConfiguration cfg, MongoStore db, IDataProtectionProvider dp) =>
        {
            if (!cfg.GetValue("Auth:EnablePartnerLogin", true)) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrEmpty(req.Password)) return Results.Unauthorized();
            var u = await access.VerifyLocalAsync(req.Username, req.Password);
            if (u == null) return Results.Unauthorized();
            if (!cfg.GetValue("Auth:PartnerTwoFactor", true))
            {
                var (token, exp) = tokens.Issue(u.Email, u.DisplayName, "local", TimeSpan.FromHours(cfg.GetValue("Auth:LocalTokenHours", 12)));
                return Results.Ok(new { token, expiresAt = exp });
            }
            var ticket = tokens.IssueMfaTicket(u.Email);
            if (u.TotpEnabled && u.TotpSecret != null) return Results.Ok(new { mfa = "code", ticket });
            // not set up yet (or reset by the administrator): a new secret, kept encrypted until the first code proves it
            var secret = Totp.NewSecret();
            var tracked = await db.Users.Find(x => x.Email == u.Email).FirstAsync();
            tracked.TotpSecret = dp.CreateProtector("Jetty3.Totp").Protect(secret); tracked.TotpEnabled = false; tracked.TotpLastStep = 0;
            await db.UpsertUserAsync(tracked);
            var issuer = cfg["App:Name"] ?? "T7 Commissioning & Start-Up";
            return Results.Ok(new { mfa = "setup", ticket, secret, uri = Totp.Uri(issuer, u.Email, secret) });
        }).AllowAnonymous().RequireRateLimiting("login");

        app.MapPost("/api/auth/local/2fa", async (TwoFactorRequest req, LocalTokenService tokens, IConfiguration cfg, MongoStore db, IDataProtectionProvider dp) =>
        {
            var email = tokens.ReadMfaTicket(req.Ticket ?? "");
            if (email == null) return Results.Json(new { message = "That took too long. Sign in again." }, statusCode: 401);
            var u = await db.Users.Find(x => x.Email == email && x.IsLocal).FirstOrDefaultAsync();
            if (u?.TotpSecret == null || u.Status == "suspended" || u.LockedUntil > DateTime.UtcNow) return Results.Unauthorized();
            string secret;
            try { secret = dp.CreateProtector("Jetty3.Totp").Unprotect(u.TotpSecret); } catch { return Results.Unauthorized(); }
            var step = Totp.Verify(secret, req.Code ?? "", u.TotpLastStep);
            if (step == null)
            {
                u.FailedLogins++;
                if (u.FailedLogins >= 5) { u.LockedUntil = DateTime.UtcNow.AddMinutes(15); u.FailedLogins = 0; }
                await db.UpsertUserAsync(u);
                return Results.Json(new { message = "That code isn't right. Check the time on your phone and try the next code." }, statusCode: 401);
            }
            var firstTime = !u.TotpEnabled;
            u.TotpEnabled = true; u.TotpLastStep = step.Value; u.FailedLogins = 0;
            if (firstTime) await db.InsertAuditAsync(new AuditEntry { Actor = u.Email, ActorName = u.DisplayName, Action = "2fa.setup", Detail = $"{(string.IsNullOrEmpty(u.DisplayName) ? u.Email : u.DisplayName)} set up two-step sign-in" });
            await db.UpsertUserAsync(u);
            var (token, exp) = tokens.Issue(u.Email, u.DisplayName, "local", TimeSpan.FromHours(cfg.GetValue("Auth:LocalTokenHours", 12)));
            return Results.Ok(new { token, expiresAt = exp });
        }).AllowAnonymous().RequireRateLimiting("login");

        // NLNG CAS: browser returns with a one-time ticket; validate server-side, upsert directory (admin + profile), then issue our JWT.
        app.MapPost("/api/auth/cas", async (CasLoginRequest req, LocalTokenService tokens, IConfiguration cfg, IHttpClientFactory http, AccessService access) =>
        {
            var casId = cfg["Cas:ClientId"];
            var casSecret = cfg["Cas:ClientSecret"];
            var casBase = (cfg["Cas:BaseUrl"] ?? "").TrimEnd('/');
            if (string.IsNullOrWhiteSpace(casId) || string.IsNullOrWhiteSpace(casBase))
                return Results.Problem("CAS is not configured.", statusCode: 503);
            if (string.IsNullOrWhiteSpace(casSecret))
                return Results.Problem("CAS client secret is not configured on the server (Cas:ClientSecret).", statusCode: 503);
            if (string.IsNullOrWhiteSpace(req.Ticket) || string.IsNullOrWhiteSpace(req.Service))
                return Results.BadRequest(new { message = "ticket and service are required" });

            var client = http.CreateClient("cas");
            using var res = await client.PostAsJsonAsync($"{casBase}/cas/validate", new
            {
                ticket = req.Ticket.Trim(),
                service = req.Service.Trim(),
                applicationId = casId,
                applicationSecret = casSecret,
            });
            await using var stream = await res.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!res.IsSuccessStatusCode || !CasProfile.TryParse(doc.RootElement, out var profile) || profile == null)
                return Results.Unauthorized();

            var email = profile.Email;
            if (email.Length == 0) return Results.Unauthorized();
            var name = profile.DisplayName.Length > 0 ? profile.DisplayName : email;

            // Persist SSO profile immediately (fills empty dept/ref/name; promotes Access:Admin).
            await access.SyncFromSsoAsync(email, profile.DisplayName, profile.Department, profile.RefInd, "cas");

            var extra = new Dictionary<string, string>();
            if (profile.Department.Length > 0) extra["department"] = profile.Department;
            if (profile.RefInd.Length > 0) extra["ref_ind"] = profile.RefInd;
            var (token, exp) = tokens.Issue(email, name, "cas", TimeSpan.FromHours(cfg.GetValue("Auth:LocalTokenHours", 12)), extra);
            return Results.Ok(new { token, expiresAt = exp, email, name });
        }).AllowAnonymous().RequireRateLimiting("login");

        // Development only: one-click sign-in without Entra ID / CAS. Never enabled in Production.
        if (devLoginEnabled)
            app.MapPost("/api/auth/dev", async (DevLoginRequest req, LocalTokenService tokens, AccessService access) =>
            {
                var email = (req.Email ?? "").Trim().ToLowerInvariant();
                if (email.Length == 0) return Results.BadRequest();
                await access.SyncFromSsoAsync(email, email, null, null, "dev");
                var (token, exp) = tokens.Issue(email, email, "dev", TimeSpan.FromHours(8));
                return Results.Ok(new { token, expiresAt = exp });
            }).AllowAnonymous();

        // Switch to a test account (brief §6): administrators only, signed in as themselves (a test account can't switch on).
        // A short sign-in for the Test Authors, Reviewers, Approvers, Operators or Supervisor; the page keeps the administrator's own sign-in to switch back.
        app.MapPost("/api/auth/test-as", async (TestAsRequest req, HttpContext http, AccessService access, LocalTokenService tokens, MongoStore db) =>
        {
            if (TestAccounts.IsTest(http.User.Email()) || !await access.IsAdminAsync(http.User))
                return Results.Json(new { message = "Only an administrator can switch to a test account." }, statusCode: 403);
            var key = (req.Who ?? "").Trim().ToLowerInvariant();
            if (!TestAccounts.ByKey.TryGetValue(key, out var t)) return Results.BadRequest(new { message = "Choose a test account: author1–2, reviewer1–3, approver1–3, operator1–2 or supervisor." });
            await TestAccounts.EnsureAsync(db, key, http.User.Email());
            var (token, exp) = tokens.Issue(t.Email, t.Name, "test", TimeSpan.FromHours(8));
            await access.AuditAsync(http.User, Ws.Jetty3, "auth.test-as", $"switched to {t.Name}");
            return Results.Ok(new { token, expiresAt = exp, email = t.Email, name = t.Name });
        }).RequireAuthorization();

        // Who am I: role in every workspace I can see (roles), whether I'm the administrator, and my own preferences.
        // role / canEdit / isOwner describe Jetty 3, as before. Every call also refreshes the directory from the sign-in.
        app.MapGet("/api/me", async (HttpContext http, AccessService access, MongoStore db) =>
        {
            // Directory touch + roles in parallel with prefs/admin lookup (roles already loads the user row).
            var myEmail = http.User.Email();
            var touchTask = access.TouchAsync(http.User);
            var rolesTask = access.RolesAsync(http.User);
            var prefsTask = db.Prefs.Find(x => x.Email == myEmail).FirstOrDefaultAsync();
            var adminTask = db.Users.Find(x => x.IsAdmin).Project(x => new { x.Email, x.DisplayName }).FirstOrDefaultAsync();
            await Task.WhenAll(touchTask, rolesTask, prefsTask, adminTask);
            var roles = await rolesTask;
            var prefs = await prefsTask;
            var admin = await adminTask;
            var isAdmin = roles.Values.Any(r => r == WsRoles.Admin);
            var j3 = roles.GetValueOrDefault(Ws.Jetty3);
            var self = await db.Users.Find(x => x.Email == myEmail).Project(x => new { x.Department, x.RefInd, x.Status, x.AccessEnds }).FirstOrDefaultAsync();
            var role = j3 is WsRoles.Admin or WsRoles.Owner ? Roles.Owner : WsRoles.CanWrite(j3) ? Roles.Editor : Roles.Viewer;
            return Results.Ok(new
            {
                email = myEmail, name = http.User.DisplayName(), role,
                canEdit = WsRoles.CanWrite(j3), isOwner = WsRoles.CanManage(j3), authType = http.User.AuthType(),
                // roles: what each role works like (the page's rules only know the built-in roles);
                // roleNames: the name to show where a custom role is held
                isAdmin, roles = roles.ToDictionary(x => x.Key, x => WsRoles.Effective(x.Value) ?? x.Value),
                roleNames = roles.Where(x => WsRoles.IsCustom(x.Value)).ToDictionary(x => x.Key, x => WsRoles.NameOf(x.Value)),
                prefs = AccessEndpoints.Raw(prefs?.Json ?? "{}"),
                department = self?.Department ?? "",
                refInd = self?.RefInd ?? "",
                suspended = self?.Status == "suspended" || (self?.AccessEnds is { } end && end.Date < DateTime.UtcNow.Date),
                // Procedures: false while it is limited to administrators and this person isn't one (the side menu hides it)
                proc = await access.ProceduresOpenAsync(http.User),
                // a test account (brief §6): the page shows who is being tested as, with Switch back
                test = TestAccounts.IsTest(myEmail),
                adminName = admin == null ? "" : string.IsNullOrWhiteSpace(admin.DisplayName) ? AccessEndpoints.NameFromEmail(admin.Email) : PersonName.Clean(admin.DisplayName),
            });
        }).RequireAuthorization();
    }

    /// <summary>Reads NLNG CAS /cas/validate user payload with several possible field names.</summary>
    private static class CasProfile
    {
        public sealed record Profile(string Email, string DisplayName, string Department, string RefInd);

        public static bool TryParse(JsonElement root, out Profile? profile)
        {
            profile = null;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("isValid", out var iv) && iv.ValueKind == JsonValueKind.False) return false;
            if (!root.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.Object) return false;

            var email = First(user, "email", "mail", "userPrincipalName", "upn");
            if (email.Length == 0) email = First(user, "userId", "id");
            email = email.Trim().ToLowerInvariant();
            if (!email.Contains('@')) return false;

            var name = First(user, "displayName", "name", "fullName", "givenName");
            var dept = First(user, "department", "departmentName", "dept", "division", "organisation", "organization");
            var refInd = First(user, "refIndicator", "refInd", "ref_ind", "ref", "employeeId", "staffId", "personnelNumber");

            profile = new Profile(email, name, dept, refInd);
            return true;
        }

        private static string First(JsonElement obj, params string[] names)
        {
            foreach (var n in names)
            {
                if (!obj.TryGetProperty(n, out var p)) continue;
                var s = p.ValueKind switch
                {
                    JsonValueKind.String => p.GetString() ?? "",
                    JsonValueKind.Number => p.ToString(),
                    _ => "",
                };
                s = s.Trim();
                if (s.Length > 0) return s;
            }
            // case-insensitive fallback
            foreach (var prop in obj.EnumerateObject())
            {
                foreach (var n in names)
                {
                    if (!prop.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) continue;
                    var s = prop.Value.ValueKind == JsonValueKind.String ? (prop.Value.GetString() ?? "").Trim() : prop.Value.ToString().Trim();
                    if (s.Length > 0) return s;
                }
            }
            return "";
        }
    }
}
