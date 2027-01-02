using System.Security.Claims;
using System.Text.RegularExpressions;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Spades and Blinds tab: the red spades, spades and spectacle blinds, what each has to be at start-up and after first
/// loading, and what it is in the field. Shown to the same people as Procedures ("proc" module, and Procedures open to them).
/// Who can do what:
///   everyone who can open it: see the list, comment, attach files
///   the item's owner: change its field position and verify it (they confirm they saw it in the field)
///   administrators: all of that on any item, plus add, edit, import, delete and restore items, pick the owner and the required positions.
/// Changing a required or field position clears the verification. A new owner has to verify again (the list shows "Re-verify").
/// Each entry is Pre-Startup or Post-Startup (1 Jan): a reference is unique within its stage, and the same reference in both is two
/// separate entries. The screen calls the owner "To be verified by".</summary>
public static class SpadeEndpoints
{
    public static readonly string[] Types = { "Red spade", "Spade", "Spectacle blind" };
    public static string[] PositionsOf(string type) => type == "Spectacle blind" ? new[] { "Open", "Closed" } : new[] { "Installed", "Removed" };

    public record StageRequest(string? Req, string? Field);
    public record LinkRequest(string? Name, string? Url);
    public record ItemRequest(string? Ref, string? Type, string? Line, string? Loc, string? Pefs, string? Tie, string? TieD, string? Ins,
        bool? Swing, string? Notes, string? Owner, StageRequest? Su, StageRequest? Pl, bool? NoPl, LinkRequest[]? Links, string? Stage = null);
    public record FieldRequest(string? Stage, string? Field, bool? Verify);
    public record VerifyRequest(string? Stage);
    public record CommentRequest(string? Text, string[]? Files);
    public record ImportRequest(ItemRequest[]? Items);
    public record MarkRow(string? Id, int? Page, double[]? Rect, bool? Hand = null);
    public record MarksRequest(string? File, MarkRow[]? Marks);

    private const int MaxRef = 40, MaxShort = 120, MaxLoc = 300, MaxNotes = 4000, MaxComment = 4000, MaxFiles = 6, MaxLinks = 20, MaxImport = 2000;
    private const long MaxFileBytes = 15L * 1024 * 1024;
    private static int _indexes;

    internal sealed record Ctx(string Role, bool Admin, string Email, string Name);

    internal static string Clean(string? s, int max) { s = Regex.Replace((s ?? "").Trim(), @"[ \t]+", " "); return s.Length > max ? s[..max] : s; }
    private static IResult No(string msg) => Results.Json(new { message = msg }, statusCode: 403);
    private static IResult Bad(string msg) => Results.BadRequest(new { message = msg });

    private static async Task EnsureIndexesAsync(MongoStore db)
    {
        if (Interlocked.Exchange(ref _indexes, 1) == 1) return;
        try
        {
            await db.SpadeItems.Indexes.CreateOneAsync(new CreateIndexModel<SpadeItem>(Builders<SpadeItem>.IndexKeys.Ascending(x => x.WorkspaceId)));
            await db.SpadeEvents.Indexes.CreateOneAsync(new CreateIndexModel<SpadeEvent>(Builders<SpadeEvent>.IndexKeys.Ascending(x => x.WorkspaceId).Ascending(x => x.ItemId)));
        }
        catch { _indexes = 0; /* not essential: try again next time */ }
    }

    /// <summary>null = no access: not in the workspace, Procedures not open to them yet, or the module is off (an administrator may still look).</summary>
    internal static async Task<Ctx?> CtxAsync(MongoStore db, AccessService access, ClaimsPrincipal user, string ws)
    {
        var role = await access.RoleInAsync(user, ws);
        if (role == null) return null;
        if (!await access.ProceduresOpenAsync(user)) return null;
        if (role != WsRoles.Admin && !await db.Modules.Find(x => x.Id == WorkspaceModule.Key(ws, "proc")).AnyAsync()) return null;
        var email = user.Email();
        var me = await db.Users.Find(x => x.Email == email).Project(x => new { x.DisplayName }).FirstOrDefaultAsync();
        var (dirName, _) = PersonName.Tidy(me?.DisplayName);
        var name = dirName.Length > 0 ? dirName : PersonName.Tidy(user.DisplayName()).Name;
        if (name.Length == 0 || name.Contains('@')) name = AccessEndpoints.NameFromEmail(email);
        // 2 Jan (user): a workspace owner can do everything an administrator can on Spades & Blinds and Valve Line-up
        // (add, edit, import, place on the P&ID, delete, restore, set the field position and verify any item)
        return new Ctx(role, WsRoles.CanManage(role), email, name);
    }

