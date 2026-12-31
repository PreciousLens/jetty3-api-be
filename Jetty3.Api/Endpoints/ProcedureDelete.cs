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
        g.MapPost("/{id}/restore", (string ws, string id, MongoStore db, AccessService access, HttpContext http) => RestoreAsync(ws, id, db, access, http));
    }

    /// <summary>Undo a delete (31 Dec). POST /{id}/restore puts a deleted procedure back in the list, with the same rights as deleting it:
    /// a draft by its author or someone who owns procedures, an approved or superseded one by an admin. Refused when the list has moved on
    /// since: another draft of the same revision is being written, or another approved copy with the same number is in the list.</summary>
    private static async Task<IResult> RestoreAsync(string ws, string id, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
        var p = await db.Procedures.Find(x => x.Id == id && x.WorkspaceId == ws && x.Deleted).FirstOrDefaultAsync();
        if (p == null || !(c.Docs || p.Status == "approved")) return Gone("There is no deleted procedure to put back.");
        if (p.Status == "draft")
        {
            if (!c.Can("write") || !(Same(p.Author?.Email ?? p.CreatedBy, c.Email) || c.Can("own")))
                return No("Only the author, or someone who owns procedures, can put this draft back.");
            if (p.RevOf.Length > 0)
            {
                var rev = await db.Procedures.Find(x => x.WorkspaceId == ws && x.RevOf == p.RevOf && x.Id != p.Id && !x.Deleted && x.Status != "approved" && x.Status != "superseded")
                    .Project(x => x.Rev).FirstOrDefaultAsync();
                if (rev != null) return Conflict($"Rev {rev} of this procedure is being written now. Delete that draft first to put this one back.");
            }
        }
        else if (p.Status is "approved" or "superseded")
        {
            if (!c.Can("admin")) return No("Only an admin can put an approved procedure back.");
            if (p.Status == "approved" && p.Code.Length > 0 && await db.Procedures.Find(x => x.WorkspaceId == ws && x.Code == p.Code && x.Id != p.Id && !x.Deleted && x.Status == "approved").AnyAsync())
                return Conflict($"Another approved copy of {p.Code} is in the list now. Delete it first to put this one back.");
        }
        else return Conflict("This procedure can't be put back.");
        var u = await db.Procedures.UpdateOneAsync(x => x.Id == p.Id && x.WorkspaceId == ws && x.Deleted,
            Builders<Procedure>.Update.Set(x => x.Deleted, false).Set(x => x.EditedAt, DateTime.UtcNow));
        if (u.ModifiedCount == 0) return Conflict("This procedure changed while you were putting it back. Reload the list.");
        var detail = p.Status == "draft" ? (p.RevOf.Length > 0 ? $"Rev {p.Rev} draft" : "draft") : $"{p.Status} Rev {p.Rev}";
        await LogAsync(db, c, p, "", "restore", detail: detail);
        await access.AuditAsync(http.User, ws, "proc.restore", $"{p.Id}: {p.Title} ({detail})");
        return Results.NoContent();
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
