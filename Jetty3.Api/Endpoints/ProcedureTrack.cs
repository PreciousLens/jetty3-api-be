using System.Text.Json;
using System.Text.Json.Nodes;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Review in suggesting mode (brief 9.4y–9.4af). Each reviewer edits a private working copy of the revision in
/// review (PUT /{id}/review/copy, saved as they type); the page compares it with the revision and shows every difference as
/// a tracked change. Finishing the review turns those changes into suggestions (text, add, del, move, or a patch of one
/// field), each checked here against the procedure as it is now. The author accepts (applied the editor's way, then
/// numbered again) or rejects each one, and can undo either: an accepted change goes back only if nothing has changed it
/// since.</summary>
public static partial class ProcedureEndpoints
{
    public record CopyBody(long? Seq, EdDocB? Doc);
    /// <summary>Prev: for new wording, the wording the reviewer started from (so a change made meanwhile is caught)</summary>
    public record TrackItemB(string? Kind, string? On, string? Field, JsonElement? Value, string? Label, string? After, string? Sec, JsonElement? Prev = null);

    private static readonly JsonSerializerOptions Js = new(JsonSerializerDefaults.Web);
    private static readonly string[] StepFields = { "text", "info", "notes", "reading", "holdPoint", "photo", "comment", "roles", "starts", "pics", "files", "links", "table", "lineup" };
    private static readonly string[] SecFields = { "title", "init", "fin" };
    private static readonly string[] OvFields = { "summary", "purpose", "start", "end", "prereq", "haz", "refs" };
    private const int MaxCopyChars = 2_000_000, MaxItems = 400, MaxValueChars = 200_000;

    private static void MapTrack(RouteGroupBuilder g)
    {
        g.MapPut("/{id}/review/copy", async (string ws, string id, CopyBody req, MongoStore db, AccessService access, HttpContext http) =>
        {
            var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            if (!CanSuggest(c, p)) return p.Status != "in_review" ? Conflict("The review has closed.") : No(RevDoneBy(p, c.Email) ? "You've finished your review." : "Only its reviewers can suggest changes.");
            if (req.Doc?.Sections == null || req.Seq is not { } seq) return Bad("The changes couldn't be read.");
            if (req.Doc.Sections.Length > MaxSections || req.Doc.Sections.Sum(s => s?.Steps?.Length ?? 0) > MaxSteps) return Bad("The procedure is too long.");
            var json = JsonSerializer.Serialize(req.Doc, Js);
            if (json.Length > MaxCopyChars) return Bad("There are too many changes to keep. Finish your review, or undo some of them.");
            var key = ProcReviewCopy.Key(p.Id, c.Email);
            // only a newer save replaces an older one (two tabs, a slow connection)
            var F = Builders<ProcReviewCopy>.Filter;
            var res = await db.ProcReviewCopies.UpdateOneAsync(F.Eq(x => x.Id, key) & F.Lt(x => x.Seq, seq), Builders<ProcReviewCopy>.Update
                .Set(x => x.Json, json).Set(x => x.Seq, seq).Set(x => x.At, DateTime.UtcNow).Set(x => x.Name, c.Name));
            if (res.MatchedCount == 0)
            {
                try { await db.ProcReviewCopies.InsertOneAsync(new ProcReviewCopy { Id = key, WorkspaceId = ws, ProcedureId = p.Id, Email = c.Email.ToLowerInvariant(), Name = c.Name, Json = json, Seq = seq }); }
                catch (MongoWriteException e) when (e.WriteError?.Category == ServerErrorCategory.DuplicateKey) { /* a newer save is already there */ }
            }
            return Results.Ok(new { seq });
        });
    }

    /// <summary>the working copies of reviewers who haven't finished, for the page</summary>
    private static async Task<List<ProcReviewCopy>> CopiesAsync(MongoStore db, Procedure p) =>
        p.Status != "in_review" ? new() : (await db.ProcReviewCopies.Find(x => x.ProcedureId == p.Id).ToListAsync()).Where(x => p.Reviewers.Any(r => Same(r.Email, x.Email)) && !RevDoneBy(p, x.Email)).ToList();

    private static object CopyJson(ProcReviewCopy x) => new { email = x.Email, name = x.Name, at = Utc(x.At), doc = JsonNode.Parse(x.Json) };
    private static JsonNode? JsonOf(string s) => s.Length == 0 ? null : JsonNode.Parse(s);

