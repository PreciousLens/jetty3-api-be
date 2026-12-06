using Jetty3.Api.Data;
using Jetty3.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Endpoints;

public record AddUserRequest(string Email, string? Role, string? Name, string? Password);
public record OwnerRequest(string Email);

/// <summary>Legacy "Editors &amp; access" for Jetty 3 (the app before Dec 2026). Kept so an older front end keeps working;
/// changes are mirrored into Jetty 3's workspace roles. New front ends use /api/access. Only the administrator can change it.</summary>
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
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator can change access" }, statusCode: 403);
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
            db.Members.Add(new WorkspaceMember { WorkspaceId = Ws.Jetty3, Email = email, Role = u.Role == Roles.Editor ? WsRoles.Editor : WsRoles.Viewer, UpdatedBy = http.User.Email() });
            db.Audit.Add(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), WorkspaceId = Ws.Jetty3, Action = "role", Detail = $"{email} · Jetty 3: {(u.Role == Roles.Editor ? "Editor" : "Viewer")}" });
            await db.SaveChangesAsync();
            return Results.Ok(new { email = u.Email, name = u.DisplayName, role = u.Role, local = u.IsLocal });
        });

        g.MapDelete("/{email}", async (string email, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator can change access" }, statusCode: 403);
            email = email.Trim().ToLowerInvariant();
            var u = await db.Users.FirstOrDefaultAsync(x => x.Email == email);
            if (u == null) return Results.NoContent();
            if (u.Role == Roles.Owner || u.IsAdmin) return Results.BadRequest(new { message = "Hand ownership to someone else first" });
            await db.Members.Where(x => x.WorkspaceId == Ws.Jetty3 && x.Email == email).ExecuteDeleteAsync();
            db.Audit.Add(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), WorkspaceId = Ws.Jetty3, Action = "role", Detail = $"{email} · Jetty 3: removed" });
            db.Users.Remove(u);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        g.MapPost("/owner", async (OwnerRequest req, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator can change access" }, statusCode: 403);
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            if (!email.Contains('@')) return Results.BadRequest(new { message = "Enter a valid email address" });
            foreach (var o in await db.Users.Where(x => x.Role == Roles.Owner).ToListAsync()) o.Role = Roles.Editor; // old owner stays an editor
            var n = await db.Users.FirstOrDefaultAsync(x => x.Email == email);
            if (n == null) db.Users.Add(new AppUser { Email = email, Role = Roles.Owner, CreatedBy = http.User.Email() });
            else n.Role = Roles.Owner;
            foreach (var m in await db.Members.Where(x => x.WorkspaceId == Ws.Jetty3 && x.Role == WsRoles.Owner).ToListAsync()) m.Role = WsRoles.Editor;
            var jm = await db.Members.FirstOrDefaultAsync(x => x.WorkspaceId == Ws.Jetty3 && x.Email == email);
            if (jm == null) db.Members.Add(new WorkspaceMember { WorkspaceId = Ws.Jetty3, Email = email, Role = WsRoles.Owner, UpdatedBy = http.User.Email() }); else jm.Role = WsRoles.Owner;
            db.Audit.Add(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), WorkspaceId = Ws.Jetty3, Action = "owner", Detail = $"Jetty 3: Owner is now {email}" });
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }
}