    internal static bool Same(string a, string b) => a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool CanSetField(Ctx c, SpadeItem k) => c.Admin || Same(c.Email, k.Owner);

    /// <summary>gap, verified, reverify or unverified (the screen shows the same, from the same rule). No required position
    /// (2 Jan: "Not set", not known yet) is a gap: there is nothing to verify against.</summary>
    public static string StatusOf(SpadeItem k, SpadeStage s) =>
        s.Req.Length == 0 || s.Req != s.Field ? "gap" : s.VerBy.Length == 0 ? "unverified" : (s.VerAdmin || Same(s.VerBy, k.Owner)) ? "verified" : "reverify";

    /// <summary>"su" Pre-Startup or "pl" Post-Startup. An entry saved before 1 Jan has no stage: Post-Startup if it only has
    /// Post-Startup positions, otherwise Pre-Startup.</summary>
    public static string StageKey(SpadeItem k) =>
        k.Stage is "su" or "pl" ? k.Stage : k.Pl != null && k.Su.Req.Length == 0 && k.Su.Field.Length == 0 ? "pl" : "su";
    /// <summary>the entry's positions (Su for Pre-Startup, Pl for Post-Startup)</summary>
    private static SpadeStage PosOf(SpadeItem k) => StageKey(k) == "pl" ? (k.Pl ??= new SpadeStage()) : k.Su;
    public static string StageLabel(string key) => key == "pl" ? "Post-Startup" : "Pre-Startup";
    /// <summary>a stage as sent: su/pl, or the names (Pre-Startup, Post-Startup, pre, post). null = not one of them</summary>
    private static string? StageIn(string? v)
    {
        var t = Regex.Replace((v ?? "").Trim().ToLowerInvariant(), @"[\s_-]", "");
        return t is "su" or "pre" or "prestartup" or "startup" ? "su" : t is "pl" or "post" or "poststartup" or "afterfirstloading" ? "pl" : null;
    }
    /// <summary>the stage of a new entry: the one it names, or Post-Startup when only Post-Startup positions come with it</summary>
    private static string? StageOfNew(ItemRequest r) => r.Stage != null ? StageIn(r.Stage) : r.Su == null && r.Pl != null ? "pl" : "su";
    /// <summary>another entry with this reference in this stage</summary>
    private static async Task<bool> TakenAsync(MongoStore db, string ws, string reff, string stage, string? notId)
    {
        var same = await db.SpadeItems.Find(x => x.WorkspaceId == ws && !x.Deleted && x.Ref == reff).ToListAsync();
        return same.Any(x => x.Id != notId && StageKey(x) == stage);
    }

    private static object StageDto(SpadeItem k, SpadeStage? s) => s == null ? null! : new
    {
        req = s.Req, field = s.Field, verBy = s.VerName, verAt = s.VerAt, verAdmin = s.VerAdmin, verOwner = Same(s.VerBy, k.Owner),
    };
    private static object Dto(SpadeItem k) => new
    {
        id = k.Id, @ref = k.Ref, stage = StageKey(k), type = k.Type, line = k.Line, loc = k.Location, pefs = k.Pefs, tie = k.TieIn, tieD = k.TieInDesc,
        ins = k.Insulation, swing = k.SwingBack, notes = k.Notes, owner = k.Owner, ownerName = k.OwnerName,
        su = StageDto(k, k.Su), pl = k.Pl == null ? null : StageDto(k, k.Pl), links = k.Links.Select(l => new { name = l.Name, url = l.Url }),
        mark = k.Mark == null ? null : new { file = k.Mark.File, name = k.Mark.Name, page = k.Mark.Page, rect = k.Mark.Rect, hand = k.Mark.Hand },
    };
    private static object Dto(SpadeEvent e) => new
    {
        id = e.Id, item = e.ItemId, k = e.Kind, txt = e.Text, at = e.At, who = e.ByName,
        files = (e.Files ?? new()).Select(x => new { id = x.Id, name = x.Name, type = x.Type, size = x.Size }),
    };

