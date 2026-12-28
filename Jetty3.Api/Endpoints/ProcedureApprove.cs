using Jetty3.Api.Data;
using Jetty3.Api.Services;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Approve (build step l; brief 9.7). Awaiting approval, every named approver must approve the final version.
/// The last approval makes it Approved and live: the approval date, the revision number (ProcedureRevise.cs) and the
/// next review date are set, and the approved procedure it revises (or an older one with the same document number)
/// becomes Superseded. Any approver can send it back with a reason,
/// which returns it to Resolving comments (approvals so far are cleared) and leaves the reason as an open comment the
/// author must resolve before sending it for approval again. Both are POST /{id}/review actions.</summary>
public static partial class ProcedureEndpoints
{
    private static bool IsApprover(Ctx c, Procedure p) => p.Approvers.Any(a => Same(a.Email, c.Email));
    private static bool ApprovedBy(Procedure p, string email) => p.Approvals.Any(a => Same(a.Email, email));
    private static bool CanApprove(Ctx c, Procedure p) => p.Status == "awaiting_approval" && c.Can("approve") && IsApprover(c, p) && !ApprovedBy(p, c.Email);
    private static bool CanSendBack(Ctx c, Procedure p) => p.Status == "awaiting_approval" && c.Can("approve") && IsApprover(c, p);

    private static int ReviewMonthsOf(string type) => type == "Emergency response" ? 12 : 36;

    private static async Task<IResult> ApproveActAsync(Ctx c, string ws, string id, ReviewBody req, MongoStore db, AccessService access, HttpContext http)
    {
        var act = Clean(req.Act, 20);
        var me = new ProcPersonDoc { Name = c.Name, Email = c.Email };
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var p = await ProcAsync(db, c, id); if (p == null) return Gone();
            var now = DateTime.UtcNow; var detail = "";
            if (act == "approve")
            {
                if (p.Status == "approved" && ApprovedBy(p, c.Email)) return Results.Ok(ReviewJson(c, p, new()));
                if (p.Status != "awaiting_approval") return Conflict(p.Status == "resolving" ? "It has been sent back to the author." : "It isn't waiting for approval.");
                if (!IsApprover(c, p) || !c.Can("approve")) return No("Only its approvers can approve it.");
                if (ApprovedBy(p, c.Email)) return Results.Ok(ReviewJson(c, p, new()));
                p.Approvals.Add(new ProcApprovalDoc { Name = c.Name, Email = c.Email, At = now, Comment = Clean(req.Text, MaxReason) });
                var next = p.Approvers.FirstOrDefault(a => !ApprovedBy(p, a.Email));
                if (next == null)
                {
                    p.Status = "approved"; p.StatusAt = now; p.Approver = null; p.Reviewer = null; p.OpenItems = 0;
                    p.ApprovedOn = now.ToString("yyyy-MM-dd"); p.ApprovedBy = p.Approvers.ToList();
                    p.NextReview = now.AddMonths(ReviewMonthsOf(p.Type)).ToString("yyyy-MM-dd");
                    p.Rev = await ApprovedRevAsync(db, p);
                    // the numbering is fixed as it was signed, so runs match the document even if the house style changes later
                    if (p.Num.Length == 0) p.Num = NumOf((await RulesOfAsync(db, p.WorkspaceId))?.Num) is { Length: > 0 } hn ? hn : "dec";
                    detail = $"approved as Rev {p.Rev}";
                }
                else { p.Approver = next; detail = $"waiting for {next.Name}"; }
            }
            else
            {
                if (p.Status != "awaiting_approval") return Conflict("It isn't waiting for approval.");
                if (!CanSendBack(c, p)) return No("Only its approvers can send it back.");
                var why = Clean(req.Why, MaxReason); if (why.Length == 0) return Bad("Say what needs to change.");
                if (p.Threads.Count >= MaxThreads) return Bad("There are too many comments on this procedure.");
                p.Threads.Add(new ProcThreadDoc { Id = "t" + Guid.NewGuid().ToString("N")[..12], Cid = Clean(req.Cid, 100), Kind = "back", By = me, At = now, Text = why });
                p.Status = "resolving"; p.StatusAt = now; p.Approvals = new(); p.Approver = null; p.OpenItems = OpenOf(p);
                detail = why;
            }
            var ver = p.Version;
            var F = Builders<Procedure>.Filter;
            var filter = F.Eq(x => x.Id, p.Id) & F.Eq(x => x.Status, "awaiting_approval") & (ver == 0 ? F.Or(F.Eq("version", 0), F.Exists("version", false)) : F.Eq(x => x.Version, ver));
            var up = Builders<Procedure>.Update.Set(x => x.Status, p.Status).Set(x => x.StatusAt, p.StatusAt).Set(x => x.Approvals, p.Approvals)
                .Set(x => x.Approver, p.Approver).Set(x => x.Reviewer, p.Reviewer).Set(x => x.Threads, p.Threads).Set(x => x.OpenItems, p.OpenItems)
                .Set(x => x.ApprovedOn, p.ApprovedOn).Set(x => x.ApprovedBy, p.ApprovedBy).Set(x => x.NextReview, p.NextReview).Set(x => x.Rev, p.Rev).Set(x => x.Num, p.Num).Set(x => x.Version, ver + 1);
            var res = await db.Procedures.UpdateOneAsync(filter, up);
            if (res.MatchedCount == 0) continue; // someone else acted at the same moment: read again and retry
            p.Version = ver + 1;
            var olds = await SupersedeOlderAsync(db, p, now);
            await LogAsync(db, c, p, "", act == "approve" ? (p.Status == "approved" ? "approved" : "approve") : "send_back", "", Clean(req.Cid, 100), detail);
            await access.AuditAsync(http.User, ws, "proc." + act, $"{p.Id}: {p.Title}");
            // 9.4aw: approved (owner and reviewers) and live (everyone who ran the older revision), the next approver's turn, or sent back
            if (act != "approve") await NotifyAsync(db, access, p, "returned", me, stage: "resolve", extra: new() { ["quote"] = ProcNoticeRules.Quote(detail) });
            else if (p.Status == "approved") { await NotifyAsync(db, access, p, "approved", me, stage: "view"); await LiveNoticeAsync(db, access, p, olds, me); }
            else await NotifyAsync(db, access, p, "to_approval", p.Author ?? me, stage: "approve", extra: DueOf(p.ApproveDue, now));
            return Results.Ok(ReviewJson(c, p, new()));
        }
        return Conflict("Others are working on it right now. Try again.");
    }
}
