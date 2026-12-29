using System.Security.Claims;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Dry Run tab: a checklist kept in its own collections (dryRunChecks, dryRunEvents), not in the workspace document,
/// so several owners can update their checks at the same time without overwriting each other.
/// Who can do what (Settings › Roles, "Dry Run"):
///   dry.0 see the checklist and comment · dry.1 update the checks they own (their position code or account name = the check's owner or delegate)
///   dry.2 update any check's status · dry.3 add, edit and delete checks.
/// The tab only works where the "dry" module is switched on. Jetty 3 starts from the issued checklist (DryRunSeed).</summary>
public static class DryRunEndpoints
{
    public static readonly string[] Statuses = { "Not Tested", "Pass", "Conditional", "Fail", "N/A" };
    public static readonly Dictionary<string, string> Sections = new() { ["pre"] = "A", ["dry"] = "B" };

    public record StatusRequest(string? Status, string? Note, string[]? Files);
    public record CommentRequest(string? Text, string[]? Files);
    public record CheckRequest(string? Section, string? Title, string? Criteria, string? Owner);

    private const int MaxTitle = 500, MaxCriteria = 4000, MaxComment = 4000, MaxCode = 40, MaxOwner = 120, MaxFiles = 6;
    /// <summary>a stored file is one MongoDB document, which can't be over 16 MB</summary>
    private const long MaxFileBytes = 15L * 1024 * 1024;
    private static int _indexes;

    /// <summary>Key = the caller's name as an admin set it on their account (or the one derived from their email): checks owned by that name are theirs.</summary>
    private sealed record Ctx(string Role, string Ref, bool All, bool Manage, string Email, string Name, string Key);

    private static string Clean(string? s, int max) { s = (s ?? "").Trim(); return s.Length > max ? s[..max] : s; }
    private static string Code(string? s) => Clean(s, MaxCode).ToUpperInvariant();
    /// <summary>An owner is a position code (NPO/23, CTR: stored in capitals) or a person's name from the people list (kept as typed).</summary>
    private static string OwnerOf(string? s)
    {
        var o = System.Text.RegularExpressions.Regex.Replace(Clean(s, MaxOwner), @"\s+", " ");
        return o.Contains('/') || o.Equals("CTR", StringComparison.OrdinalIgnoreCase) ? Code(o) : o;
    }
    private static string NameKey(string? s) => System.Text.RegularExpressions.Regex.Replace((s ?? "").Trim(), @"\s+", " ").ToUpperInvariant();

    private static async Task EnsureIndexesAsync(MongoStore db)
    {
        if (Interlocked.Exchange(ref _indexes, 1) == 1) return;
        try
        {
            await db.DryChecks.Indexes.CreateOneAsync(new CreateIndexModel<DryCheck>(Builders<DryCheck>.IndexKeys.Ascending(x => x.WorkspaceId)));
            await db.DryEvents.Indexes.CreateOneAsync(new CreateIndexModel<DryEvent>(Builders<DryEvent>.IndexKeys.Ascending(x => x.WorkspaceId).Ascending(x => x.CheckId)));
        }
        catch { _indexes = 0; /* not essential: try again next time */ }
    }

    /// <summary>null = no access (or the module is off). Admins may open it while it is off, to look before switching it on.</summary>
    private static async Task<Ctx?> CtxAsync(MongoStore db, AccessService access, ClaimsPrincipal user, string ws)
    {
        var role = await access.RoleInAsync(user, ws);
        if (role == null || !await access.AllowedAsync(role, ws, "dry.0")) return null;
        if (role != WsRoles.Admin && !await db.Modules.Find(x => x.Id == WorkspaceModule.Key(ws, "dry")).AnyAsync()) return null;
        var email = user.Email();
        var me = await db.Users.Find(x => x.Email == email).Project(x => new { x.RefInd, x.DisplayName }).FirstOrDefaultAsync();
        // DisplayName comes from the company directory or the admin, never from the person, so nobody can take over a check by renaming themselves
        var (dirName, dirRef) = PersonName.Tidy(me?.DisplayName);
        var name = dirName.Length > 0 ? dirName : PersonName.Tidy(user.DisplayName()).Name;
        var key = NameKey(dirName.Length > 0 ? dirName : AccessEndpoints.NameFromEmail(email));
        var myRef = (me?.RefInd ?? "").Trim().ToUpperInvariant();
        return new Ctx(role, myRef.Length > 0 ? myRef : dirRef,
            await access.AllowedAsync(role, ws, "dry.2"), await access.AllowedAsync(role, ws, "dry.3"), email, name, key);
    }

