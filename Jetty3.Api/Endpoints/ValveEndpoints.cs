using System.Text.RegularExpressions;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;
using static Jetty3.Api.Endpoints.SpadeEndpoints;

namespace Jetty3.Api.Endpoints;

/// <summary>Valve Line-up tab (1 Jan): every valve, MOV, UZV and HIC that has to be in a set position before start-up, in groups (a header,
/// a pump, a vent header…). Per valve: the required position (and mode, for actuated valves), the field position, who is to verify it and who
/// did. Shown to the same people as Spades and Blinds and Procedures ("proc" module, Procedures open to them); the same access rules:
///   everyone who can open it: see the list, comment, attach files
///   the valve's verifier: change its field position (and mode) and verify it (they confirm they saw it in the field)
///   administrators: all of that on any valve, plus add, edit, import, delete and restore, pick the verifier and the required position,
///   and say where valves are on the marked-up P&amp;IDs.
/// Changing a required or field position (or mode) clears the verification. Required and field positions are words (Open, Closed,
/// 25% open, TBC…); they match whatever their case. The same tag can be listed twice (two groups, or two drawings): a valve is known by
/// its id, and an import matches existing valves by tag, group and P&amp;ID.</summary>
public static class ValveEndpoints
{
    public static readonly string[] Modes = { "Auto", "Manual" };

    public record ValveRequest(string? Tag, string? Type, string? Group, string? Line, string? Loc, string? Pid, string? Req, string? ReqMode,
        string? Field, string? FieldMode, string? Owner, string? Notes);
    public record ValveFieldRequest(string? Field, string? FieldMode, bool? Verify);
    public record ValveImportRequest(ValveRequest[]? Items);
    public record ValveMarkRow(string? Id, string? File, int? Page, double[]? Rect, bool? Hand = null);
    public record ValveMarksRequest(string? File, ValveMarkRow[]? Marks);

    private const int MaxTag = 60, MaxShort = 120, MaxLoc = 400, MaxNotes = 4000, MaxComment = 4000, MaxImport = 3000;
    private static int _indexes;

    private static IResult No(string msg) => Results.Json(new { message = msg }, statusCode: 403);
    private static IResult Bad(string msg) => Results.BadRequest(new { message = msg });

    private static async Task EnsureIndexesAsync(MongoStore db)
    {
        if (Interlocked.Exchange(ref _indexes, 1) == 1) return;
        try
        {
            await db.ValveItems.Indexes.CreateOneAsync(new CreateIndexModel<ValveItem>(Builders<ValveItem>.IndexKeys.Ascending(x => x.WorkspaceId)));
            await db.ValveEvents.Indexes.CreateOneAsync(new CreateIndexModel<ValveEvent>(Builders<ValveEvent>.IndexKeys.Ascending(x => x.WorkspaceId).Ascending(x => x.ItemId)));
        }
        catch { _indexes = 0; /* not essential: try again next time */ }
    }

