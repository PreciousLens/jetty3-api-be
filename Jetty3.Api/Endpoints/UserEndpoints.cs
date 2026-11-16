using Jetty3.Api.Data;
using Jetty3.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Endpoints;

public record AddUserRequest(string Email, string? Role, string? Name, string? Password);
public record OwnerRequest(string Email);

/// <summary>Editors &amp; access. Everyone signed in can see the list; only the owner can change it.</summary>
public static class UserEndpoints
{
    public static void MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/users").RequireAuthorization();

        g.MapGet("", async (AppDbContext db, AccessService access) =>
        {
            await access.EnsureOwnerAsync();
            var all = await db.Users.AsNoTracking().OrderBy(x => x.Email).ToListAsync();
            return Results.Ok(new
            {
                owner = all.FirstOrDefault(x => x.Role == Roles.Owner)?.Email ?? "",
                users = all.Where(x => x.Role != Roles.Owner).Select(x => new { email = x.Email, name = x.DisplayName, role = x.Role, local = x.IsLocal }),
            });
        });

        g.MapPost("", async (AddUserRequest req, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsOwnerAsync(http.User)) return Results.Json(new { message = "Owner only" }, statusCode: 403);
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            if (!email.Contains('@') || email.Length > 256) return Results.BadRequest(new { message = "Enter a valid email address" });
            if (await db.Users.AnyAsync(x => x.Email == email)) return Results.Conflict(new { message = "Already on the list" });
            var u = new AppUser
            {
                Email = email, DisplayName = req.Name?.Trim() ?? "",
                Role = req.Role == Roles.Viewer ? Roles.Viewer : Roles.Editor,
                CreatedBy = http.User.Email(),
            };
            if (!string.IsNullOrEmpty(req.Password))
            {
                if (req.Password.Length < 10) return Results.BadRequest(new { message = "Passwords need at least 10 characters" });
                u.IsLocal = true; u.PasswordHash = access.HashPassword(u, req.Password);
            }
            db.Users.Add(u);
            await db.SaveChangesAsync();
            return Results.Ok(new { email = u.Email, name = u.DisplayName, role = u.Role, local = u.IsLocal });
        });

        g.MapDelete("/{email}", async (string email, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsOwnerAsync(http.User)) return Results.Json(new { message = "Owner only" }, statusCode: 403);
            email = email.Trim().ToLowerInvariant();
            var u = await db.Users.FirstOrDefaultAsync(x => x.Email == email);
            if (u == null) return Results.NoContent();
            if (u.Role == Roles.Owner) return Results.BadRequest(new { message = "Hand ownership to someone else first" });
            db.Users.Remove(u);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        g.MapPost("/owner", async (OwnerRequest req, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsOwnerAsync(http.User)) return Results.Json(new { message = "Owner only" }, statusCode: 403);
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            if (!email.Contains('@')) return Results.BadRequest(new { message = "Enter a valid email address" });
            foreach (var o in await db.Users.Where(x => x.Role == Roles.Owner).ToListAsync()) o.Role = Roles.Editor; // old owner stays an editor
            var n = await db.Users.FirstOrDefaultAsync(x => x.Email == email);
            if (n == null) db.Users.Add(new AppUser { Email = email, Role = Roles.Owner, CreatedBy = http.User.Email() });
            else n.Role = Roles.Owner;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }
}
