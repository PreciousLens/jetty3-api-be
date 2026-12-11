using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Attachments stored in MongoDB (storedFiles).</summary>
public static class FileEndpoints
{
    private static readonly HashSet<string> Inline = new(StringComparer.OrdinalIgnoreCase)
        { "image/png", "image/jpeg", "image/gif", "image/webp", "application/pdf" };

    public static void MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/files").RequireAuthorization();

        g.MapPost("", async (HttpRequest request, MongoStore db, AccessService access, IConfiguration cfg) =>
        {
            if (!await access.CanEditAsync(request.HttpContext.User)) return Results.Json(new { message = "View only" }, statusCode: 403);
            if (!request.HasFormContentType) return Results.BadRequest(new { message = "Send the file as multipart/form-data" });
            var form = await request.ReadFormAsync();
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Results.BadRequest(new { message = "No file" });
            var maxMb = cfg.GetValue("Files:MaxMB", 25);
            if (file.Length > maxMb * 1024L * 1024L) return Results.BadRequest(new { message = $"Files are limited to {maxMb} MB" });

            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            var f = new StoredFile
            {
                FileName = Path.GetFileName(file.FileName),
                ContentType = string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
                Size = file.Length, Data = ms.ToArray(), UploadedBy = request.HttpContext.User.Email(),
            };
            await db.Files.InsertOneAsync(f);
            return Results.Ok(new { id = f.Id, name = f.FileName, type = f.ContentType, size = f.Size });
        }).DisableAntiforgery();

        g.MapGet("/{id}", async (string id, MongoStore db, HttpContext http) =>
        {
            var f = await db.Files.Find(x => x.Id == id).FirstOrDefaultAsync();
            if (f == null) return Results.NotFound();
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers["Cache-Control"] = "private, max-age=3600";
            var inline = Inline.Contains(f.ContentType);
            return Results.File(f.Data, inline ? f.ContentType : "application/octet-stream", inline ? null : f.FileName);
        });

        g.MapDelete("/{id}", async (string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            if (!await access.CanEditAsync(http.User)) return Results.Json(new { message = "View only" }, statusCode: 403);
            await db.Files.DeleteOneAsync(x => x.Id == id);
            return Results.NoContent();
        });
    }
}