    /* ---------- finding and setting one thing in the editor's document ---------- */

    private static (int S, int I) Locate(EdDocB d, string id)
    {
        var secs = d.Sections ?? Array.Empty<EdSectionB>();
        for (var i = 0; i < secs.Length; i++) { var k = Array.FindIndex(secs[i].Steps ?? Array.Empty<EdStepB>(), x => x.Id == id); if (k >= 0) return (i, k); }
        return (-1, -1);
    }

    /// <summary>the value a suggestion is about, as JSON, in d (null when it isn't there)</summary>
    private static string FieldJson(EdDocB d, ProcSugDoc g)
    {
        string J(object? v) => JsonSerializer.Serialize(v, Js);
        var secs = d.Sections ?? Array.Empty<EdSectionB>();
        switch (g.Type)
        {
            case "add": { var (s, i) = Locate(d, g.NewId); return s < 0 ? "null" : J(secs[s].Steps![i]); }
            case "del":
            case "move":
            {
                var (s, i) = Locate(d, g.Step); if (s < 0) return "null";
                var after = i > 0 ? secs[s].Steps![i - 1].Id : "";
                return g.Type == "move" ? J(new { after, sec = secs[s].Id }) : J(new { step = secs[s].Steps![i], after, sec = secs[s].Id });
            }
        }
        if (g.Kind == "ov")
        {
            var o = d.Overview;
            return g.Field switch { "summary" => J(o?.Summary), "purpose" => J(o?.Purpose), "start" => J(o?.Start), "end" => J(o?.End), "prereq" => J(o?.Prereq), "haz" => J(o?.Haz), "refs" => J(o?.Refs), _ => "null" };
        }
        if (g.Kind == "sec")
        {
            var sc = secs.FirstOrDefault(z => z.Id == g.Step); if (sc == null) return "null";
            return g.Field switch { "title" => J(sc.Title), "init" => J(sc.Init), "fin" => J(sc.Fin), _ => "null" };
        }
        var (si, ix) = Locate(d, g.Step); if (si < 0) return "null";
        var x = secs[si].Steps![ix];
        return (g.Type == "text" ? "text" : g.Field) switch
        {
            "text" => J(x.Text), "info" => J(x.Info ?? ""), "notes" => J(x.Notes), "reading" => J(x.Reading), "holdPoint" => J(x.HoldPoint == true),
            "photo" => J(x.Photo == true), "comment" => J(x.Comment == true), "roles" => J(new { roles = x.Roles, other = x.Other ?? "" }), "starts" => J(x.Starts),
            "pics" => J(x.Pics), "files" => J(x.Files), "links" => J(x.Links), "table" => J(x.Table), "lineup" => J(x.Lineup), _ => "null",
        };
    }

    private record RolesV(string[]? Roles, string? Other);
    private record PlaceV(string? After, string? Sec);
    private record DelV(EdStepB? Step, string? After, string? Sec);

