using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Jetty3.Api.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;

namespace Jetty3.Api.Services;

public static class UserClaims
{
    /// <summary>Signed-in user's email (lower-case) from either an Entra ID token or our local token.</summary>
    public static string Email(this ClaimsPrincipal u)
    {
        var v = u.FindFirstValue("preferred_username")
             ?? u.FindFirstValue(ClaimTypes.Upn)
             ?? u.FindFirstValue("upn")
             ?? u.FindFirstValue(ClaimTypes.Email)
             ?? u.FindFirstValue("email")
             ?? u.FindFirstValue(JwtRegisteredClaimNames.Sub)
             ?? u.FindFirstValue(ClaimTypes.NameIdentifier)
             ?? "";
        return v.Trim().ToLowerInvariant();
    }
    /// <summary>The signed-in person's name as people say it ("Oliver Arinze", not "Arinze, Oliver (NPO/231) NLNGBNY").</summary>
    public static string DisplayName(this ClaimsPrincipal u)
    {
        var n = PersonName.Clean(u.RawDisplayName());
        return n.Length > 0 ? n : u.Email();
    }
    /// <summary>The name exactly as the sign-in sent it.</summary>
    public static string RawDisplayName(this ClaimsPrincipal u) =>
        u.FindFirstValue("name") ?? u.FindFirstValue(ClaimTypes.Name) ?? u.Email();
    /// <summary>"local" / "dev" for tokens we issued, otherwise "entra".</summary>
    public static string AuthType(this ClaimsPrincipal u) => u.FindFirstValue("amr_j3") ?? "entra";
}

/// <summary>Issues and describes the API's own JWTs, used for partner (password) accounts and the dev login.</summary>
public class LocalTokenService(IConfiguration cfg)
{
    public const string Issuer = "jetty3-local", Audience = "jetty3-api";
    public SymmetricSecurityKey Key { get; } = new(Encoding.UTF8.GetBytes(SigningKey(cfg)));

    public static string SigningKey(IConfiguration cfg)
    {
        var k = cfg["Auth:LocalSigningKey"];
        if (string.IsNullOrWhiteSpace(k) || k.Length < 32)
            throw new InvalidOperationException("Auth:LocalSigningKey must be set to a random secret of at least 32 characters.");
        return k;
    }

    /// <summary>Audience of the short-lived ticket between a contractor's password and their two-step code.
    /// The API only accepts tokens for <see cref="Audience"/>, so a ticket can't be used to call it.</summary>
    public const string MfaAudience = "jetty3-mfa";

    /// <param name="extra">optional claims from NLNG sign-in, e.g. department and ref_ind</param>
    public (string token, DateTime expiresAt) Issue(string email, string name, string type, TimeSpan life, IDictionary<string, string>? extra = null)
        => Write(email, name, type, life, Audience, extra);

    public string IssueMfaTicket(string email) => Write(email, email, "mfa", TimeSpan.FromMinutes(5), MfaAudience, null).token;

    /// <summary>The e-mail in a valid two-step ticket, or null.</summary>
    public string? ReadMfaTicket(string ticket)
    {
        try
        {
            var p = Validation(); p.ValidAudience = MfaAudience;
            var u = new JwtSecurityTokenHandler { MapInboundClaims = false }.ValidateToken(ticket, p, out _);
            return u.FindFirstValue("amr_j3") == "mfa" ? u.FindFirstValue("email") : null;
        }
        catch { return null; }
    }

    private (string token, DateTime expiresAt) Write(string email, string name, string type, TimeSpan life, string audience, IDictionary<string, string>? extra)
    {
        var exp = DateTime.UtcNow.Add(life);
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, email),
            new("email", email),
            new("name", string.IsNullOrWhiteSpace(name) ? email : name),
            new("amr_j3", type),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
        };
        foreach (var (k, v) in extra ?? new Dictionary<string, string>()) if (!string.IsNullOrWhiteSpace(v)) claims.Add(new Claim(k, v.Trim()));
        var jwt = new JwtSecurityToken(issuer: Issuer, audience: audience, claims: claims,
            notBefore: DateTime.UtcNow, expires: exp,
            signingCredentials: new SigningCredentials(Key, SecurityAlgorithms.HmacSha256));
        return (new JwtSecurityTokenHandler().WriteToken(jwt), exp);
    }

    public TokenValidationParameters Validation() => new()
    {
        ValidIssuer = Issuer, ValidAudience = Audience, IssuerSigningKey = Key,
        ValidateIssuer = true, ValidateAudience = true, ValidateIssuerSigningKey = true, ValidateLifetime = true,
        ClockSkew = TimeSpan.FromMinutes(2), NameClaimType = "name",
    };
}