    private static bool Eq(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    /// <summary>the field position (and mode, when one is required) is what is required</summary>
    public static bool Matches(ValveItem v) => v.Field.Length > 0 && Eq(v.Field, v.Req) && (v.ReqMode.Length == 0 || Eq(v.FieldMode, v.ReqMode));
    /// <summary>none (no field position yet), bad (not as required), unverified, verified or reverify (verified by someone who is no longer its verifier)</summary>
    public static string StatusOf(ValveItem v) =>
        v.Field.Length == 0 ? "none" : !Matches(v) ? "bad" : v.VerBy.Length == 0 ? "unverified" : (v.VerAdmin || Same(v.VerBy, v.Owner)) ? "verified" : "reverify";
    /// <summary>an import's key: the same tag in another group or on another drawing is another valve</summary>
    public static string KeyOf(string tag, string group, string pid) =>
        $"{Regex.Replace(tag.ToUpperInvariant(), @"\s+", "")}\n{group.Trim().ToLowerInvariant()}\n{Regex.Replace(pid.ToUpperInvariant(), @"\s+", "")}";
    private static string? ModeOf(string? v)
    {
        var s = Clean(v, 20); if (s.Length == 0) return "";
        return Modes.FirstOrDefault(m => string.Equals(m, s, StringComparison.OrdinalIgnoreCase) || (m == "Auto" && s.Equals("automatic", StringComparison.OrdinalIgnoreCase)));
    }
    /// <summary>Open and Closed in their usual spelling whatever case they come in; any other position as written</summary>
    private static string PosOf(string? v)
    {
        var s = Clean(v, MaxShort);
        return s.Equals("open", StringComparison.OrdinalIgnoreCase) ? "Open" : s.Equals("closed", StringComparison.OrdinalIgnoreCase) || s.Equals("close", StringComparison.OrdinalIgnoreCase) ? "Closed" : s;
    }
    private static void Unverify(ValveItem v) { v.VerBy = ""; v.VerName = ""; v.VerAt = null; v.VerAdmin = false; }

    private static object Dto(ValveItem v) => new
    {
        id = v.Id, seq = v.Seq, tag = v.Tag, type = v.Type, group = v.Group, line = v.Line, loc = v.Location, pid = v.Pid,
        req = v.Req, reqMode = v.ReqMode, field = v.Field, fieldMode = v.FieldMode,
        verBy = v.VerName, verAt = v.VerAt, verAdmin = v.VerAdmin, verOwner = Same(v.VerBy, v.Owner),
        owner = v.Owner, ownerName = v.OwnerName, notes = v.Notes,
        mark = v.Mark == null ? null : new { file = v.Mark.File, name = v.Mark.Name, page = v.Mark.Page, rect = v.Mark.Rect, hand = v.Mark.Hand },
    };
    private static object Dto(ValveEvent e) => new
    {
        id = e.Id, item = e.ItemId, k = e.Kind, txt = e.Text, at = e.At, who = e.ByName,
        files = (e.Files ?? new()).Select(x => new { id = x.Id, name = x.Name, type = x.Type, size = x.Size }),
    };

    private static async Task<ValveEvent> LogAsync(MongoStore db, string ws, string itemId, Ctx c, string kind, string text, List<DryFile>? files = null)
    {
        var e = new ValveEvent { Id = await db.NextIdAsync("valveEvents"), WorkspaceId = ws, ItemId = itemId, Kind = kind, Text = text, Files = files ?? new(), By = c.Email, ByName = c.Name };
        await db.ValveEvents.InsertOneAsync(e);
        return e;
    }

    /// <summary>Applies an add, edit or import row to a valve. Returns an error message, or null; notes says what changed (for the history).</summary>
    private static string? Apply(ValveItem v, ValveRequest r, List<(string Email, string Name)> people, bool isNew, List<string> notes)
    {
        void Set(string label, string was, string now, Action<string> set) { if (now != was) { set(now); if (!isNew) notes.Add($"{label} changed to {(now.Length > 0 ? now : "nothing")}"); } }
        if (r.Tag != null) { var t = Clean(r.Tag, MaxTag).ToUpperInvariant(); if (t.Length == 0) return "Give it a valve tag"; Set("Valve tag", v.Tag, t, x => v.Tag = x); }
        if (r.Type != null) Set("Type", v.Type, Clean(r.Type, MaxShort), x => v.Type = x);
        if (r.Group != null) Set("Group", v.Group, Clean(r.Group, MaxShort), x => v.Group = x);
        if (r.Line != null) Set("Line number", v.Line, Clean(r.Line, MaxShort), x => v.Line = x);
        if (r.Loc != null) Set("Location", v.Location, Clean(r.Loc, MaxLoc), x => v.Location = x);
        if (r.Pid != null) Set("P&ID", v.Pid, Clean(r.Pid, MaxShort), x => v.Pid = x);
        if (r.Notes != null) Set("Note", v.Notes, Clean(r.Notes, MaxNotes), x => v.Notes = x);
        if (r.Owner != null)
        {
            var o = OwnerOf(r.Owner, people); if (o == null) return $"Nobody called \"{Clean(r.Owner, 60)}\" has an account";
            if (!Same(o.Value.Email, v.Owner) && !(o.Value.Email.Length == 0 && v.Owner.Length == 0))
            {
                var was = v.OwnerName.Length > 0 ? v.OwnerName : "nobody";
                v.Owner = o.Value.Email; v.OwnerName = o.Value.Name;
                if (!isNew) notes.Add($"To be verified by {(o.Value.Name.Length > 0 ? o.Value.Name : "nobody")} (was {was}), set by {{by}}" + (v.VerBy.Length > 0 ? ": needs verifying again" : ""));
            }
        }
        if (r.Req != null) { var p = PosOf(r.Req); if (p != v.Req) { v.Req = p; Unverify(v); if (!isNew) notes.Add($"Required position changed to {(p.Length > 0 ? p : "nothing")} by {{by}}: verify again"); } }
        if (r.ReqMode != null) { var m = ModeOf(r.ReqMode); if (m == null) return "The required mode must be Auto or Manual"; if (m != v.ReqMode) { v.ReqMode = m; Unverify(v); if (!isNew) notes.Add($"Required mode changed to {(m.Length > 0 ? m : "none")} by {{by}}: verify again"); } }
        if (r.Field != null) { var p = PosOf(r.Field); if (p != v.Field) { v.Field = p; Unverify(v); if (!isNew) notes.Add($"Field position set to {(p.Length > 0 ? p : "nothing")}"); } }
        if (r.FieldMode != null) { var m = ModeOf(r.FieldMode); if (m == null) return "The field mode must be Auto or Manual"; if (m != v.FieldMode) { v.FieldMode = m; Unverify(v); if (!isNew) notes.Add($"Field mode set to {(m.Length > 0 ? m : "nothing")}"); } }
        return null;
    }

    public static void MapValveEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/workspaces/{ws}/valves").RequireAuthorization();

        g.MapGet("", async (string ws, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws);
            if (c == null) return No("Valve Line-up isn't available to you in this workspace");
            await EnsureIndexesAsync(db);
            var items = await db.ValveItems.Find(x => x.WorkspaceId == ws && !x.Deleted).ToListAsync();
            var events = await db.ValveEvents.Find(x => x.WorkspaceId == ws).SortBy(x => x.Id).Limit(30000).ToListAsync();
            var people = c.Admin ? await PeopleAsync(db) : new();
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(new
            {
                me = new { name = c.Name, email = c.Email, admin = c.Admin },
                items = items.OrderBy(x => x.Seq).ThenBy(x => x.Tag, StringComparer.OrdinalIgnoreCase).Select(Dto),
                events = events.Select(Dto),
                people = people.Select(p => new { email = p.Email, n = p.Name }).OrderBy(p => p.n),
            });
        });