    private static async Task<SpadeEvent> LogAsync(MongoStore db, string ws, string itemId, Ctx c, string kind, string text, List<DryFile>? files = null)
    {
        var e = new SpadeEvent { Id = await db.NextIdAsync("spadeEvents"), WorkspaceId = ws, ItemId = itemId, Kind = kind, Text = text, Files = files ?? new(), By = c.Email, ByName = c.Name };
        await db.SpadeEvents.InsertOneAsync(e);
        return e;
    }

    internal static async Task<List<DryFile>?> FilesAsync(MongoStore db, Ctx c, string[]? ids)
    {
        var want = (ids ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (want.Count == 0) return new();
        if (want.Count > MaxFiles) return null;
        var found = await db.Files.Find(x => want.Contains(x.Id) && x.UploadedBy == c.Email)
            .Project(x => new DryFile { Id = x.Id, Name = x.FileName, Type = x.ContentType, Size = x.Size }).ToListAsync();
        return found.Count == want.Count ? want.Select(id => found.First(f => f.Id == id)).ToList() : null;
    }

    /// <summary>People who can own an item: everyone with an account (not suspended, not the Procedures test accounts).</summary>
    internal static async Task<List<(string Email, string Name)>> PeopleAsync(MongoStore db)
    {
        var rows = await db.Users.Find(x => x.Status != "suspended").Project(x => new { x.Email, x.DisplayName }).ToListAsync();
        return rows.Where(x => !TestAccounts.IsTest(x.Email) && !string.IsNullOrWhiteSpace(x.Email))
            .Select(x => { var n = PersonName.Tidy(x.DisplayName).Name; return (x.Email, n.Length > 0 && !n.Contains('@') ? n : AccessEndpoints.NameFromEmail(x.Email)); })
            .ToList();
    }

    /// <summary>An owner given as an email, or (from an import) as a name: the matching account, or null if there isn't one. "" = nobody.</summary>
    internal static (string Email, string Name)? OwnerOf(string? s, List<(string Email, string Name)> people)
    {
        var o = Clean(s, MaxShort);
        if (o.Length == 0) return ("", "");
        var p = people.FirstOrDefault(x => Same(x.Email, o));
        if (p.Email == null) p = people.FirstOrDefault(x => string.Equals(x.Name, o, StringComparison.OrdinalIgnoreCase));
        return p.Email == null ? null : p;
    }

    private static string? Pos(string type, string? v)
    {
        var s = Clean(v, MaxShort);
        if (s.Length == 0) return "";
        return PositionsOf(type).FirstOrDefault(x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase)
            || (x == "Installed" && s.Equals("in", StringComparison.OrdinalIgnoreCase)) || (x == "Removed" && s.Equals("out", StringComparison.OrdinalIgnoreCase)));
    }
    private static string? TypeOf(string? v)
    {
        var s = Clean(v, MaxShort);
        return Types.FirstOrDefault(x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase)
            || string.Equals(x.Replace(" ", ""), s.Replace(" ", "").Replace("-", ""), StringComparison.OrdinalIgnoreCase)
            || (x == "Spectacle blind" && Regex.IsMatch(s, @"^(spectacle|blind|sb)\b", RegexOptions.IgnoreCase))
            || (x == "Red spade" && Regex.IsMatch(s, @"^(red|rs)\b", RegexOptions.IgnoreCase)));
    }
    /// <summary>links to documents: http(s) only, so a link can't run anything</summary>
    private static List<SpadeLink>? LinksOf(LinkRequest[]? links)
    {
        var res = new List<SpadeLink>();
        foreach (var l in (links ?? Array.Empty<LinkRequest>()).Take(MaxLinks))
        {
            var url = Clean(l.Url, 2000);
            if (url.Length == 0) continue;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http")) return null;
            var name = Clean(l.Name, 200);
            res.Add(new SpadeLink { Name = name.Length > 0 ? name : Path.GetFileName(u.LocalPath) is { Length: > 0 } f ? Uri.UnescapeDataString(f) : u.Host, Url = url });
        }
        return res;
    }

    /// <summary>a history line: "… by {by}: …" puts the name before the colon; otherwise it goes at the end</summary>
    internal static string By(string note, string name) => note.Contains("{by}") ? note.Replace("{by}", name) : $"{note} by {name}";


    /// <summary>Applies an add, edit or import row to an item. Returns an error message, or null; notes says what changed (for the history).</summary>
    private static string? Apply(SpadeItem k, ItemRequest r, List<(string Email, string Name)> people, bool isNew, List<string> notes)
    {
        void Set(string label, string was, string now, Action<string> set) { if (now != was) { set(now); if (!isNew) notes.Add($"{label} changed to {(now.Length > 0 ? now : "nothing")}"); } }
        if (r.Ref != null) { var v = Clean(r.Ref, MaxRef).ToUpperInvariant(); if (v.Length == 0) return "Give it a reference number"; Set("Reference", k.Ref, v, x => k.Ref = x); }
        if (r.Type != null)
        {
            var t = TypeOf(r.Type); if (t == null) return $"Unknown type \"{Clean(r.Type, 40)}\": Red spade, Spade or Spectacle blind";
            if (t != k.Type)
            {
                var wasBlind = k.Type == "Spectacle blind"; Set("Type", k.Type, t, x => k.Type = x);
                // Open/Closed and Installed/Removed don't carry over: start again unless new positions come with it
                if (!isNew && wasBlind != (t == "Spectacle blind")) { k.Su = new SpadeStage { Req = "", Field = "" }; if (k.Pl != null) k.Pl = new SpadeStage(); }
            }
        }
        if (k.Type.Length == 0) return "Pick a type: Red spade, Spade or Spectacle blind";
        if (r.Line != null) Set("Line number", k.Line, Clean(r.Line, MaxShort), x => k.Line = x);
        if (r.Loc != null) Set("Location", k.Location, Clean(r.Loc, MaxLoc), x => k.Location = x);
        if (r.Pefs != null) Set("PEFS", k.Pefs, Clean(r.Pefs, MaxShort), x => k.Pefs = x);
        if (r.Tie != null) Set("Tie-in number", k.TieIn, Clean(r.Tie, MaxShort), x => k.TieIn = x);
        if (r.TieD != null) Set("Tie-in", k.TieInDesc, Clean(r.TieD, MaxLoc), x => k.TieInDesc = x);
        if (r.Ins != null) Set("Insulation", k.Insulation, Clean(r.Ins, MaxShort), x => k.Insulation = x);
        if (r.Notes != null) Set("Notes", k.Notes, Clean(r.Notes, MaxNotes), x => k.Notes = x);
        if (r.Swing is { } sw && sw != k.SwingBack) { k.SwingBack = sw; if (!isNew) notes.Add(sw ? "Marked to swing back after first loading" : "No longer marked to swing back"); }
        if (k.Type != "Red spade" && (k.TieIn.Length > 0 || k.TieInDesc.Length > 0)) return "Only red spades have a tie-in number";
        if (r.Owner != null)
        {
            var o = OwnerOf(r.Owner, people); if (o == null) return $"Nobody called \"{Clean(r.Owner, 60)}\" has an account";
            if (!Same(o.Value.Email, k.Owner) && !(o.Value.Email.Length == 0 && k.Owner.Length == 0))
            {
                var was = k.OwnerName.Length > 0 ? k.OwnerName : "nobody";
                k.Owner = o.Value.Email; k.OwnerName = o.Value.Name;
                if (!isNew) notes.Add($"To be verified by {(o.Value.Name.Length > 0 ? o.Value.Name : "nobody")} (was {was}), set by {{by}}" + (k.Su.VerBy.Length > 0 || k.Pl?.VerBy.Length > 0 ? ": needs verifying again" : ""));
            }
        }
        // the stage: a new entry takes the one it names; an entry moved to the other stage takes its positions with it
        var key = StageKey(k);
        if (isNew || r.Stage != null)
        {
            var want = isNew ? StageOfNew(r) : StageIn(r.Stage);
            if (want == null) return "Stage must be Pre-Startup or Post-Startup";
            if (want != key || isNew)
            {
                var moved = isNew ? new SpadeStage() : PosOf(k);
                if (want == "pl") { k.Pl = moved; k.Su = new SpadeStage(); } else { k.Su = moved; k.Pl = null; }
                if (!isNew) notes.Add($"Moved to {StageLabel(want)} by {{by}}");
                key = want;
            }
        }
        k.Stage = key;
        var sr = key == "pl" ? r.Pl ?? r.Su : r.Su ?? r.Pl;
        if (sr != null)
        {
            var st = PosOf(k);
            if (sr.Req != null) { var v = Pos(k.Type, sr.Req); if (v == null) return $"The required position must be {string.Join(" or ", PositionsOf(k.Type))}"; if (v != st.Req) { st.Req = v; st.VerBy = ""; st.VerName = ""; st.VerAt = null; st.VerAdmin = false; if (!isNew) notes.Add(v.Length == 0 ? "Required position cleared by {by}" : $"Required position changed to {v} by {{by}}: verify again"); } }
            if (sr.Field != null) { var v = Pos(k.Type, sr.Field); if (v == null) return $"The field position must be {string.Join(" or ", PositionsOf(k.Type))}"; if (v != st.Field) { st.Field = v; st.VerBy = ""; st.VerName = ""; st.VerAt = null; st.VerAdmin = false; if (!isNew) notes.Add(v.Length == 0 ? "Field position cleared" : $"Field position set to {v}"); } }
        }
        if (r.Links != null)
        {
            var l = LinksOf(r.Links); if (l == null) return "Links must start with https:// or http://";
            if (!l.Select(x => x.Url + "\n" + x.Name).SequenceEqual(k.Links.Select(x => x.Url + "\n" + x.Name))) { k.Links = l; if (!isNew) notes.Add("Documents changed"); }
        }
        return null;
    }

    public static void MapSpadeEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/workspaces/{ws}/spades").RequireAuthorization();

        g.MapGet("", async (string ws, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws);
            if (c == null) return No("Spades and Blinds isn't available to you in this workspace");
            await EnsureIndexesAsync(db);
            var items = await db.SpadeItems.Find(x => x.WorkspaceId == ws && !x.Deleted).ToListAsync();
            var events = await db.SpadeEvents.Find(x => x.WorkspaceId == ws).SortBy(x => x.Id).Limit(20000).ToListAsync();
            var people = c.Admin ? await PeopleAsync(db) : new();
            http.Response.Headers["Cache-Control"] = "no-store";
            return Results.Ok(new
            {
                me = new { name = c.Name, email = c.Email, admin = c.Admin },
                types = Types.Select(t => new { type = t, pos = PositionsOf(t) }),
                items = items.OrderBy(x => x.Ref, StringComparer.OrdinalIgnoreCase).Select(Dto),
                events = events.Select(Dto),
                people = people.Select(p => new { email = p.Email, n = p.Name }).OrderBy(p => p.n),
            });
        });

        g.MapPost("", async (string ws, ItemRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can add items");
            var k = new SpadeItem { Id = Guid.NewGuid().ToString("N"), WorkspaceId = ws, CreatedBy = c.Email };
            var err = Apply(k, req, await PeopleAsync(db), true, new()); if (err != null) return Bad(err);
            if (k.Ref.Length == 0) return Bad("Give it a reference number");
            if (await TakenAsync(db, ws, k.Ref, k.Stage, null)) return Bad($"{k.Ref} is already in {StageLabel(k.Stage)}");
            await db.SpadeItems.InsertOneAsync(k);
            var e = await LogAsync(db, ws, k.Id, c, "sys", $"Added by {c.Name}");
            await access.AuditAsync(http.User, ws, "spades.add", k.Ref);
            return Results.Ok(new { item = Dto(k), events = new[] { Dto(e) } });
        });

        g.MapPut("/{id}", async (string ws, string id, ItemRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can edit items");
            var k = await db.SpadeItems.Find(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted).FirstOrDefaultAsync();
            if (k == null) return Results.NotFound(new { message = "That item is no longer on the list" });
            var was = k.Ref; var wasStage = StageKey(k); var notes = new List<string>();
            var err = Apply(k, req, await PeopleAsync(db), false, notes); if (err != null) return Bad(err);
            if ((k.Ref != was || k.Stage != wasStage) && await TakenAsync(db, ws, k.Ref, k.Stage, id)) return Bad($"{k.Ref} is already in {StageLabel(k.Stage)}");
            if (notes.Count == 0) return Results.Ok(new { item = Dto(k), events = Array.Empty<object>() });
            await db.SpadeItems.ReplaceOneAsync(x => x.Id == id, k);
            var evs = new List<SpadeEvent>();
            foreach (var n in notes) evs.Add(await LogAsync(db, ws, id, c, "sys", By(n, c.Name)));
            await access.AuditAsync(http.User, ws, "spades.edit", $"{k.Ref}: {string.Join("; ", notes.Select(n => By(n, c.Name)))}");
            return Results.Ok(new { item = Dto(k), events = evs.Select(Dto) });
        });

        // the field position (of the entry's one stage): the owner or an administrator. verify = they confirm they saw it (only when it matches what is required).
        // An empty field position (Not set, 2 Jan) clears it and its verification.
        g.MapPost("/{id}/field", async (string ws, string id, FieldRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            var k = await db.SpadeItems.Find(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted).FirstOrDefaultAsync();
            if (k == null) return Results.NotFound(new { message = "That item is no longer on the list" });
            if (!CanSetField(c, k)) return No(k.OwnerName.Length > 0 ? $"Only {k.OwnerName}, an administrator or a workspace owner can change {k.Ref}" : $"Only an administrator or a workspace owner can change {k.Ref} until it has an owner");
            var stage = StageKey(k); var s = PosOf(k); // an entry has one stage: the one sent (older screens) doesn't matter
            var v = Pos(k.Type, req.Field); if (v == null) return Bad($"The field position must be {string.Join(" or ", PositionsOf(k.Type))}");
            var verify = req.Verify == true;
            if (verify && v.Length == 0) return Bad("Set the field position before verifying it");
            if (verify && v != s.Req) return Bad($"It can only be verified when it is {s.Req}, as required");
            var evs = new List<SpadeEvent>();
            if (v == s.Field && !verify) return Results.Ok(new { item = Dto(k), events = Array.Empty<object>() });
            var changed = v != s.Field;
            s.Field = v;
            if (changed || verify) { s.VerBy = ""; s.VerName = ""; s.VerAt = null; s.VerAdmin = false; }
            if (verify) { s.VerBy = c.Email; s.VerName = c.Name; s.VerAt = DateTime.UtcNow; s.VerAdmin = c.Admin; }
            await db.SpadeItems.ReplaceOneAsync(x => x.Id == id, k);
            evs.Add(await LogAsync(db, ws, id, c, "sys", v.Length == 0 ? $"Field position cleared by {c.Name}" : changed
                ? $"Field position set to {v}{(verify ? " and verified in the field" : "")} by {c.Name}"
                : $"{v} verified in the field by {c.Name}"));
            await access.AuditAsync(http.User, ws, "spades.field", $"{k.Ref}: {stage} {(v.Length == 0 ? "not set" : v)}{(verify ? " verified" : "")}");
            return Results.Ok(new { item = Dto(k), events = evs.Select(Dto) });
        });

        g.MapPost("/{id}/comments", async (string ws, string id, CommentRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Not allowed");
            if (!await db.SpadeItems.Find(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted).AnyAsync()) return Results.NotFound(new { message = "That item is no longer on the list" });
            var text = Clean(req.Text, MaxComment);
            var files = await FilesAsync(db, c, req.Files);
            if (files == null) return Bad($"Attach up to {MaxFiles} files you uploaded");
            if (text.Length == 0 && files.Count == 0) return Bad("Write a comment first");
            return Results.Ok(new { events = new[] { Dto(await LogAsync(db, ws, id, c, "cm", text, files)) } });
        });

        g.MapPost("/files", async (string ws, HttpRequest request, MongoStore db, AccessService access) =>
        {
            var c = await CtxAsync(db, access, request.HttpContext.User, ws); if (c == null) return No("Not allowed");
            if (!request.HasFormContentType) return Bad("Send the file as multipart/form-data");
            var form = await request.ReadFormAsync();
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Bad("No file");
            if (file.Length > MaxFileBytes) return Bad($"{Path.GetFileName(file.FileName)} is over 15 MB");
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

        // a list pasted or read from a spreadsheet: new references are added, ones already there get their details updated
        // (field positions and verifications already recorded stay unless the row gives a different field position)
        g.MapPost("/import", async (string ws, ImportRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can import items");
            var rows = req.Items ?? Array.Empty<ItemRequest>();
            if (rows.Length == 0) return Bad("Nothing to import");
            if (rows.Length > MaxImport) return Bad($"Import up to {MaxImport} items at a time");
            var people = await PeopleAsync(db);
            // an entry is its stage and reference: the same reference in the other stage is a different entry
            var existing = (await db.SpadeItems.Find(x => x.WorkspaceId == ws && !x.Deleted).ToListAsync())
                .GroupBy(x => StageKey(x) + "\n" + x.Ref, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
            var errors = new List<string>(); var adds = new List<SpadeItem>(); var edits = new List<(SpadeItem K, List<string> N)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rows.Length; i++)
            {
                var r = rows[i]; var reff = Clean(r.Ref, MaxRef).ToUpperInvariant();
                if (reff.Length == 0) { errors.Add($"Row {i + 1}: no reference number"); continue; }
                var rs = StageOfNew(r);
                if (rs == null) { errors.Add($"Row {i + 1}: the stage must be Pre-Startup or Post-Startup"); continue; }
                if (!seen.Add(rs + "\n" + reff)) { errors.Add($"Row {i + 1}: {reff} is in the {StageLabel(rs)} list twice"); continue; }
                if (existing.TryGetValue(rs + "\n" + reff, out var k))
                {
                    var notes = new List<string>();
                    var err = Apply(k, r with { Ref = null, Stage = null }, people, false, notes);
                    if (err != null) errors.Add($"{reff}: {err}"); else if (notes.Count > 0) edits.Add((k, notes));
                }
                else
                {
                    var n = new SpadeItem { Id = Guid.NewGuid().ToString("N"), WorkspaceId = ws, CreatedBy = c.Email };
                    var err = Apply(n, r with { Ref = reff, Stage = rs }, people, true, new());
                    if (err != null) errors.Add($"{reff}: {err}"); else adds.Add(n);
                }
            }
            if (errors.Count > 0) return Results.BadRequest(new { message = $"Nothing was imported: {errors.Count} row{(errors.Count == 1 ? "" : "s")} to fix", errors = errors.Take(50) });
            if (adds.Count > 0) await db.SpadeItems.InsertManyAsync(adds);
            foreach (var a in adds) await LogAsync(db, ws, a.Id, c, "sys", $"Imported by {c.Name}");
            foreach (var (k, notes) in edits)
            {
                await db.SpadeItems.ReplaceOneAsync(x => x.Id == k.Id, k);
                await LogAsync(db, ws, k.Id, c, "sys", "Import: " + string.Join("; ", notes.Select(n => By(n, c.Name))));
            }
            await access.AuditAsync(http.User, ws, "spades.import", $"{adds.Count} added, {edits.Count} updated");
            return Results.Ok(new { added = adds.Count, updated = edits.Count, unchanged = rows.Length - adds.Count - edits.Count });
        });

        // the marked-up P&ID (1 Jan): where each item is circled on a PDF of the P&IDs uploaded through /files. The screen reads the PDF
        // and finds each callout's circle; this keeps, per item, the file, the page and the circle (PDF points). A row with no page clears
        // that item's location. Administrators only; each change is in the item's history.
        g.MapPost("/marks", async (string ws, MarksRequest req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can say where items are on the P&ID");
            var rows = req.Marks ?? Array.Empty<MarkRow>();
            if (rows.Length == 0) return Bad("Nothing to save");
            if (rows.Length > MaxImport) return Bad($"Up to {MaxImport} items at a time");
            string fileId = (req.File ?? "").Trim(), fileName = "";
            if (rows.Any(r => (r.Page ?? 0) > 0))
            {
                var f = fileId.Length == 0 ? null : await db.Files.Find(x => x.Id == fileId).Project(x => new { x.FileName, x.ContentType }).FirstOrDefaultAsync();
                if (f == null) return Bad("Upload the marked-up PDF first");
                if (f.ContentType != "application/pdf" && !f.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return Bad("The mark-up has to be a PDF");
                fileName = Clean(f.FileName, 200);
            }
            foreach (var r in rows)
            {
                if (string.IsNullOrWhiteSpace(r.Id)) return Bad("Each row needs the item's id");
                if ((r.Page ?? 0) <= 0) continue;
                if (r.Page > 5000 || r.Rect == null || r.Rect.Length != 4 || r.Rect.Any(v => double.IsNaN(v) || double.IsInfinity(v) || Math.Abs(v) > 1e6)
                    || r.Rect[2] <= r.Rect[0] || r.Rect[3] <= r.Rect[1]) return Bad("A location needs a page and a circle (x0, y0, x1, y1)");
            }
            var ids = rows.Select(r => r.Id!.Trim()).Distinct().ToList();
            var items = await db.SpadeItems.Find(x => x.WorkspaceId == ws && !x.Deleted && ids.Contains(x.Id)).ToListAsync();
            var changed = new List<SpadeItem>(); var evs = new List<SpadeEvent>();
            foreach (var r in rows)
            {
                var k = items.FirstOrDefault(x => x.Id == r.Id!.Trim()); if (k == null || changed.Contains(k)) continue;
                var m = (r.Page ?? 0) > 0 ? new SpadeMark { File = fileId, Name = fileName, Page = r.Page!.Value, Rect = r.Rect!.Select(v => Math.Round(v, 1)).ToArray(), Hand = r.Hand == true } : null;
                if (m == null ? k.Mark == null : k.Mark != null && k.Mark.File == m.File && k.Mark.Page == m.Page && k.Mark.Rect.SequenceEqual(m.Rect) && k.Mark.Hand == m.Hand) continue;
                k.Mark = m;
                await db.SpadeItems.UpdateOneAsync(x => x.Id == k.Id, Builders<SpadeItem>.Update.Set(x => x.Mark, m));
                evs.Add(await LogAsync(db, ws, k.Id, c, "sys", m == null ? $"Location on the P&ID mark-up removed by {c.Name}" : m.Hand ? $"Ring moved on the P&ID mark-up ({m.Name}, page {m.Page}) by {c.Name}" : $"Located on the P&ID mark-up ({m.Name}, page {m.Page}) by {c.Name}"));
                changed.Add(k);
            }
            if (changed.Count > 0) await access.AuditAsync(http.User, ws, "spades.marks", $"{changed.Count} located on the P&ID mark-up");
            return Results.Ok(new { items = changed.Select(Dto), events = evs.Select(Dto) });
        });

        // delete keeps the record (deleted = true) so Undo can bring it back
        g.MapDelete("/{id}", async (string ws, string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can delete items");
            var k = await db.SpadeItems.FindOneAndUpdateAsync(x => x.Id == id && x.WorkspaceId == ws && !x.Deleted, Builders<SpadeItem>.Update.Set(x => x.Deleted, true));
            if (k == null) return Results.NoContent();
            await LogAsync(db, ws, id, c, "sys", $"Deleted by {c.Name}");
            await access.AuditAsync(http.User, ws, "spades.delete", k.Ref);
            return Results.NoContent();
        });

        g.MapPost("/{id}/restore", async (string ws, string id, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null || !c.Admin) return No("Only an administrator or a workspace owner can restore items");
            var k = await db.SpadeItems.Find(x => x.Id == id && x.WorkspaceId == ws && x.Deleted).FirstOrDefaultAsync();
            if (k == null) return Results.NotFound(new { message = "That item can't be restored" });
            if (await TakenAsync(db, ws, k.Ref, StageKey(k), k.Id)) return Bad($"{k.Ref} is in {StageLabel(StageKey(k))} again already");
            k = await db.SpadeItems.FindOneAndUpdateAsync(x => x.Id == id, Builders<SpadeItem>.Update.Set(x => x.Deleted, false),
                new FindOneAndUpdateOptions<SpadeItem> { ReturnDocument = ReturnDocument.After });
            var e = await LogAsync(db, ws, id, c, "sys", $"Restored by {c.Name}");
            await access.AuditAsync(http.User, ws, "spades.restore", k.Ref);
            return Results.Ok(new { item = Dto(k), events = new[] { Dto(e) } });
        });
    }
}