    private static bool Owns(Ctx c, DryCheck k) =>
        (c.Ref.Length > 0 && (c.Ref == k.Owner.ToUpperInvariant() || c.Ref == k.Delegate.ToUpperInvariant()))
        || (c.Key.Length > 2 && (c.Key == NameKey(k.Owner) || c.Key == NameKey(k.Delegate)));

    private static async Task<bool> CanUpdateAsync(AccessService access, string ws, Ctx c, DryCheck k) =>
        c.All || (Owns(c, k) && await access.AllowedAsync(c.Role, ws, "dry.1"));

    private static object Dto(DryCheck k) => new
    {
        id = k.Id, @ref = k.Ref, sec = k.Section, title = k.Title, crit = k.Criteria, own = k.Owner, del = k.Delegate,
        st = k.Status, at = k.StatusAt, by = k.StatusBy,
    };
    /// <summary>me = the caller's email: mine says the caller wrote this comment (only the writer may edit it); ed = when it was last edited</summary>
    private static object Dto(DryEvent e, string me) => new
    {
        id = e.Id, chk = e.CheckId, k = e.Kind, f = e.Field, from = e.From, to = e.To, txt = e.Text, at = e.At, who = e.ByName,
        mine = e.Kind == "cm" && IsWriter(e, me), ed = e.EditedAt,
        files = (e.Files ?? new()).Select(x => new { id = x.Id, name = x.Name, type = x.Type, size = x.Size }),
    };

    /// <summary>Files attached to a comment: uploaded by this person through /dryrun/files, at most MaxFiles. null = not allowed.</summary>
    private static async Task<List<DryFile>?> FilesAsync(MongoStore db, Ctx c, string[]? ids)
    {
        var want = (ids ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (want.Count == 0) return new();
        if (want.Count > MaxFiles) return null;
        var found = await db.Files.Find(x => want.Contains(x.Id) && x.UploadedBy == c.Email)
            .Project(x => new DryFile { Id = x.Id, Name = x.FileName, Type = x.ContentType, Size = x.Size }).ToListAsync();
        return found.Count == want.Count ? want.Select(id => found.First(f => f.Id == id)).ToList() : null;
    }

    private static async Task<DryEvent> LogAsync(MongoStore db, string ws, string checkId, Ctx c, string kind, string field = "", string from = "", string to = "", string text = "", List<DryFile>? files = null)
    {
        var e = new DryEvent { Id = await db.NextIdAsync("dryRunEvents"), WorkspaceId = ws, CheckId = checkId, Kind = kind, Field = field, From = from, To = to, Text = text, Files = files ?? new(), By = c.Email, ByName = c.Name };
        await db.DryEvents.InsertOneAsync(e);
        return e;
    }

    private static async Task SeedAsync(MongoStore db, string ws)
    {
        if (ws != Ws.Jetty3 || await db.DryChecks.Find(x => x.WorkspaceId == ws).AnyAsync()) return;
        var rows = DryRunSeed.Jetty3.Select(r => new DryCheck
        {
            Id = $"{ws}:seed:{r.Ref}", WorkspaceId = ws, Ref = r.Ref, Section = r.Section, Title = r.Title, Criteria = r.Criteria,
            Owner = r.Owner, Delegate = r.Delegate, CreatedBy = "system",
        }).ToList();
        // fixed ids: if two people open the tab at the same moment, the second insert is ignored
        try { await db.DryChecks.InsertManyAsync(rows, new InsertManyOptions { IsOrdered = false }); }
        catch (MongoBulkWriteException e) when (e.WriteErrors.All(x => x.Category == ServerErrorCategory.DuplicateKey)) { }
    }

    private static async Task<string> NextRefAsync(MongoStore db, string ws, string section)
    {
        var p = Sections[section];
        var refs = await db.DryChecks.Find(x => x.WorkspaceId == ws).Project(x => x.Ref).ToListAsync();
        var n = refs.Where(r => r.StartsWith(p)).Select(r => int.TryParse(r[1..], out var i) ? i : 0).DefaultIfEmpty(0).Max() + 1;
        return p + n.ToString("00");
    }

    private static bool IsWriter(DryEvent e, string email) => email.Length > 0 && string.Equals(e.By, email, StringComparison.OrdinalIgnoreCase);
    private static IResult No(string msg) => Results.Json(new { message = msg }, statusCode: 403);

    public static void MapDryRunEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/workspaces/{ws}/dryrun").RequireAuthorization();

        // the checklist, its activity, the people who own checks, and what the caller may do
        g.MapGet("", async (string ws, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws);
            if (c == null) return No("The Dry Run checklist isn't available to you in this workspace");
            await EnsureIndexesAsync(db);
            await SeedAsync(db, ws);
            var checks = await db.DryChecks.Find(x => x.WorkspaceId == ws && !x.Deleted).ToListAsync();
            var events = await db.DryEvents.Find(x => x.WorkspaceId == ws).SortBy(x => x.Id).Limit(20000).ToListAsync();
            // everyone with an account (with or without a position code); the page adds the workspace's own people list
            var people = await db.Users.Find(x => x.Status != "suspended")
                .Project(x => new { x.RefInd, x.DisplayName, x.Email, x.Department }).ToListAsync();
            people.RemoveAll(x => TestAccounts.IsTest(x.Email)); // the Procedures test accounts (§6) aren't people to assign checks to
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(new
            {
                me = new { name = c.Name, key = c.Key, @ref = c.Ref, all = c.All, manage = c.Manage, own = await access.AllowedAsync(c.Role, ws, "dry.1") },
                checks = checks.Select(Dto),
                events = events.Select(e => Dto(e, c.Email)),
                people = people
                    .Select(p => { var (n, r) = PersonName.Tidy(p.DisplayName); var code = (p.RefInd ?? "").Trim().ToUpperInvariant();
                        return new { @ref = code.Length > 0 ? code : r, n = n.Length > 0 ? n : AccessEndpoints.NameFromEmail(p.Email), d = p.Department }; })
                    .GroupBy(p => p.@ref.Length > 0 ? p.@ref : "\u0001" + NameKey(p.n)).Select(x => x.First()),
            });
        });