        g.MapPost("", async (string ws, ValveRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can add valves");
            var last = await db.ValveItems.Find(x => x.WorkspaceId == ws).SortByDescending(x => x.Seq).Project(x => x.Seq).FirstOrDefaultAsync();
            var v = new ValveItem { Id = Guid.NewGuid().ToString("N"), WorkspaceId = ws, CreatedBy = c.Email, Seq = last + 1 };
            var err = Apply(v, req, await PeopleAsync(db), true, new()); if (err != null) return Bad(err);
            if (v.Tag.Length == 0) return Bad("Give it a valve tag");
            await db.ValveItems.InsertOneAsync(v);
            var e = await LogAsync(db, ws, v.Id, c, "sys", $"Added by {c.Name}");
            await access.AuditAsync(http.User, ws, "valves.add", v.Tag);
            return Results.Ok(new { item = Dto(v), events = new[] { Dto(e) } });
        });

        g.MapPut("/{id}", async (string ws, string id, ValveRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can edit valves");
            var v = await db.ValveItems.Find(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted).FirstOrDefaultAsync();
            if (v == null) return Results.NotFound(new { message = "That valve is no longer on the list" });
            var notes = new List<string>();
            var err = Apply(v, req, await PeopleAsync(db), false, notes); if (err != null) return Bad(err);
            if (notes.Count == 0) return Results.Ok(new { item = Dto(v), events = Array.Empty<object>() });
            await db.ValveItems.ReplaceOneAsync(x => x.Id == id, v);
            var evs = new List<ValveEvent>();
            foreach (var n in notes) evs.Add(await LogAsync(db, ws, id, c, "sys", By(n, c.Name)));
            await access.AuditAsync(http.User, ws, "valves.edit", $"{v.Tag}: {string.Join("; ", notes.Select(n => By(n, c.Name)))}");
            return Results.Ok(new { item = Dto(v), events = evs.Select(Dto) });
        });

