using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Jetty3.Api.Services;

namespace Jetty3.Api.Endpoints;

public record LocalLoginRequest(string Username, string Password);
public record DevLoginRequest(string Email);
public record CasLoginRequest(string Ticket, string Service, string? State);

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
            });
        }).AllowAnonymous();

        // Partner / contractor accounts (username = email, password set by the owner in Editors & access).
        app.MapPost("/api/auth/local", async (LocalLoginRequest req, AccessService access, LocalTokenService tokens, IConfiguration cfg) =>
        {
            if (!cfg.GetValue("Auth:EnablePartnerLogin", true)) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrEmpty(req.Password)) return Results.Unauthorized();
            var u = await access.VerifyLocalAsync(req.Username, req.Password);
            if (u == null) return Results.Unauthorized();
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
            var (token, exp) = tokens.Issue(email, name, "cas", TimeSpan.FromHours(cfg.GetValue("Auth:LocalTokenHours", 12)));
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

        app.MapGet("/api/me", async (HttpContext http, AccessService access) =>
        {
            var role = await access.RoleOfAsync(http.User);
            return Results.Ok(new
            {
                email = http.User.Email(), name = http.User.DisplayName(), role,
                canEdit = role is "owner" or "editor", isOwner = role == "owner", authType = http.User.AuthType(),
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
    }
}