        g.MapPost("/{id}/status", async (string ws, string id, StatusRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            var k = await db.DryChecks.Find(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted).FirstOrDefaultAsync();
            if (k == null) return Results.NotFound(new { message = "That check is no longer on the list" });
            if (!await CanUpdateAsync(access, ws, c, k)) return No($"Only {k.Owner} can change the status of {k.Ref}");
            var st = Statuses.FirstOrDefault(s => s == req.Status);
            if (st == null) return Results.BadRequest(new { message = "Unknown status" });
            var note = Clean(req.Note, MaxComment);
            var files = await FilesAsync(db, c, req.Files);
            if (files == null) return Results.BadRequest(new { message = $"Attach up to {MaxFiles} files you uploaded" });
            if ((st is "Fail" or "Conditional") && note.Length == 0) return Results.BadRequest(new { message = $"Add a comment to mark it {st}" });
            if (st == k.Status && note.Length == 0) return Results.Ok(new { check = Dto(k), events = Array.Empty<object>() });
            var now = DateTime.UtcNow; var evs = new List<DryEvent>();
            if (st != k.Status)
            {
                k = await db.DryChecks.FindOneAndUpdateAsync(x => x.Id == id,
                    Builders<DryCheck>.Update.Set(x => x.Status, st).Set(x => x.StatusAt, now).Set(x => x.StatusBy, c.Name),
                    new FindOneAndUpdateOptions<DryCheck> { ReturnDocument = ReturnDocument.After });
                evs.Add(await LogAsync(db, ws, id, c, "st", "status", "", st));
            }
            if (note.Length > 0 || files.Count > 0) evs.Add(await LogAsync(db, ws, id, c, "cm", text: note, files: files));
            await access.AuditAsync(http.User, ws, "dryrun.status", $"{k.Ref}: {st}");
            return Results.Ok(new { check = Dto(k), events = evs.Select(e => Dto(e, c.Email)) });
        });