        // the field position and mode: the verifier or an administrator. verify = they confirm they saw it (only when it matches)
        g.MapPost("/{id}/field", async (string ws, string id, ValveFieldRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            var v = await db.ValveItems.Find(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted).FirstOrDefaultAsync();
            if (v == null) return Results.NotFound(new { message = "That valve is no longer on the list" });
            if (!c.Admin && !Same(c.Email, v.Owner)) return No(v.OwnerName.Length > 0 ? $"Only {v.OwnerName} or an administrator can change {v.Tag}" : $"Only an administrator or a workspace owner can change {v.Tag} until someone is picked to verify it");
            var field = req.Field == null ? v.Field : PosOf(req.Field);
            var mode = req.FieldMode == null ? v.FieldMode : ModeOf(req.FieldMode);
            if (mode == null) return Bad("The field mode must be Auto or Manual");
            var verify = req.Verify == true;
            var changed = field != v.Field || mode != v.FieldMode;
            if (!changed && !verify) return Results.Ok(new { item = Dto(v), events = Array.Empty<object>() });
            v.Field = field; v.FieldMode = mode;
            if (verify && !Matches(v)) return Bad($"It can only be verified when it is {v.Req}{(v.ReqMode.Length > 0 ? " · " + v.ReqMode : "")}, as required");
            if (changed || verify) Unverify(v);
            if (verify) { v.VerBy = c.Email; v.VerName = c.Name; v.VerAt = DateTime.UtcNow; v.VerAdmin = c.Admin; }
            await db.ValveItems.ReplaceOneAsync(x => x.Id == id, v);
            var pos = v.Field + (v.FieldMode.Length > 0 ? " · " + v.FieldMode : "");
            var e = await LogAsync(db, ws, id, c, "sys", changed
                ? (v.Field.Length > 0 ? $"Field position set to {pos}{(verify ? " and verified in the field" : "")} by {c.Name}" : $"Field position cleared by {c.Name}")
                : $"{pos} verified in the field by {c.Name}");
            await access.AuditAsync(http.User, ws, "valves.field", $"{v.Tag}: {pos}{(verify ? " verified" : "")}");
            return Results.Ok(new { item = Dto(v), events = new[] { Dto(e) } });
        });

        g.MapPost("/{id}/comments", async (string ws, string id, CommentRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            if (!await db.ValveItems.Find(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted).AnyAsync()) return Results.NotFound(new { message = "That valve is no longer on the list" });
            var text = Clean(req.Text, MaxComment);
            var files = await FilesAsync(db, c, req.Files);
            if (files == null) return Bad("Attach up to 6 files you uploaded");
            if (text.Length == 0 && files.Count == 0) return Bad("Write a comment first");
            return Results.Ok(new { events = new[] { Dto(await LogAsync(db, ws, id, c, "cm", text, files)) } });
        });

