using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Endpoints;

public record LocalLoginRequest(string Username, string Password);
public record DevLoginRequest(string Email);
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
        app.MapPost("/api/auth/local", async (LocalLoginRequest req, AccessService access, LocalTokenService tokens, IConfiguration cfg, AppDbContext db, IDataProtectionProvider dp) =>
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
            var tracked = await db.Users.FirstAsync(x => x.Email == u.Email);
            tracked.TotpSecret = dp.CreateProtector("Jetty3.Totp").Protect(secret); tracked.TotpEnabled = false; tracked.TotpLastStep = 0;
            await db.SaveChangesAsync();
            var issuer = cfg["App:Name"] ?? "T7 Commissioning & Start-Up";
            return Results.Ok(new { mfa = "setup", ticket, secret, uri = Totp.Uri(issuer, u.Email, secret) });
        }).AllowAnonymous().RequireRateLimiting("login");

        app.MapPost("/api/auth/local/2fa", async (TwoFactorRequest req, LocalTokenService tokens, IConfiguration cfg, AppDbContext db, IDataProtectionProvider dp) =>
        {
            var email = tokens.ReadMfaTicket(req.Ticket ?? "");
            if (email == null) return Results.Json(new { message = "That took too long. Sign in again." }, statusCode: 401);
            var u = await db.Users.FirstOrDefaultAsync(x => x.Email == email && x.IsLocal);
            if (u?.TotpSecret == null || u.Status == "suspended" || u.LockedUntil > DateTime.UtcNow) return Results.Unauthorized();
            string secret;
            try { secret = dp.CreateProtector("Jetty3.Totp").Unprotect(u.TotpSecret); } catch { return Results.Unauthorized(); }
            var step = Totp.Verify(secret, req.Code ?? "", u.TotpLastStep);
            if (step == null)
            {
                u.FailedLogins++;
                if (u.FailedLogins >= 5) { u.LockedUntil = DateTime.UtcNow.AddMinutes(15); u.FailedLogins = 0; }
                await db.SaveChangesAsync();
                return Results.Json(new { message = "That code isn't right. Check the time on your phone and try the next code." }, statusCode: 401);
            }
            var firstTime = !u.TotpEnabled;
            u.TotpEnabled = true; u.TotpLastStep = step.Value; u.FailedLogins = 0;
            if (firstTime) db.Audit.Add(new AuditEntry { Actor = u.Email, ActorName = u.DisplayName, Action = "2fa.setup", Detail = $"{(string.IsNullOrEmpty(u.DisplayName) ? u.Email : u.DisplayName)} set up two-step sign-in" });
            await db.SaveChangesAsync();
            var (token, exp) = tokens.Issue(u.Email, u.DisplayName, "local", TimeSpan.FromHours(cfg.GetValue("Auth:LocalTokenHours", 12)));
            return Results.Ok(new { token, expiresAt = exp });
        }).AllowAnonymous().RequireRateLimiting("login");

        // NLNG CAS: browser returns with a one-time ticket; validate server-side, then issue our JWT.
        app.MapPost("/api/auth/cas", async (CasLoginRequest req, LocalTokenService tokens, IConfiguration cfg, IHttpClientFactory http) =>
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
            var body = await res.Content.ReadFromJsonAsync<CasValidateResponse>();
            if (!res.IsSuccessStatusCode || body is null || !body.IsValid || body.User is null)
                return Results.Unauthorized();

            var email = (body.User.Email ?? "").Trim().ToLowerInvariant();
            if (email.Length == 0) return Results.Unauthorized();
            var name = string.IsNullOrWhiteSpace(body.User.DisplayName) ? email : body.User.DisplayName!.Trim();
            // department and ref indicator come from NLNG sign-in when CAS sends them (they keep the directory up to date)
            var extra = new Dictionary<string, string> { ["department"] = body.User.Department ?? "", ["ref_ind"] = body.User.RefInd ?? "" };
            var (token, exp) = tokens.Issue(email, name, "cas", TimeSpan.FromHours(cfg.GetValue("Auth:LocalTokenHours", 12)), extra);
            return Results.Ok(new { token, expiresAt = exp, email, name });
        }).AllowAnonymous().RequireRateLimiting("login");

        // Development only: one-click sign-in without Entra ID / CAS. Never enabled in Production.
        if (devLoginEnabled)
            app.MapPost("/api/auth/dev", (DevLoginRequest req, LocalTokenService tokens) =>
            {
                var email = (req.Email ?? "").Trim().ToLowerInvariant();
                if (email.Length == 0) return Results.BadRequest();
                var (token, exp) = tokens.Issue(email, email, "dev", TimeSpan.FromHours(8));
                return Results.Ok(new { token, expiresAt = exp });
            }).AllowAnonymous();

        // Who am I: role in every workspace I can see (roles), whether I'm the administrator, and my own preferences.
        // role / canEdit / isOwner describe Jetty 3, as before. Every call also refreshes the directory from the sign-in.
        app.MapGet("/api/me", async (HttpContext http, AccessService access, AppDbContext db) =>
        {
            await access.TouchAsync(http.User);
            var roles = await access.RolesAsync(http.User);
            var isAdmin = await access.IsAdminAsync(http.User);
            var j3 = roles.GetValueOrDefault(Ws.Jetty3);
            var prefs = await db.Prefs.AsNoTracking().FirstOrDefaultAsync(x => x.Email == http.User.Email());
            var self = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Email == http.User.Email());
            var admin = await db.Users.AsNoTracking().Where(x => x.IsAdmin).Select(x => new { x.Email, x.DisplayName }).FirstOrDefaultAsync();
            return Results.Ok(new
            {
                email = http.User.Email(), name = http.User.DisplayName(), role = await access.RoleOfAsync(http.User),
                canEdit = WsRoles.CanWrite(j3), isOwner = WsRoles.CanManage(j3), authType = http.User.AuthType(),
                isAdmin, roles, prefs = AccessEndpoints.Raw(prefs?.Json ?? "{}"),
                suspended = self?.Status == "suspended" || (self?.AccessEnds is { } end && end.Date < DateTime.UtcNow.Date),
                adminName = admin == null ? "" : string.IsNullOrWhiteSpace(admin.DisplayName) ? AccessEndpoints.NameFromEmail(admin.Email) : admin.DisplayName,
            });
        }).RequireAuthorization();
    }

    private sealed class CasValidateResponse
    {
        [JsonPropertyName("isValid")] public bool IsValid { get; set; }
        [JsonPropertyName("user")] public CasUser? User { get; set; }
        [JsonPropertyName("errorMessage")] public string? ErrorMessage { get; set; }
    }
    private sealed class CasUser
    {
        [JsonPropertyName("userId")] public string? UserId { get; set; }
        [JsonPropertyName("email")] public string? Email { get; set; }
        [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
        /// <summary>Optional: only used if NLNG CAS returns them (IT to confirm the field names).</summary>
        [JsonPropertyName("department")] public string? Department { get; set; }
        [JsonPropertyName("refIndicator")] public string? RefInd { get; set; }
    }
}