    /// <summary>d with one field set from JSON (a patch, the wording, or undoing either); null with a message when it can't be</summary>
    private static (EdDocB? Doc, string? Err) SetField(EdDocB d, string kind, string on, string field, string json)
    {
        T? V<T>() => JsonSerializer.Deserialize<T>(json, Js);
        try
        {
            if (kind == "ov")
            {
                var o = d.Overview ?? new EdOverviewB("", "", Array.Empty<string>(), "", "", Array.Empty<string>(), Array.Empty<string>(), null);
                o = field switch
                {
                    "summary" => o with { Summary = V<string>() }, "purpose" => o with { Purpose = V<string>() }, "start" => o with { Start = V<string>() }, "end" => o with { End = V<string>() },
                    "prereq" => o with { Prereq = V<string[]>() }, "haz" => o with { Haz = V<string[]>() }, "refs" => o with { Refs = V<string[]>() }, _ => throw new InvalidOperationException(),
                };
                return (d with { Overview = o }, null);
            }
            var secs = (d.Sections ?? Array.Empty<EdSectionB>()).ToArray();
            if (kind == "sec")
            {
                var k = Array.FindIndex(secs, z => z.Id == on); if (k < 0) return (null, "That section has been deleted.");
                secs[k] = field switch { "title" => secs[k] with { Title = V<string>() }, "init" => secs[k] with { Init = V<string[]>() }, "fin" => secs[k] with { Fin = V<string[]>() }, _ => throw new InvalidOperationException() };
                return (d with { Sections = secs }, null);
            }
            var (si, ix) = Locate(d, on); if (si < 0) return (null, "That step has been deleted.");
            var steps = secs[si].Steps!.ToArray(); var x = steps[ix];
            switch (field)
            {
                case "text": { var nt = V<string>(); x = x with { Text = nt, Saved = nt == x.Text ? x.Saved : null }; break; } // new wording: no longer the saved step
                case "info": x = x with { Info = V<string>() }; break;
                case "notes": x = x with { Notes = V<EdNoteB[]>() }; break;
                case "reading": x = x with { Reading = V<EdReadingB>() }; break;
                case "holdPoint": x = x with { HoldPoint = V<bool>() }; break;
                case "photo": x = x with { Photo = V<bool>() }; break;
                case "comment": x = x with { Comment = V<bool>() }; break;
                case "roles": { var r = V<RolesV>(); x = x with { Roles = r?.Roles, Other = r?.Other }; break; }
                case "starts": x = x with { Starts = V<string>() }; break;
                case "pics": x = x with { Pics = V<EdPicB[]>() }; break;
                case "files": x = x with { Files = V<EdFileB[]>() }; break;
                case "links": x = x with { Links = V<string[]>() }; break;
                case "table": x = x with { Table = V<string[][]>() }; break;
                case "lineup": x = x with { Lineup = V<EdLineupB>() }; break;
                default: return (null, "That isn't a change that can be made.");
            }
            steps[ix] = x; secs[si] = secs[si] with { Steps = steps };
            return (d with { Sections = secs }, null);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException) { return (null, "The change couldn't be read."); }
    }

    /// <summary>a step put in a section after another ("" = first); the step must not be in the document already</summary>
    private static (EdDocB? Doc, string? Err) Place(EdDocB d, EdStepB step, string after, string sec)
    {
        var secs = (d.Sections ?? Array.Empty<EdSectionB>()).ToArray();
        int si; int at;
        var (ai, ax) = after.Length > 0 ? Locate(d, after) : (-1, -1);
        if (ai >= 0) { si = ai; at = ax + 1; }
        else { si = Array.FindIndex(secs, z => z.Id == sec); if (si < 0) return (null, "The step it was to follow has been deleted, and so has its section."); at = after.Length > 0 ? (secs[si].Steps?.Length ?? 0) : 0; }
        var l = (secs[si].Steps ?? Array.Empty<EdStepB>()).ToList(); l.Insert(Math.Min(at, l.Count), step);
        secs[si] = secs[si] with { Steps = l.ToArray() };
        return (d with { Sections = secs }, null);
    }

    private static EdDocB Remove(EdDocB d, string id)
    {
        var (si, _) = Locate(d, id); if (si < 0) return d;
        var secs = d.Sections!.ToArray(); secs[si] = secs[si] with { Steps = secs[si].Steps!.Where(x => x.Id != id).ToArray() };
        return d with { Sections = secs };
    }

    /// <summary>a suggestion in suggesting mode applied to the document; null with a message when it can't be</summary>
    private static (EdDocB? Doc, string? Err) ApplyTrack(EdDocB d, ProcSugDoc g)
    {
        switch (g.Type)
        {
            case "text": return SetField(d, "step", g.Step, "text", JsonSerializer.Serialize(g.To, Js));
            case "patch": return SetField(d, g.Kind, g.Step, g.Field, g.Value);
            case "add":
            {
                if (Locate(d, g.NewId).S >= 0) return (null, "That step is already in the procedure.");
                var st = JsonSerializer.Deserialize<EdStepB>(g.Value, Js); if (st == null) return (null, "The new step couldn't be read.");
                return Place(d, st with { Id = g.NewId, RvDel = null }, g.After, g.Sec);
            }
            case "move":
            {
                var (si, ix) = Locate(d, g.Step); if (si < 0) return (null, "That step has been deleted.");
                if (g.After == g.Step) return (d, null);
                var st = d.Sections![si].Steps![ix]; var to = JsonSerializer.Deserialize<PlaceV>(g.Value, Js);
                var d2 = Remove(d, g.Step);
                if ((d2.Sections ?? Array.Empty<EdSectionB>()).FirstOrDefault(z => z.Id == d.Sections![si].Id) is { } from && (from.Steps?.Length ?? 0) == 0)
                    return (null, $"Moving it would leave section {from.Title} with no steps.");
                return Place(d2, st, to?.After ?? "", to?.Sec ?? d.Sections![si].Id);
            }
            case "del":
            {
                var (si, _) = Locate(d, g.Step); if (si < 0) return (null, "That step has been deleted already.");
                if (d.Sections![si].Steps!.Length == 1) return (null, $"Deleting it would leave section {d.Sections[si].Title} with no steps. Reject it, or ask for the section to be removed in a new revision.");
                return (Remove(d, g.Step), null);
            }
        }
        return (null, "That isn't a change that can be made.");
    }

