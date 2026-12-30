using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Delete Draft (the list's ⋯ menu, 29 Dec). DELETE /{id} takes a draft out of the list: its author, or someone who
/// owns procedures, can delete it while it is still a draft (never once it has been sent, approved or published). The record
/// is kept and marked deleted, so the history and the audit trail stay; every list, page and notification already leaves
/// deleted procedures out. Deleting a revision's draft lets the approved one be revised again.</summary>
public static partial class ProcedureEndpoints
{
    private static void MapDelete(RouteGroupBuilder g)
    {
        g.MapDelete("/{id}", (string ws, string id, MongoStore db, AccessService access, HttpContext http) => DeleteDraftAsync(ws, id, db, access, http));
    }

    private static async Task<IResult> DeleteDraftAsync(string ws, string id, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
        var p = await ProcAsync(db, c, id); if (p == null) return Gone();
        if (p.Status != "draft") return Conflict("Only a draft can be deleted. This one has already been sent on.");
        if (!c.Can("write") || !(Same(p.Author?.Email ?? p.CreatedBy, c.Email) || c.Can("own")))
            return No("Only the author, or someone who owns procedures, can delete this draft.");
        // only while it is still a draft and not already deleted, so a send at the same moment wins
        var r = await db.Procedures.UpdateOneAsync(x => x.Id == p.Id && x.WorkspaceId == ws && x.Status == "draft" && !x.Deleted,
            Builders<Procedure>.Update.Set(x => x.Deleted, true).Set(x => x.EditedAt, DateTime.UtcNow));
        if (r.ModifiedCount == 0) return Conflict("This draft changed while you were deleting it. Reload the list and try again.");
        await LogAsync(db, c, p, "", "delete", detail: p.RevOf.Length > 0 ? $"Rev {p.Rev} draft" : "draft");
        await access.AuditAsync(http.User, ws, "proc.delete", $"{p.Id}: {p.Title}");
        return Results.NoContent();
    }
}