        g.MapPost("/{id}/comments", async (string ws, string id, CommentRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            var k = await db.DryChecks.Find(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted).FirstOrDefaultAsync();
            if (k == null) return Results.NotFound(new { message = "That check is no longer on the list" });
            var text = Clean(req.Text, MaxComment);
            var files = await FilesAsync(db, c, req.Files);
            if (files == null) return Results.BadRequest(new { message = $"Attach up to {MaxFiles} files you uploaded" });
            if (text.Length == 0 && files.Count == 0) return Results.BadRequest(new { message = "Write a comment first" });
            return Results.Ok(new { events = new[] { Dto(await LogAsync(db, ws, id, c, "cm", text: text, files: files), c.Email) } });
        });

        // edit a comment: only the person who wrote it. Its text, and its files when a list is sent (no list keeps them); its time stays and it is marked edited
        g.MapPut("/{id}/comments/{eid:long}", async (string ws, string id, long eid, CommentRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            if (!await db.DryChecks.Find(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted).AnyAsync()) return Results.NotFound(new { message = "That check is no longer on the list" });
            var e = await db.DryEvents.Find(x => x.Id == eid && x.WorkspaceId == ws && x.CheckId == id && x.Kind == "cm").FirstOrDefaultAsync();
            if (e == null) return Results.NotFound(new { message = "That comment is no longer there" });
            if (!IsWriter(e, c.Email)) return No("Only the person who wrote a comment can edit it");
            var text = Clean(req.Text, MaxComment);
            var files = req.Files == null ? (e.Files ?? new()) : await FilesAsync(db, c, req.Files);
            if (files == null) return Results.BadRequest(new { message = $"Attach up to {MaxFiles} files you uploaded" });
            if (text.Length == 0 && files.Count == 0) return Results.BadRequest(new { message = "A comment can't be empty" });
            var same = (e.Files ?? new()).Select(f => f.Id).SequenceEqual(files.Select(f => f.Id));
            if (text == e.Text && same) return Results.Ok(new { events = new[] { Dto(e, c.Email) } });
            e = await db.DryEvents.FindOneAndUpdateAsync(x => x.Id == eid && x.WorkspaceId == ws,
                Builders<DryEvent>.Update.Set(x => x.Text, text).Set(x => x.Files, files).Set(x => x.EditedAt, DateTime.UtcNow),
                new FindOneAndUpdateOptions<DryEvent> { ReturnDocument = ReturnDocument.After });
            if (e == null) return Results.NotFound(new { message = "That comment is no longer there" });
            await access.AuditAsync(http.User, ws, "dryrun.comment.edit", $"comment {eid}");
            return Results.Ok(new { events = new[] { Dto(e, c.Email) } });
        });

        // a file for a comment: anyone who can see the checklist may attach (the app-wide upload needs edit rights).
        // It is stored like the app's other files and read back through GET /api/files/{id}.
        g.MapPost("/files", async (string ws, HttpRequest request, MongoStore db, AccessService access) =>
        {
            var c = await CtxAsync(db, access, request.HttpContext.User, ws); if (c == null) return No("Not allowed");
            if (!request.HasFormContentType) return Results.BadRequest(new { message = "Send the file as multipart/form-data" });
            var form = await request.ReadFormAsync();
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Results.BadRequest(new { message = "No file" });
            if (file.Length > MaxFileBytes) return Results.BadRequest(new { message = $"{Path.GetFileName(file.FileName)} is over 15 MB" });
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            var f = new StoredFile
            {
                FileName = Clean(Path.GetFileName(file.FileName), 200),
                ContentType = string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
                Size = file.Length, Data = ms.ToArray(), UploadedBy = c.Email,
            };
            if (f.FileName.Length == 0) f.FileName = "file";
            await db.Files.InsertOneAsync(f);
            return Results.Ok(new { id = f.Id, name = f.FileName, type = f.ContentType, size = f.Size });
        }).DisableAntiforgery();