    /// <summary>the field a change is about, for clashes: "+…" are additions, which never clash</summary>
    private static string ClashKey(ProcSugDoc g) => g.Type switch
    {
        "text" => "text", "patch" => g.Field, "limit" => "reading", "hp" => "holdPoint", "roles" => "roles", "move" => "move", "del" => "del",
        "note" => "+note", "pic" => "+pic", _ => "+" + g.Type,
    };
    private static List<EdNoteB> NotesOf(string stepId, string json)
    {
        EdNoteB[] a; try { a = JsonSerializer.Deserialize<EdNoteB[]>(json, Js) ?? Array.Empty<EdNoteB>(); } catch (JsonException) { a = Array.Empty<EdNoteB>(); }
        // notes saved before they had ids get the editor's fallback id, the same on every copy
        // (a span of none, 0 or 1 all mean the note covers its own step: the same note)
        return a.Select((n, i) => n with { Id = string.IsNullOrEmpty(n.Id) ? $"{stepId}.n{i}" : n.Id, RvDel = null, Span = n.Span is > 1 ? n.Span : 0 }).ToList();
    }
    /// <summary>the notes a notes change edits or deletes (by id); additions aren't counted</summary>
    private static HashSet<string> NotesTouched(ProcSugDoc g)
    {
        var b = NotesOf(g.Step, g.Prev); var m = NotesOf(g.Step, g.Value);
        return b.Where(n => m.FirstOrDefault(z => z.Id == n.Id) is not { } z || (z.K, z.T, z.Span) != (n.K, n.T, n.Span)).Select(n => n.Id!).ToHashSet();
    }
    /// <summary>a notes change applied note by note on the notes as they are now: its deletions, edits and additions</summary>
    private static string MergeNotes(string stepId, string baseJ, string mineJ, string curJ)
    {
        var b = NotesOf(stepId, baseJ); var m = NotesOf(stepId, mineJ); var c = NotesOf(stepId, curJ);
        foreach (var n in b) if (!m.Any(z => z.Id == n.Id)) c.RemoveAll(z => z.Id == n.Id);
        foreach (var n in m)
        {
            var o = b.FirstOrDefault(z => z.Id == n.Id); var k = c.FindIndex(z => z.Id == n.Id);
            if (o == null) { if (k < 0) c.Add(n); }
            else if ((o.K, o.T, o.Span) != (n.K, n.T, n.Span) && k >= 0) c[k] = n;
        }
        return JsonSerializer.Serialize(c, Js);
    }
    /// <summary>Two reviewers' changes clash when they change the same field of the same step (9.4al, agreed rule): deleting
    /// the step clashes with any change to it, added notes and pictures never clash, and two notes changes clash only when
    /// they edit or delete the same note.</summary>
    private static bool Clashes(ProcSugDoc a, ProcSugDoc b)
    {
        if (a.Id == b.Id || a.Step != b.Step || (a.Kind.Length > 0 ? a.Kind : "step") != (b.Kind.Length > 0 ? b.Kind : "step") || a.Type == "add" || b.Type == "add") return false;
        var ka = ClashKey(a); var kb = ClashKey(b);
        if (ka == "del" || kb == "del") return true;
        if (ka.StartsWith('+') || kb.StartsWith('+')) return false;
        if (ka == "notes" && kb == "notes") return NotesTouched(a).Overlaps(NotesTouched(b));
        return ka == kb;
    }