        // files (photos, the marked-up P&IDs): stored like the Spades and Blinds ones (up to 15 MB each)
        g.MapPost("/files", async (string ws, HttpRequest request, MongoStore db, AccessService access) =>
        {
            var c = await CtxAsync(db, access, request.HttpContext.User, ws); if (c == null) return No("Not allowed");
            if (!request.HasFormContentType) return Bad("Send the file as multipart/form-data");
            var form = await request.ReadFormAsync();
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Bad("No file");
            if (file.Length > 15L * 1024 * 1024) return Bad($"{Path.GetFileName(file.FileName)} is over 15 MB");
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

        // the list from a spreadsheet: new valves are added in the sheet's order; ones already there (same tag, group and P&ID) get their
        // details updated. Field positions and verifications already recorded stay unless the row gives a different field position.
        g.MapPost("/import", async (string ws, ValveImportRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can import valves");
            var rows = req.Items ?? Array.Empty<ValveRequest>();
            if (rows.Length == 0) return Bad("Nothing to import");
            if (rows.Length > MaxImport) return Bad($"Import up to {MaxImport} valves at a time");
            var people = await PeopleAsync(db);
            var all = await db.ValveItems.Find(x => x.WorkspaceId == ws && !x.Deleted).ToListAsync();
            var existing = all.GroupBy(x => KeyOf(x.Tag, x.Group, x.Pid)).ToDictionary(x => x.Key, x => x.First());
            var seq = (await db.ValveItems.Find(x => x.WorkspaceId == ws).SortByDescending(x => x.Seq).Project(x => x.Seq).FirstOrDefaultAsync());
            var errors = new List<string>(); var adds = new List<ValveItem>(); var edits = new List<(ValveItem V, List<string> N)>();
            var seen = new HashSet<string>();
            for (var i = 0; i < rows.Length; i++)
            {
                var r = rows[i]; var tag = Clean(r.Tag, MaxTag).ToUpperInvariant();
                if (tag.Length == 0) { errors.Add($"Row {i + 1}: no valve tag"); continue; }
                var key = KeyOf(tag, Clean(r.Group, MaxShort), Clean(r.Pid, MaxShort));
                if (!seen.Add(key)) { errors.Add($"Row {i + 1}: {tag} is in the list twice with the same group and P&ID"); continue; }
                if (existing.TryGetValue(key, out var v))
                {
                    var notes = new List<string>();
                    // an empty cell leaves what is recorded (a field position or verifier set in the app stays)
                    var rr = r with { Tag = null, Field = string.IsNullOrWhiteSpace(r.Field) ? null : r.Field, FieldMode = string.IsNullOrWhiteSpace(r.FieldMode) ? null : r.FieldMode,
                        Owner = string.IsNullOrWhiteSpace(r.Owner) ? null : r.Owner };
                    var err = Apply(v, rr, people, false, notes);
                    if (err != null) errors.Add($"{tag}: {err}"); else if (notes.Count > 0) edits.Add((v, notes));
                }
                else
                {
                    var n = new ValveItem { Id = Guid.NewGuid().ToString("N"), WorkspaceId = ws, CreatedBy = c.Email, Seq = ++seq };
                    var err = Apply(n, r with { Tag = tag }, people, true, new());
                    if (err != null) errors.Add($"{tag}: {err}"); else adds.Add(n);
                }
            }
            if (errors.Count > 0) return Results.BadRequest(new { message = $"Nothing was imported: {errors.Count} row{(errors.Count == 1 ? "" : "s")} to fix", errors = errors.Take(50) });
            if (adds.Count > 0) await db.ValveItems.InsertManyAsync(adds);
            if (adds.Count > 0)
            {
                var first = await db.NextIdsAsync("valveEvents", adds.Count);
                var evs = adds.Select((x, i) => new ValveEvent { Id = first + i, WorkspaceId = ws, ItemId = x.Id, Kind = "sys", Text = $"Imported by {c.Name}", By = c.Email, ByName = c.Name }).ToList();
                await db.ValveEvents.InsertManyAsync(evs);
            }
            foreach (var (v, notes) in edits)
            {
                await db.ValveItems.ReplaceOneAsync(x => x.Id == v.Id, v);
                await LogAsync(db, ws, v.Id, c, "sys", "Import: " + string.Join("; ", notes.Select(n => By(n, c.Name))));
            }
            await access.AuditAsync(http.User, ws, "valves.import", $"{adds.Count} added, {edits.Count} updated");
            return Results.Ok(new { added = adds.Count, updated = edits.Count, unchanged = rows.Length - adds.Count - edits.Count });
        });

        // the marked-up P&IDs: where each valve is ringed, on one of several PDFs uploaded through /files. The screen reads the PDFs and finds
        // each valve's tag and its circle (or an administrator clicks the spot); this keeps, per valve, the file, the page and the circle (PDF
        // points). Each row may name its own file (File on the request is the default). A row with no page clears that valve's location.
        g.MapPost("/marks", async (string ws, ValveMarksRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can say where valves are on the P&ID");
            var rows = req.Marks ?? Array.Empty<ValveMarkRow>();
            if (rows.Length == 0) return Bad("Nothing to save");
            if (rows.Length > MaxImport) return Bad($"Up to {MaxImport} valves at a time");
            foreach (var r in rows)
            {
                if (string.IsNullOrWhiteSpace(r.Id)) return Bad("Each row needs the valve's id");
                if ((r.Page ?? 0) <= 0) continue;
                if (r.Page > 5000 || r.Rect == null || r.Rect.Length != 4 || r.Rect.Any(x => double.IsNaN(x) || double.IsInfinity(x) || Math.Abs(x) > 1e6)
                    || r.Rect[2] <= r.Rect[0] || r.Rect[3] <= r.Rect[1]) return Bad("A location needs a page and a circle (x0, y0, x1, y1)");
            }
            var fileIds = rows.Where(r => (r.Page ?? 0) > 0).Select(r => (r.File ?? req.File ?? "").Trim()).Distinct().ToList();
            var names = new Dictionary<string, string>();
            foreach (var fid in fileIds)
            {
                var f = fid.Length == 0 ? null : await db.Files.Find(x => x.Id == fid).Project(x => new { x.FileName, x.ContentType }).FirstOrDefaultAsync();
                if (f == null) return Bad("Upload the marked-up PDF first");
                if (f.ContentType != "application/pdf" && !f.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return Bad("The mark-up has to be a PDF");
                names[fid] = Clean(f.FileName, 200);
            }
            var ids = rows.Select(r => r.Id!.Trim()).Distinct().ToList();
            var items = await db.ValveItems.Find(x => x.WorkspaceId == ws && !x.Deleted && ids.Contains(x.Id)).ToListAsync();
            var changed = new List<ValveItem>(); var texts = new List<string>();
            foreach (var r in rows)
            {
                var v = items.FirstOrDefault(x => x.Id == r.Id!.Trim()); if (v == null || changed.Contains(v)) continue;
                var fid = (r.File ?? req.File ?? "").Trim();
                var m = (r.Page ?? 0) > 0 ? new SpadeMark { File = fid, Name = names[fid], Page = r.Page!.Value, Rect = r.Rect!.Select(x => Math.Round(x, 1)).ToArray(), Hand = r.Hand == true } : null;
                if (m == null ? v.Mark == null : v.Mark != null && v.Mark.File == m.File && v.Mark.Page == m.Page && v.Mark.Rect.SequenceEqual(m.Rect) && v.Mark.Hand == m.Hand) continue;
                v.Mark = m;
                changed.Add(v);
                texts.Add(m == null ? $"Location on the P&ID mark-up removed by {c.Name}" : m.Hand ? $"Ring moved on the P&ID mark-up ({m.Name}, page {m.Page}) by {c.Name}" : $"Located on the P&ID mark-up ({m.Name}, page {m.Page}) by {c.Name}");
            }
            var evs = new List<ValveEvent>();
            if (changed.Count > 0)
            {
                // one trip for the valves and one for their history lines (hundreds at a time from the mark-ups)
                await db.ValveItems.BulkWriteAsync(changed.Select(v => (WriteModel<ValveItem>)new UpdateOneModel<ValveItem>(
                    Builders<ValveItem>.Filter.Eq(x => x.Id, v.Id), Builders<ValveItem>.Update.Set(x => x.Mark, v.Mark))), new BulkWriteOptions { IsOrdered = false });
                var first = await db.NextIdsAsync("valveEvents", changed.Count);
                evs = changed.Select((v, i) => new ValveEvent { Id = first + i, WorkspaceId = ws, ItemId = v.Id, Kind = "sys", Text = texts[i], By = c.Email, ByName = c.Name }).ToList();
                await db.ValveEvents.InsertManyAsync(evs);
            }
            if (changed.Count > 0) await access.AuditAsync(http.User, ws, "valves.marks", $"{changed.Count} located on the P&ID mark-up");
            return Results.Ok(new { items = changed.Select(Dto), events = evs.Select(Dto) });
        });

        // delete keeps the record (deleted = true) so Undo can bring it back
        g.MapDelete("/{id}", async (string ws, string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can delete valves");
            var v = await db.ValveItems.FindOneAndUpdateAsync(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted, Builders<ValveItem>.Update.Set(x => x.Deleted, true));
            if (v == null) return Results.NoContent();
            await LogAsync(db, ws, id, c, "sys", $"Deleted by {c.Name}");
            await access.AuditAsync(http.User, ws, "valves.delete", v.Tag);
            return Results.NoContent();
        });

        g.MapPost("/{id}/restore", async (string ws, string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can restore valves");
            var v = await db.ValveItems.FindOneAndUpdateAsync(x => x.Id == id && x.WorkspaceId == ws && x.Deleted, Builders<ValveItem>.Update.Set(x => x.Deleted, false),
                new FindOneAndUpdateOptions<ValveItem> { ReturnDocument = ReturnDocument.After });
            if (v == null) return Results.NotFound(new { message = "That valve can't be restored" });
            var e = await LogAsync(db, ws, id, c, "sys", $"Restored by {c.Name}");
            await access.AuditAsync(http.User, ws, "valves.restore", v.Tag);
            return Results.Ok(new { item = Dto(v), events = new[] { Dto(e) } });
        });
    }
}
