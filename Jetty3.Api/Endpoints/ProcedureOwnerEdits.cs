using System.Text.Json;
using Jetty3.Api.Data;

namespace Jetty3.Api.Endpoints;

/// <summary>The owner resolving in the full editor (brief 9.4ay gap 1). When a procedure is sent for review, the editor's
/// document as reviewers see it is kept (Seen), and a second copy (Shadow) that each accepted suggestion is also applied to,
/// in the order they are accepted (and taken out of again when an acceptance is undone). The owner's own edits are then the
/// difference between the procedure and Shadow, so accepting a suggestion never counts as an owner edit. Each save the owner
/// makes while resolving is recorded field by field, with who and when (OwnerEdits).</summary>
public static partial class ProcedureEndpoints
{
    private static string EdJson(EdDocB d) => JsonSerializer.Serialize(d, Js);
    private static EdDocB? EdOf(string json)
    {
        if (json.Length == 0) return null;
        try { return JsonSerializer.Deserialize<EdDocB>(json, Js); } catch (JsonException) { return null; }
    }

    /// <summary>d made the way the stored procedure makes it (numbered and cleaned as a save would), so comparing it with the
    /// procedure shows only real differences; d itself when it can't be built</summary>
    private static EdDocB Normal(Procedure p, EdDocB d)
    {
        var (err, secs, steps, ov) = Build(p, d, FilesOf(p));
        if (err != null) return d;
        var t = new Procedure { Id = p.Id, OverviewNum = d.OverviewNum ?? p.OverviewNum, Num = p.Num, Sections = secs, Steps = steps, Overview = ov };
        return ToEd(t);
    }

    /// <summary>keeps what reviewers saw, when it goes for review</summary>
    private static (string Seen, string Shadow) SeenNow(Procedure p) { var j = EdJson(ToEd(p)); return (j, j); }

    /// <summary>an accepted suggestion applied to the shadow copy as well (silently left out when it doesn't apply there:
    /// the difference then shows, which is the truth)</summary>
    private static void ShadowAccept(Procedure p, ProcSugDoc g, bool notes, bool track, string was)
    {
        var sd = EdOf(p.Shadow); if (sd == null) return;
        var (d2, _) = notes ? SetField(sd, "step", g.Step, "notes", MergeNotes(g.Step, was, g.Value, FieldJson(sd, g))) : track ? ApplyTrack(sd, g) : ApplySug(sd, g);
        if (d2 != null) p.Shadow = EdJson(Normal(p, d2));
    }

    /// <summary>an accepted suggestion taken out of the shadow copy again (its acceptance undone)</summary>
    private static void ShadowUndo(Procedure p, ProcSugDoc g)
    {
        var sd = EdOf(p.Shadow); if (sd == null) return;
        EdDocB? d2 = null;
        switch (g.Type)
        {
            case "add": if (Locate(sd, g.NewId).S >= 0) d2 = Remove(sd, g.NewId); break;
            case "del":
            {
                var pv = JsonSerializer.Deserialize<DelV>(g.Prev, Js);
                if (pv?.Step != null && Locate(sd, g.Step).S < 0) d2 = Place(sd, pv.Step, pv.After ?? "", pv.Sec ?? "").Doc;
                break;
            }
            case "move":
            {
                var pv = JsonSerializer.Deserialize<PlaceV>(g.Prev, Js); var (si, ix) = Locate(sd, g.Step);
                if (si >= 0) d2 = Place(Remove(sd, g.Step), sd.Sections![si].Steps![ix], pv?.After ?? "", pv?.Sec ?? sd.Sections[si].Id).Doc;
                break;
            }
            default:
                d2 = SetField(sd, g.Type == "text" ? "step" : g.Kind, g.Step, g.Type == "text" ? "text" : g.Field, g.Prev).Doc;
                break;
        }
        if (d2 != null) p.Shadow = EdJson(Normal(p, d2));
    }

    /// <summary>what one save changed, field by field: steps added, deleted or changed, sections and the overview</summary>
    private static List<ProcOwnerEditDoc> EditsBetween(EdDocB a, EdDocB b, Procedure after, ProcPersonDoc me, DateTime now)
    {
        var outp = new List<ProcOwnerEditDoc>();
        string J(object? v) => JsonSerializer.Serialize(v, Js);
        var sa = (a.Sections ?? Array.Empty<EdSectionB>()).SelectMany(s => (s.Steps ?? Array.Empty<EdStepB>()).Select(x => x)).GroupBy(x => x.Id ?? "").ToDictionary(g => g.Key, g => g.First());
        var sb = (b.Sections ?? Array.Empty<EdSectionB>()).SelectMany(s => (s.Steps ?? Array.Empty<EdStepB>()).Select(x => x)).GroupBy(x => x.Id ?? "").ToDictionary(g => g.Key, g => g.First());
        var refOf = after.Steps.GroupBy(StepId).ToDictionary(g => g.Key, g => g.First().Ref);
        ProcOwnerEditDoc E(string kind, string on, string field, string r) => new() { Kind = kind, On = on, Ref = r, Field = field, By = me, At = now };
        foreach (var (id, x) in sb)
        {
            var r = refOf.TryGetValue(id, out var rr) ? rr : "";
            if (!sa.TryGetValue(id, out var o)) { outp.Add(E("step", id, "add", r)); continue; }
            void F(string f, object? u, object? v) { if (J(u) != J(v)) outp.Add(E("step", id, f, r)); }
            F("text", o.Text, x.Text); F("info", o.Info ?? "", x.Info ?? ""); F("notes", o.Notes, x.Notes); F("reading", o.Reading, x.Reading);
            F("holdPoint", o.HoldPoint == true, x.HoldPoint == true); F("roles", new { o.Roles, other = o.Other ?? "" }, new { x.Roles, other = x.Other ?? "" });
            F("photo", o.Photo == true, x.Photo == true); F("comment", o.Comment == true, x.Comment == true); F("starts", o.Starts, x.Starts);
            F("pics", o.Pics, x.Pics); F("files", o.Files, x.Files); F("links", o.Links, x.Links); F("table", o.Table, x.Table); F("lineup", o.Lineup, x.Lineup);
        }
        foreach (var id in sa.Keys.Where(k => !sb.ContainsKey(k))) outp.Add(E("step", id, "del", ""));
        var secA = (a.Sections ?? Array.Empty<EdSectionB>()).ToDictionary(s => s.Id ?? "", s => s); 
        foreach (var s in b.Sections ?? Array.Empty<EdSectionB>())
        {
            if (!secA.TryGetValue(s.Id ?? "", out var o)) { outp.Add(E("sec", s.Id ?? "", "add", "")); continue; }
            if (J(o.Title) != J(s.Title)) outp.Add(E("sec", s.Id ?? "", "title", ""));
            if (J(o.Init) != J(s.Init)) outp.Add(E("sec", s.Id ?? "", "init", ""));
            if (J(o.Fin) != J(s.Fin)) outp.Add(E("sec", s.Id ?? "", "fin", ""));
        }
        if (J(a.Overview) != J(b.Overview)) outp.Add(E("ov", "ov", "overview", ""));
        return outp;
    }
}