    /// <summary>undoing an accepted suggestion: back to what was there before, if nothing has changed it since</summary>
    private static (EdDocB? Doc, string? Err) UndoTrack(EdDocB d, ProcSugDoc g)
    {
        const string moved = "It has changed since you accepted it, so it can't be undone here. Change it in a new revision.";
        switch (g.Type)
        {
            case "add": return Locate(d, g.NewId).S < 0 ? (null, moved) : (Remove(d, g.NewId), null);
            case "del":
            {
                var p = JsonSerializer.Deserialize<DelV>(g.Prev, Js); if (p?.Step == null) return (null, moved);
                if (Locate(d, g.Step).S >= 0) return (d, null);
                return Place(d, p.Step, p.After ?? "", p.Sec ?? "");
            }
            case "move":
            {
                if (FieldJson(d, g) != g.Applied) return (null, moved);
                var p = JsonSerializer.Deserialize<PlaceV>(g.Prev, Js); var (si, ix) = Locate(d, g.Step); if (si < 0) return (null, moved);
                var st = d.Sections![si].Steps![ix];
                return Place(Remove(d, g.Step), st, p?.After ?? "", p?.Sec ?? d.Sections[si].Id);
            }
            default:
                if (FieldJson(d, g) != g.Applied) return (null, moved);
                return SetField(d, g.Type == "text" ? "step" : g.Kind, g.Step, g.Type == "text" ? "text" : g.Field, g.Prev);
        }
    }

    /// <summary>The reviewer's tracked changes, checked one by one against the procedure as it is now and made into
    /// suggestions. Each must apply on its own and leave a valid procedure. Error: which change, and why.</summary>
    private static async Task<(List<ProcSugDoc>? Sugs, string? Err)> SugsFromItems(MongoStore db, Ctx c, Procedure p, TrackItemB[] items, DateTime now)
    {
        if (items.Length > MaxItems) return (null, "There are too many changes in one review. Finish part of it, or undo some.");
        var me = new ProcPersonDoc { Name = c.Name, Email = c.Email };
        var d0 = ToEd(p); var had = FilesOf(p);
        var refOf = p.Steps.GroupBy(StepId).ToDictionary(gg => gg.Key, gg => gg.First().Ref);
        var secIds = p.Sections.Select(SecId).ToHashSet();
        // pictures and documents the reviewer added: ones they uploaded
        var ids = items.Where(i => i.Value is { } v && i.Field is "pics" or "files" or "add").SelectMany(i => FileIds(i.Value!.Value)).Where(f => !had.ContainsKey(f)).Distinct().Take(500).ToList();
        var mine = ids.Count == 0 ? new() : await db.Files.Find(x => ids.Contains(x.Id) && x.UploadedBy == c.Email)
            .Project(x => new DryFile { Id = x.Id, Name = x.FileName, Type = x.ContentType, Size = x.Size }).ToListAsync();
        var all = new Dictionary<string, DryFile>(had); foreach (var f in mine) all[f.Id] = f;
        var outp = new List<ProcSugDoc>();
        foreach (var it in items)
        {
            var kind = Clean(it.Kind, 6); var on = Clean(it.On, 60); var field = Clean(it.Field, 12); var label = Clean(it.Label, 300);
            var value = it.Value is { } jv ? jv.GetRawText() : "null";
            if (value.Length > MaxValueChars) return (null, "One of the changes is too long.");
            string What() => kind == "ov" ? "the overview" : kind == "sec" ? "a section" : refOf.TryGetValue(on, out var r) ? $"step {r}" : "a new step";
            var g = new ProcSugDoc { Id = "g" + Guid.NewGuid().ToString("N")[..12], By = me, At = now, Kind = kind, Step = on, Label = label };
            switch (field)
            {
                case "add":
                    if (kind != "step" || !IdRe.IsMatch(on) || refOf.ContainsKey(on)) return (null, "A new step couldn't be read.");
                    g.Type = "add"; g.NewId = on; g.Value = value; g.After = Clean(it.After, 60); g.Sec = Clean(it.Sec, 60);
                    if (g.After.Length > 0 && !refOf.ContainsKey(g.After) && !items.Any(z => z.Field == "add" && z.On == g.After)) return (null, "A new step follows a step that isn't in the procedure any more.");
                    if (!secIds.Contains(g.Sec)) return (null, "A new step is in a section that isn't in the procedure any more.");
                    try { g.To = JsonSerializer.Deserialize<EdStepB>(value, Js)?.Text?.Trim() ?? ""; } catch (JsonException) { return (null, "A new step couldn't be read."); }
                    break;
                case "del":
                case "move":
                    if (kind != "step" || !refOf.ContainsKey(on)) return (null, $"{What()} isn't in the procedure any more.");
                    g.Type = field;
                    if (field == "move") { g.Value = value; g.After = Clean(it.After, 60); g.Sec = Clean(it.Sec, 60); }
                    break;
                default:
                    var ok = kind switch { "step" => StepFields.Contains(field) && refOf.ContainsKey(on), "sec" => SecFields.Contains(field) && secIds.Contains(on), "ov" => OvFields.Contains(field), _ => false };
                    if (!ok) return (null, $"A change to {What()} couldn't be read.");
                    if (field == "text" && kind == "step")
                    {
                        g.Type = "text";
                        try { g.To = Clean(JsonSerializer.Deserialize<string>(value, Js), MaxText); } catch (JsonException) { return (null, $"The wording of {What()} couldn't be read."); }
                        if (g.To.Length == 0) return (null, $"The wording of {What()} is empty. Write it, or suggest deleting the step.");
                    }
                    else { g.Type = "patch"; g.Field = field; g.Value = value; }
                    break;
            }
            if (refOf.TryGetValue(on, out var rf)) g.Ref = rf;
            if (g.Type is not "add") g.Prev = FieldJson(d0, g);
            if (g.Type == "text")
            {
                g.From = JsonSerializer.Deserialize<string>(g.Prev, Js) ?? "";
                // written against older wording (the step was changed while they reviewed): kept, but it can't be accepted as is
                if (it.Prev is { ValueKind: JsonValueKind.String } pv && pv.GetString() is { } was && was != g.From) { g.From = was; g.Prev = JsonSerializer.Serialize(was, Js); }
            }
            // it must apply on its own, and leave a valid procedure
            var (d1, err) = g.Type == "add" && g.After.Length > 0 && !refOf.ContainsKey(g.After) ? ApplyTrack(d0, AfterCleared(g)) : ApplyTrack(d0, g);
            if (d1 == null) return (null, $"{What()}: {err}");
            g.Files = FileIdsOf(g).Where(f => !had.ContainsKey(f) && all.ContainsKey(f)).Select(f => all[f]).ToList();
            if (FileIdsOf(g).Any(f => !all.ContainsKey(f))) return (null, $"{What()}: a picture or document isn't one you added.");
            var (berr, _, _, _) = Build(p, d1, all); if (berr != null) return (null, $"{What()}: {berr}");
            outp.Add(g);
        }
        return (outp, null);
    }