        g.MapPost("", async (string ws, CheckRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Manage) return No("You can't add checks here");
            var sec = req.Section ?? ""; if (!Sections.ContainsKey(sec)) return Results.BadRequest(new { message = "Unknown section" });
            var title = Clean(req.Title, MaxTitle); if (title.Length == 0) return Results.BadRequest(new { message = "Give the check a title" });
            var k = new DryCheck
            {
                Id = Guid.NewGuid().ToString("N"), WorkspaceId = ws, Section = sec, Ref = await NextRefAsync(db, ws, sec),
                Title = title, Criteria = Clean(req.Criteria, MaxCriteria), Owner = OwnerOf(req.Owner), CreatedBy = c.Email,
            };
            await db.DryChecks.InsertOneAsync(k);
            var e = await LogAsync(db, ws, k.Id, c, "ed", "add");
            await access.AuditAsync(http.User, ws, "dryrun.add", $"{k.Ref}: {k.Title}");
            return Results.Ok(new { check = Dto(k), events = new[] { Dto(e, c.Email) } });
        });

        // edit title, acceptance criteria, owner or section (a new section gives the check a new ref)
        g.MapPut("/{id}", async (string ws, string id, CheckRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Manage) return No("You can't edit checks here");
            var k = await db.DryChecks.Find(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted).FirstOrDefaultAsync();
            if (k == null) return Results.NotFound(new { message = "That check is no longer on the list" });
            var evs = new List<DryEvent>(); var u = new List<UpdateDefinition<DryCheck>>(); var B = Builders<DryCheck>.Update;
            if (req.Title != null)
            {
                var t = Clean(req.Title, MaxTitle); if (t.Length == 0) return Results.BadRequest(new { message = "The title can't be empty" });
                if (t != k.Title) { u.Add(B.Set(x => x.Title, t)); evs.Add(await LogAsync(db, ws, id, c, "ed", "title")); }
            }
            if (req.Criteria != null)
            {
                var t = Clean(req.Criteria, MaxCriteria);
                if (t != k.Criteria) { u.Add(B.Set(x => x.Criteria, t)); evs.Add(await LogAsync(db, ws, id, c, "ed", "criteria")); }
            }
            if (req.Owner != null)
            {
                var o = OwnerOf(req.Owner);
                if (o != k.Owner) { u.Add(B.Set(x => x.Owner, o)); evs.Add(await LogAsync(db, ws, id, c, "ed", "owner", k.Owner, o)); }
            }
            if (req.Section != null && req.Section != k.Section)
            {
                if (!Sections.ContainsKey(req.Section)) return Results.BadRequest(new { message = "Unknown section" });
                var nr = await NextRefAsync(db, ws, req.Section);
                u.Add(B.Set(x => x.Section, req.Section).Set(x => x.Ref, nr));
                evs.Add(await LogAsync(db, ws, id, c, "ed", "section", k.Ref, nr));
            }
            if (u.Count > 0)
            {
                k = await db.DryChecks.FindOneAndUpdateAsync(x => x.Id == id, B.Combine(u), new FindOneAndUpdateOptions<DryCheck> { ReturnDocument = ReturnDocument.After });
                await access.AuditAsync(http.User, ws, "dryrun.edit", $"{k.Ref}: {string.Join(", ", evs.Select(x => x.Field))}");
            }
            return Results.Ok(new { check = Dto(k), events = evs.Select(e => Dto(e, c.Email)) });
        });

        // delete keeps the record (deleted = true) so Undo can bring it back
        g.MapDelete("/{id}", async (string ws, string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Manage) return No("You can't delete checks here");
            var k = await db.DryChecks.FindOneAndUpdateAsync(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted, Builders<DryCheck>.Update.Set(x => x.Deleted, true));
            if (k == null) return Results.NoContent();
            await LogAsync(db, ws, id, c, "ed", "del");
            await access.AuditAsync(http.User, ws, "dryrun.delete", $"{k.Ref}: {k.Title}");
            return Results.NoContent();
        });

        g.MapPost("/{id}/restore", async (string ws, string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Manage) return No("You can't restore checks here");
            var k = await db.DryChecks.FindOneAndUpdateAsync(x => x.Id == id && x.WorkspaceId == ws && x.Deleted, Builders<DryCheck>.Update.Set(x => x.Deleted, false),
                new FindOneAndUpdateOptions<DryCheck> { ReturnDocument = ReturnDocument.After });
            if (k == null) return Results.NotFound(new { message = "That check can't be restored" });
            var e = await LogAsync(db, ws, id, c, "ed", "restore");
            await access.AuditAsync(http.User, ws, "dryrun.restore", $"{k.Ref}: {k.Title}");
            return Results.Ok(new { check = Dto(k), events = new[] { Dto(e, c.Email) } });
        });
    }
}
