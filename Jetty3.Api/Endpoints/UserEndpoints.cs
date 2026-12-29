using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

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

        g.MapGet("", async (MongoStore db, AccessService access, HttpContext http) =>
        {
            await access.EnsureOwnerAsync();
            var admin = await access.IsAdminAsync(http.User);
            var all = (await db.Users.Find(FilterDefinition<AppUser>.Empty).ToListAsync()).HideFrom(admin, x => x.Email).OrderBy(x => x.Email, StringComparer.Ordinal).ToList();
            return Results.Ok(new
            {
                owner = all.FirstOrDefault(x => x.Role == Roles.Owner)?.Email ?? "",
                users = all.Where(x => x.Role != Roles.Owner).Select(x => new { email = x.Email, name = PersonName.Clean(x.DisplayName), role = x.Role, local = x.IsLocal }),
            });
        });

        g.MapPost("", async (AddUserRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator can change access" }, statusCode: 403);
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            if (!email.Contains('@') || email.Length > 256) return Results.BadRequest(new { message = "Enter a valid email address" });
            if (await db.Users.Find(x => x.Email == email).AnyAsync()) return Results.Conflict(new { message = "Already on the list" });
            var u = new AppUser
            {
                Email = email, DisplayName = PersonName.Clean(req.Name),
                Role = req.Role == Roles.Viewer ? Roles.Viewer : Roles.Editor,
                CreatedBy = http.User.Email(),
            };
            if (!string.IsNullOrEmpty(req.Password))
            {
                if (req.Password.Length < 10) return Results.BadRequest(new { message = "Passwords need at least 10 characters" });
                u.IsLocal = true; u.PasswordHash = access.HashPassword(u, req.Password);
            }
            await db.UpsertUserAsync(u);
            await db.UpsertMemberAsync(new WorkspaceMember { WorkspaceId = Ws.Jetty3, Email = email, Role = u.Role == Roles.Editor ? WsRoles.Editor : WsRoles.Viewer, UpdatedBy = http.User.Email() });
            await db.InsertAuditAsync(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), WorkspaceId = Ws.Jetty3, Action = "role", Detail = $"{email} · Jetty 3: {(u.Role == Roles.Editor ? "Editor" : "Viewer")}" });
            return Results.Ok(new { email = u.Email, name = u.DisplayName, role = u.Role, local = u.IsLocal });
        });

        g.MapDelete("/{email}", async (string email, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator can change access" }, statusCode: 403);
            email = email.Trim().ToLowerInvariant();
            var u = await db.Users.Find(x => x.Email == email).FirstOrDefaultAsync();
            if (u == null) return Results.NoContent();
            if (u.Role == Roles.Owner || u.IsAdmin) return Results.BadRequest(new { message = "Hand ownership to someone else first" });
            await db.Members.DeleteManyAsync(x => x.WorkspaceId == Ws.Jetty3 && x.Email == email);
            await db.InsertAuditAsync(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), WorkspaceId = Ws.Jetty3, Action = "role", Detail = $"{email} · Jetty 3: removed" });
            await db.Users.DeleteOneAsync(x => x.Email == email);
            return Results.NoContent();
        });

        g.MapPost("/owner", async (OwnerRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.IsAdminAsync(http.User)) return Results.Json(new { message = "Only the administrator can change access" }, statusCode: 403);
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            if (!email.Contains('@')) return Results.BadRequest(new { message = "Enter a valid email address" });
            foreach (var o in await db.Users.Find(x => x.Role == Roles.Owner).ToListAsync()) { o.Role = Roles.Editor; await db.UpsertUserAsync(o); } // old owner stays an editor
            var n = await db.Users.Find(x => x.Email == email).FirstOrDefaultAsync();
            if (n == null) await db.UpsertUserAsync(new AppUser { Email = email, Role = Roles.Owner, CreatedBy = http.User.Email() });
            else { n.Role = Roles.Owner; await db.UpsertUserAsync(n); }
            foreach (var m in await db.Members.Find(x => x.WorkspaceId == Ws.Jetty3 && x.Role == WsRoles.Owner).ToListAsync()) { m.Role = WsRoles.Editor; await db.UpsertMemberAsync(m); }
            var jm = await db.Members.Find(x => x.WorkspaceId == Ws.Jetty3 && x.Email == email).FirstOrDefaultAsync();
            if (jm == null) jm = new WorkspaceMember { WorkspaceId = Ws.Jetty3, Email = email, UpdatedBy = http.User.Email() };
            jm.Role = WsRoles.Owner;
            await db.UpsertMemberAsync(jm);
            await db.InsertAuditAsync(new AuditEntry { Actor = http.User.Email(), ActorName = http.User.DisplayName(), WorkspaceId = Ws.Jetty3, Action = "owner", Detail = $"Jetty 3: Owner is now {email}" });
            return Results.NoContent();
        });
    }
}
