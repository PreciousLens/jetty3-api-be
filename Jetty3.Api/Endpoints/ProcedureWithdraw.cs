using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Withdraw (the list's ⋯ menu, 29 Dec). POST /{id}/withdraw takes a procedure that has been sent on (in review,
/// being resolved, waiting for approval, or waiting for its checks) back to a draft its author can change. The author, or
/// someone who owns procedures, can do it; never once it is approved. The reviewers and approvers chosen stay on the draft
/// so sending it again starts from them; the round's due dates, approvals and checks are cleared. Comments and changes
/// already made in the review stay with the procedure.</summary>
public static partial class ProcedureEndpoints
{
    private static readonly string[] Withdrawable = { "in_review", "resolving", "awaiting_approval", "waiting_for_checks" };

    private static void MapWithdraw(RouteGroupBuilder g)
    {
        g.MapPost("/{id}/withdraw", (string ws, string id, MongoStore db, AccessService access, HttpContext http) => WithdrawAsync(ws, id, db, access, http));
    }

    private static async Task<IResult> WithdrawAsync(string ws, string id, MongoStore db, AccessService access, HttpContext http)
    {
        var c = await CtxAsync(db, access, http.User, ws); if (c == null) return No("Procedures aren't available to you in this workspace.");
        var p = await ProcAsync(db, c, id); if (p == null) return Gone();
        if (p.Status == "draft") return Results.Ok(new { status = "draft" }); // already withdrawn (the same request twice)
        if (!Withdrawable.Contains(p.Status)) return Conflict("Only a procedure that is still in review, approval or its checks can be withdrawn.");
        if (!c.Can("write") || !(Same(p.Author?.Email ?? p.CreatedBy, c.Email) || c.Can("own")))
            return No("Only the author, or someone who owns procedures, can withdraw it.");
        var was = p.Status; var now = DateTime.UtcNow;
        // only from the stage it was read in, so a reviewer or approver acting at the same moment wins
        var r = await db.Procedures.UpdateOneAsync(x => x.Id == p.Id && x.WorkspaceId == ws && x.Status == was && !x.Deleted,
            Builders<Procedure>.Update.Set(x => x.Status, "draft").Set(x => x.StatusAt, now).Set(x => x.EditedAt, now)
                .Set(x => x.Reviewer, null).Set(x => x.Approver, null).Set(x => x.Checker, null)
                .Set(x => x.ReviewDue, null).Set(x => x.ApproveDue, null).Set(x => x.RevDone, new List<string>())
                .Set(x => x.Approvals, new List<ProcApprovalDoc>()).Set(x => x.Gates, new List<ProcGateDoc>())
                .Set(x => x.SendCid, "").Set(x => x.Version, p.Version + 1));
        if (r.ModifiedCount == 0) return Conflict("It changed while you were withdrawing it. Reload and try again.");
        var stage = was switch { "awaiting_approval" => "approval", "waiting_for_checks" => "checks", _ => "review" };
        await LogAsync(db, c, p, "", "withdrawn", detail: $"from {stage}");
        await access.AuditAsync(http.User, ws, "proc.withdraw", $"{p.Id}: {p.Title} (from {stage})");
        return Results.Ok(new { status = "draft" });
    }
}
