using System.Text.Json;
using System.Text.Json.Nodes;
using Jetty3.Api.Data;
using MongoDB.Driver;

namespace Jetty3.Api.Services;

/// <summary>Ensures indexes and loads starting data the first time the API runs against an empty MongoDB.</summary>
public static class Seeder
{
    private static readonly (string Id, string File, string Type)[] SeedFiles =
    {
        ("dec09-optimoor-msg", "LNG River Niger - Completed Optimoor Studies for Jetty 3 Dry Run.msg", "application/vnd.ms-outlook"),
        ("dec09-optimoor-port", "Arrangement for LNG RIVER NIGER at Bonny Jetty 3 - PORTSIDE.pdf", "application/pdf"),
        ("dec09-optimoor-stbd", "Arrangement for LNG RIVER NIGER at Bonny Jetty 3 - STBDSIDE.pdf", "application/pdf"),
    };

    private static async Task SeedFilesAsync(MongoStore db, IWebHostEnvironment env, ILogger log)
    {
        foreach (var (id, file, type) in SeedFiles)
        {
            if (await db.Files.Find(x => x.Id == id).AnyAsync()) continue;
            var path = Path.Combine(env.ContentRootPath, "Data", "files", id, file);
            if (!File.Exists(path)) { log.LogWarning("Seed file missing: {Path}", path); continue; }
            var bytes = await File.ReadAllBytesAsync(path);
            await db.Files.InsertOneAsync(new StoredFile { Id = id, FileName = file, ContentType = type, Size = bytes.Length, Data = bytes, UploadedBy = "seed" });
            log.LogInformation("Stored seed file {Name}", file);
        }
    }

    private static async Task DryRunOnAsync(MongoStore db, ILogger log)
    {
        try { await RbacSetup.EnableDryRunOnceAsync(db, log); }
        catch (Exception ex) { log.LogWarning(ex, "Dry Run module not switched on (will retry on next start)"); }
        try { await Jetty3.Api.Endpoints.ProcedureEndpoints.RenameOldTypesOnceAsync(db, log); }
        catch (Exception ex) { log.LogWarning(ex, "Procedure types not renamed (will retry on next start)"); }
        try { await RbacSetup.EnableProceduresOnceAsync(db, log); }
        catch (Exception ex) { log.LogWarning(ex, "Procedures module not switched on (will retry on next start)"); }
    }

    public static async Task RunAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MongoStore>();
        var cfg = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var env = scope.ServiceProvider.GetRequiredService<IWebHostEnvironment>();
        var log = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Seeder");

        try { await db.EnsureIndexesAsync(); }
        catch (Exception ex) { log.LogWarning(ex, "Mongo index ensure failed (will retry on next start)"); }
        try { await db.LoadCustomRolesAsync(); }
        catch (Exception ex) { log.LogWarning(ex, "Custom roles not loaded yet (loaded again on first sign-in)"); }
        try { await SeedFilesAsync(db, env, log); }
        catch (Exception ex) { log.LogWarning(ex, "Seed files skipped"); }

        // Normalize legacy nested-data seed into json string if needed
        _ = await db.GetAppStateAsync();

        if (await db.States.Find(x => x.Id == 1).AnyAsync())
        {
            await RbacSetup.InitAsync(db, cfg, log);
            await RbacSetup.SyncConfiguredAdminAsync(db, cfg, log);
            await RbacSetup.RemoveListedAsync(db, cfg, log);
            await DryRunOnAsync(db, log);
            return;
        }

        var path = Path.Combine(env.ContentRootPath, "Data", "seed.json");
        var json = File.Exists(path) ? await File.ReadAllTextAsync(path) : "{\"meta\":{},\"people\":{},\"gates\":[]}";
        var node = JsonNode.Parse(json)!.AsObject();

        if (node["access"] is JsonObject acc)
        {
            var owner = acc["owner"]?.GetValue<string>()?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(owner) && string.IsNullOrWhiteSpace(cfg["Access:InitialOwner"])
                && !await db.Users.Find(x => x.Email == owner).AnyAsync())
                await db.UpsertUserAsync(new AppUser { Email = owner, Role = Roles.Owner, CreatedBy = "seed" });
            if (acc["editors"] is JsonArray eds)
                foreach (var e in eds)
                {
                    var em = e?.GetValue<string>()?.Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(em) && em != owner && !await db.Users.Find(x => x.Email == em).AnyAsync())
                        await db.UpsertUserAsync(new AppUser { Email = em!, Role = Roles.Editor, CreatedBy = "seed" });
                }
            node.Remove("access");
        }
        node.Remove("dirty");
        await db.States.ReplaceOneAsync(
            x => x.Id == 1,
            new AppState { Id = 1, Json = node.ToJsonString(), Version = 1, UpdatedAt = DateTime.UtcNow, UpdatedBy = "seed" },
            new ReplaceOptions { IsUpsert = true });
        log.LogInformation("Loaded starting data ({Bytes} bytes)", json.Length);
        await RbacSetup.InitAsync(db, cfg, log);
        await DryRunOnAsync(db, log);
        await RbacSetup.SyncConfiguredAdminAsync(db, cfg, log);
        await RbacSetup.RemoveListedAsync(db, cfg, log);
    }
}
