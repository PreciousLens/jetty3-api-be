using System.Text.Json;
using System.Text.Json.Nodes;
using Jetty3.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Services;

/// <summary>Creates the database tables (if allowed) and loads the starting data the first time the API runs.</summary>
public static class Seeder
{
    /// <summary>Workspaces table (added Dec 2026). Safe to run repeatedly.</summary>
    public const string WorkspacesSql = """
        IF OBJECT_ID(N'dbo.Workspaces', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.Workspaces (
                Id            NVARCHAR(64)  NOT NULL PRIMARY KEY,
                Name          NVARCHAR(200) NOT NULL,
                Icon          NVARCHAR(32)  NOT NULL,
                Color         INT           NOT NULL,
                Definition    NVARCHAR(MAX) NOT NULL,
                CreatedBy     NVARCHAR(256) NOT NULL,
                CreatedByName NVARCHAR(256) NOT NULL,
                CreatedAt     DATETIME2     NOT NULL,
                UpdatedAt     DATETIME2     NOT NULL,
                UpdatedBy     NVARCHAR(256) NOT NULL
            );
            CREATE INDEX IX_Workspaces_CreatedAt ON dbo.Workspaces (CreatedAt);
        END
        """;

    public static async Task RunAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cfg = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var env = scope.ServiceProvider.GetRequiredService<IWebHostEnvironment>();
        var log = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Seeder");

        if (cfg.GetValue("Database:AutoCreate", true))
        {
            await db.Database.EnsureCreatedAsync();
            // EnsureCreated only builds a brand-new database; tables added later are created here (same as schema.sql)
            await db.Database.ExecuteSqlRawAsync(WorkspacesSql);
            await db.Database.ExecuteSqlRawAsync(RbacSetup.Sql);
        }

        if (await db.States.AnyAsync())
        {
            await RbacSetup.InitAsync(db, cfg, log);
            await RbacSetup.SyncConfiguredAdminAsync(db, cfg, log);
            await RbacSetup.RemoveListedAsync(db, cfg, log);
            return;
        }

        var path = Path.Combine(env.ContentRootPath, "Data", "seed.json");
        var json = File.Exists(path) ? await File.ReadAllTextAsync(path) : "{\"meta\":{},\"people\":{},\"gates\":[]}";
        var node = JsonNode.Parse(json)!.AsObject();

        // The single-file app kept its editors list inside the data; the API keeps people in AppUsers instead.
        if (node["access"] is JsonObject acc)
        {
            var owner = acc["owner"]?.GetValue<string>()?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(owner) && string.IsNullOrWhiteSpace(cfg["Access:InitialOwner"]) && !await db.Users.AnyAsync(x => x.Email == owner))
                db.Users.Add(new AppUser { Email = owner, Role = Roles.Owner, CreatedBy = "seed" });
            if (acc["editors"] is JsonArray eds)
                foreach (var e in eds)
                {
                    var em = e?.GetValue<string>()?.Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(em) && em != owner && !await db.Users.AnyAsync(x => x.Email == em))
                        db.Users.Add(new AppUser { Email = em, Role = Roles.Editor, CreatedBy = "seed" });
                }
            node.Remove("access");
        }
        node.Remove("dirty");
        db.States.Add(new AppState { Id = 1, Json = node.ToJsonString(), Version = 1, UpdatedAt = DateTime.UtcNow, UpdatedBy = "seed" });
        await db.SaveChangesAsync();
        log.LogInformation("Loaded starting data ({Bytes} bytes)", json.Length);
        await RbacSetup.InitAsync(db, cfg, log);
        await RbacSetup.SyncConfiguredAdminAsync(db, cfg, log);
        await RbacSetup.RemoveListedAsync(db, cfg, log);
    }
}
