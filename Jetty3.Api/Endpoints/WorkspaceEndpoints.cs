using System.Text.Json;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Endpoints;

/// <summary>Start-up workspaces shown as cards on the home page. Everyone signed in can see them;
/// editors and the owner can add one; the person who created a workspace (or the owner) can change or remove it.</summary>
public static class WorkspaceEndpoints
{
    public record WorkspaceRequest(string? Name, string? Icon, int? Color, JsonElement? Definition);

    private static object Dto(Workspace w) => new
    {
        id = w.Id, name = w.Name, icon = w.Icon, col = w.Color,
        owner = w.CreatedByName, createdBy = w.CreatedBy, createdAt = w.CreatedAt, updatedAt = w.UpdatedAt,
        definition = JsonSerializer.Deserialize<JsonElement>(string.IsNullOrWhiteSpace(w.Definition) ? "{}" : w.Definition),
    };

    private static string? Check(WorkspaceRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) return "Give the workspace a name";
        if (r.Name.Trim().Length > 200) return "The name is too long (200 characters at most)";
        if ((r.Icon ?? "").Length > 32) return "Unknown icon";
        if (r.Definition is { } d && d.ValueKind != JsonValueKind.Object) return "definition must be an object";
        if (r.Definition is { } d2 && d2.GetRawText().Length > 256 * 1024) return "Workspace set-up is too large";
        return null;
    }

    public static void MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/workspaces").RequireAuthorization();

        g.MapGet("", async (AppDbContext db) =>
        {
            var list = await db.Workspaces.AsNoTracking().OrderBy(x => x.CreatedAt).ToListAsync();
            return Results.Ok(list.Select(Dto));
        });

        g.MapPost("", async (WorkspaceRequest req, AppDbContext db, AccessService access, HttpContext http) =>
        {
            if (!await access.CanEditAsync(http.User)) return Results.Json(new { message = "Only editors can add a workspace" }, statusCode: 403);
            if (Check(req) is { } bad) return Results.BadRequest(new { message = bad });
            var me = http.User.Email();
            var w = new Workspace
            {
                Name = req.Name!.Trim(), Icon = req.Icon ?? "", Color = req.Color ?? 0,
                Definition = req.Definition?.GetRawText() ?? "{}",
                CreatedBy = me, CreatedByName = http.User.DisplayName(), UpdatedBy = me,
            };
            db.Workspaces.Add(w);
            await db.SaveChangesAsync();
            return Results.Ok(Dto(w));
        });

        g.MapPut("/{id}", async (string id, WorkspaceRequest req, AppDbContext db, AccessService access, HttpContext http) =>
        {
            var w = await db.Workspaces.FirstOrDefaultAsync(x => x.Id == id);
            if (w == null) return Results.NotFound();
            var me = http.User.Email();
            if (w.CreatedBy != me && !await access.IsOwnerAsync(http.User)) return Results.Json(new { message = "Only the person who created this workspace can change it" }, statusCode: 403);
            if (Check(req) is { } bad) return Results.BadRequest(new { message = bad });
            w.Name = req.Name!.Trim();
            if (req.Icon != null) w.Icon = req.Icon;
            if (req.Color != null) w.Color = req.Color.Value;
            if (req.Definition is { } d) w.Definition = d.GetRawText();
            w.UpdatedAt = DateTime.UtcNow; w.UpdatedBy = me;
            await db.SaveChangesAsync();
            return Results.Ok(Dto(w));
        });

        g.MapDelete("/{id}", async (string id, AppDbContext db, AccessService access, HttpContext http) =>
        {
            var w = await db.Workspaces.FirstOrDefaultAsync(x => x.Id == id);
            if (w == null) return Results.NoContent();
            if (w.CreatedBy != http.User.Email() && !await access.IsOwnerAsync(http.User)) return Results.Json(new { message = "Only the person who created this workspace can remove it" }, statusCode: 403);
            db.Workspaces.Remove(w);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }
}