    /// <summary>an added step that follows another added step is checked as if it followed its section's start</summary>
    private static ProcSugDoc AfterCleared(ProcSugDoc g) => new()
    {
        Id = g.Id, Type = g.Type, Kind = g.Kind, Step = g.Step, NewId = g.NewId, Value = g.Value, After = "", Sec = g.Sec, By = g.By, At = g.At,
    };

    private static IEnumerable<string> FileIds(JsonElement v)
    {
        var ids = new List<string>();
        void Walk(JsonElement e, bool inFile)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var pr in e.EnumerateObject())
                    {
                        if (pr.NameEquals("file") || pr.NameEquals("files") || pr.NameEquals("pics")) Walk(pr.Value, true);
                        else if (inFile && pr.NameEquals("id") && pr.Value.ValueKind == JsonValueKind.String) ids.Add(pr.Value.GetString()!);
                    }
                    break;
                case JsonValueKind.Array: foreach (var x in e.EnumerateArray()) Walk(x, inFile); break;
            }
        }
        Walk(v, v.ValueKind == JsonValueKind.Array);
        return ids.Where(x => x.Length is > 0 and <= 60);
    }
    private static IEnumerable<string> FileIdsOf(ProcSugDoc g)
    {
        if (g.Value.Length == 0 || g.Type is "del" or "move" or "text") return Enumerable.Empty<string>();
        if (g.Type == "patch" && g.Field is not ("pics" or "files")) return Enumerable.Empty<string>();
        using var doc = JsonDocument.Parse(g.Value);
        return FileIds(doc.RootElement.Clone()).ToList();
    }
}
