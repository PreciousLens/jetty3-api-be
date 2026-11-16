using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Jetty3.Api.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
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
    public static string DisplayName(this ClaimsPrincipal u) =>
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

    public (string token, DateTime expiresAt) Issue(string email, string name, string type, TimeSpan life)
    {
        var exp = DateTime.UtcNow.Add(life);
        var jwt = new JwtSecurityToken(
            issuer: Issuer, audience: Audience,
            claims: new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, email),
                new Claim("email", email),
                new Claim("name", string.IsNullOrWhiteSpace(name) ? email : name),
                new Claim("amr_j3", type),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            },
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

/// <summary>Who may do what. Owner and editors are listed in AppUsers; any other signed-in NLNG user is a viewer.</summary>
public class AccessService(AppDbContext db, IConfiguration cfg, ILogger<AccessService> log)
{
    private static readonly PasswordHasher<AppUser> Hasher = new();

    public async Task<string> RoleOfAsync(ClaimsPrincipal user)
    {
        var email = user.Email();
        if (email.Length == 0) return Roles.Viewer;
        await EnsureOwnerAsync(user);
        var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Email == email);
        return u?.Role ?? Roles.Viewer;
    }
    public async Task<bool> CanEditAsync(ClaimsPrincipal user) => (await RoleOfAsync(user)) is Roles.Owner or Roles.Editor;
    public async Task<bool> IsOwnerAsync(ClaimsPrincipal user) => (await RoleOfAsync(user)) == Roles.Owner;

    /// <summary>First run: the owner comes from Access:InitialOwner. If that isn't configured, the first NLNG (single sign-on)
    /// user to open the app becomes the owner — set Access:InitialOwner in production.</summary>
    public async Task EnsureOwnerAsync(ClaimsPrincipal? user = null)
    {
        if (await db.Users.AnyAsync(x => x.Role == Roles.Owner)) return;
        var initial = (cfg["Access:InitialOwner"] ?? "").Trim().ToLowerInvariant();
        if (initial.Length == 0 && user != null && user.AuthType() != "local") initial = user.Email();
        if (initial.Length == 0) return;
        var existing = await db.Users.FirstOrDefaultAsync(x => x.Email == initial);
        if (existing != null) existing.Role = Roles.Owner;
        else db.Users.Add(new AppUser { Email = initial, Role = Roles.Owner, CreatedBy = "system" });
        try { await db.SaveChangesAsync(); log.LogWarning("Owner set to {Owner}", initial); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); } // another request created the owner at the same moment
    }

    public string HashPassword(AppUser u, string password) => Hasher.HashPassword(u, password);

    /// <summary>Partner sign-in with lock-out after repeated failures.</summary>
    public async Task<AppUser?> VerifyLocalAsync(string email, string password)
    {
        email = email.Trim().ToLowerInvariant();
        var u = await db.Users.FirstOrDefaultAsync(x => x.Email == email && x.IsLocal);
        if (u == null || u.PasswordHash == null) return null;
        if (u.LockedUntil > DateTime.UtcNow) return null;
        var ok = Hasher.VerifyHashedPassword(u, u.PasswordHash, password);
        if (ok == PasswordVerificationResult.Failed)
        {
            u.FailedLogins++;
            if (u.FailedLogins >= 5) { u.LockedUntil = DateTime.UtcNow.AddMinutes(15); u.FailedLogins = 0; }
            await db.SaveChangesAsync();
            return null;
        }
        if (ok == PasswordVerificationResult.SuccessRehashNeeded) u.PasswordHash = Hasher.HashPassword(u, password);
        u.FailedLogins = 0; u.LockedUntil = null;
        await db.SaveChangesAsync();
        return u;
    }
}
