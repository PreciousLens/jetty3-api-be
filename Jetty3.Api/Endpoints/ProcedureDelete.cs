using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Delete (the list's ⋯ menu). DELETE /{id} takes a procedure out of the list. The record is kept and marked deleted,
/// so the history, its runs and the audit trail stay; every list, page and notification already leaves deleted procedures out.
/// A draft (29 Dec): its author, or someone who owns procedures; deleting a revision's draft lets the approved one be revised again.
/// An approved or superseded procedure (30 Dec): only someone who owns procedures, and not while a run is going or waiting to be
/// closed out, or while its next revision is being written. One out for review, approval or checks is withdrawn first.</summary>
public static partial class ProcedureEndpoints
{
    private static void MapDelete(RouteGroupBuilder g)
    {
        g.MapDelete("/{id}", (string ws, string id, MongoStore db, AccessService access, HttpContext http) => DeleteAsync(ws, id, db, access, http));
    }

    private static async Task<IResult> DeleteAsync(string ws, string id, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
        var p = await ProcAsync(db, c, id); if (p == null) return Gone();
        string detail;
        if (p.Status == "draft")
        {
            if (!c.Can("write") || !(Same(p.Author?.Email ?? p.CreatedBy, c.Email) || c.Can("own")))
                return No("Only the author, or someone who owns procedures, can delete this draft.");
            detail = p.RevOf.Length > 0 ? $"Rev {p.Rev} draft" : "draft";
        }
        else if (p.Status is "approved" or "superseded")
        {
            if (!c.Can("admin")) return No("Only an admin can delete an approved procedure."); // admins only (31 Dec)
            var r = await RunAsync(db, p.Id);
            if (r?.State is "running" or "paused") return Conflict("A run is going on this procedure. Close it out before deleting the procedure.");
            if (r?.State == "complete") return Conflict("Its last run is waiting to be closed out. Close it out before deleting the procedure.");
            var rev = await db.Procedures.Find(x => x.WorkspaceId == ws && x.RevOf == p.Id && !x.Deleted && x.Status != "approved" && x.Status != "superseded")
                .Project(x => x.Rev).FirstOrDefaultAsync();
            if (rev != null) return Conflict($"Rev {rev} of this procedure is being written. Delete that draft first.");
            detail = $"{p.Status} Rev {p.Rev}";
        }
        else return Conflict("This procedure is out for review, approval or checks. Withdraw it first, then delete the draft.");
        // only while it still has the status checked above and is not already deleted, so a send at the same moment wins
        var status = p.Status;
        var u = await db.Procedures.UpdateOneAsync(x => x.Id == p.Id && x.WorkspaceId == ws && x.Status == status && !x.Deleted,
            Builders<Procedure>.Update.Set(x => x.Deleted, true).Set(x => x.EditedAt, DateTime.UtcNow));
        if (u.ModifiedCount == 0) return Conflict("This procedure changed while you were deleting it. Reload the list and try again.");
        await LogAsync(db, c, p, "", "delete", detail: detail);
        await access.AuditAsync(http.User, ws, "proc.delete", $"{p.Id}: {p.Title} ({detail})");
        return Results.NoContent();
    }
}
