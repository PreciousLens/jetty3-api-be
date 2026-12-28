using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Jetty3.Api.Data;
using Jetty3.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using MongoDB.Driver;

namespace Jetty3.Api.Endpoints;

/// <summary>Cadence follow-ups: the links in the follow-up email, and an action owner's response (Mark done, New date,
/// Add update, Need support) saved on the board for them. Owners who can edit the board save it themselves in the app;
/// this is for owners with view-only access and for responses from the email.</summary>
public static class CadenceEndpoints
{
    public record LinkRequest(string? Token);
    public record RespondRequest(string? Ws, string? Id, string? By, string? Kind, string? Token, string? Note, string? To, string? Why, string? Text);
    public record FuPageRequest(string? Token, string? Mode);
    public record FuRespondRequest(string? Token, string? Id, string? Kind, string? Note, string? To, string? Why, string? Text);

    private static IResult Expired() => Results.Json(new { message = "This link has expired.", expired = true }, statusCode: 410);
    /// <summary>The link, if it is a live follow-up link that still holds for the board (see FollowUps.LinkHolds).</summary>
    private static async Task<(FollowUps.Link? L, WorkspaceDocs.Doc? Doc)> OpenAsync(IDataProtectionProvider dp, MongoStore db, string? token)
    {
        FollowUps.Link? l;
        try { l = FollowUps.Read(dp, token ?? ""); } catch { return (null, null); }
        if (l == null || string.IsNullOrEmpty(l.W) || string.IsNullOrEmpty(l.B)) return (null, null);
        var doc = await WorkspaceDocs.ReadAsync(db, l.W);
        return doc == null || !FollowUps.LinkHolds(doc.Data, l) ? (null, null) : (l, doc);
    }

    public static void MapCadenceEndpoints(this IEndpointRouteBuilder app)
    {
        // The pages a follow-up email link opens, with no sign-in: the link is the key. It shows only that person's own
        // actions and answers only Mark done, New date and Add update on them. An expired, changed or broken link gets
        // the same "expired" answer (no detail about why).
        var fu = app.MapGroup("/api/cadence/fu").AllowAnonymous();
        fu.MapPost("/page", async (FuPageRequest req, MongoStore db, IDataProtectionProvider dp, IConfiguration cfg) =>
        {
            var (l, doc) = await OpenAsync(dp, db, req.Token);
            if (l == null || doc == null) return Expired();
            var r = FollowUps.RulesOf(doc.Data);
            var mode = req.Mode is "evening" or "morning" or "weekly" ? req.Mode : r.Type == "morning" ? "morning" : "evening";
            var byEmail = new Dictionary<string, string>();
            if (doc.Data["meta"]?["pEmail"] is JsonObject pe)
                foreach (var kv in pe) { var e = FollowUps.Str(kv.Value).Trim().ToLowerInvariant(); if (e.Length > 0) byEmail.TryAdd(e, kv.Key); }
            var raisers = FollowUps.Items(doc.Data).Select(x => FollowUps.Str(x["raisedBy"]).Trim().ToLowerInvariant()).Where(e => e.Length > 0 && !byEmail.ContainsKey(e)).Distinct().ToList();
            foreach (var u in await db.Users.Find(x => raisers.Contains(x.Email)).ToListAsync())
                if (PersonName.Clean(u.DisplayName) is { Length: > 0 } n) byEmail.TryAdd(u.Email, n);
            string NameOf(string e) => byEmail.TryGetValue(e, out var n) ? n : AccessEndpoints.NameFromEmail(e);
            return Results.Ok(FollowUps.PageFor(doc.Data, r, l, mode, FollowUps.Today(cfg), NameOf));
        });

        fu.MapPost("/respond", async (FuRespondRequest req, MongoStore db, IDataProtectionProvider dp, IConfiguration cfg, NotifyQueue notify) =>
        {
            var (l, doc) = await OpenAsync(dp, db, req.Token);
            if (l == null || doc == null) return Expired();
            var id = (req.Id ?? "").Trim(); var kind = (req.Kind ?? "").Trim();
            var it0 = FollowUps.Items(doc.Data).FirstOrDefault(x => FollowUps.Str(x["id"]) == id);
            if (it0 == null || FollowUps.St(it0) == "update") return Results.NotFound(new { message = "That action is no longer on the board" });
            if (!FollowUps.LinkAllows(l, l.W, id, FollowUps.Owners(it0), kind)) return Results.Json(new { message = "This link can't change that action" }, statusCode: 403);

            FollowUps.Result? res = null; string? error = null;
            var today = FollowUps.Today(cfg);
            var saved = await WorkspaceDocs.ChangeAsync(db, l.W, o =>
            {
                var it = FollowUps.Items(o).FirstOrDefault(x => FollowUps.Str(x["id"]) == id);
                if (it == null || !FollowUps.LinkAllows(l, l.W, id, FollowUps.Owners(it), kind)) { error = "That action is no longer yours on the board"; return false; }
                try { res = FollowUps.Respond(it, FollowUps.RulesOf(o), kind, l.B, today, req.Note, req.To, req.Why, req.Text); return true; }
                catch (ArgumentException a) { error = a.Message; return false; }
            }, l.E!);
            if (error != null || res == null) return Results.BadRequest(new { message = error ?? "Nothing changed" });
            if (saved is { } s) notify.Enqueue(l.W, s.Before, s.After, l.E!);
            await db.InsertAuditAsync(new AuditEntry { Actor = l.E!, ActorName = l.B, WorkspaceId = l.W, Action = "cadence.respond", Detail = $"{l.B} (follow-up email link): {res.Title} · {FollowUps.Str(it0["title"])}" });
            return Results.Ok(new { msg = res.Msg, title = res.Title, sub = res.Sub });
        });

        var g = app.MapGroup("/api/cadence").RequireAuthorization();

        // ?fu=<token> → which workspace, action and person (the page is in the link: done | act | mine | board)
        g.MapPost("/link", async (LinkRequest req, MongoStore db, AccessService access, IDataProtectionProvider dp, HttpContext http) =>
        {
            FollowUps.Link? l;
            try { l = FollowUps.Read(dp, req.Token ?? ""); }
            catch (CryptographicException) { return Results.Json(new { message = "That link has expired. Links from the follow-up email last 7 days." }, statusCode: 410); }
            catch { l = null; }
            if (l == null) return Results.BadRequest(new { message = "That isn't a follow-up link" });
            if (!await access.CanReadAsync(http.User, l.W)) return Results.Json(new { message = "You don't have access to that workspace. Ask its owner to add you." }, statusCode: 403);
            return Results.Ok(new { ws = l.W, id = l.I, by = l.B });
        });

        g.MapPost("/respond", async (RespondRequest req, MongoStore db, AccessService access, IDataProtectionProvider dp, IConfiguration cfg, NotifyQueue notify, HttpContext http) =>
        {
            var ws = (req.Ws ?? "").Trim(); var id = (req.Id ?? "").Trim(); var by = (req.By ?? "").Trim(); var kind = (req.Kind ?? "").Trim();
            if (ws.Length == 0 || id.Length == 0 || kind is not ("done" or "date" or "upd" or "sup")) return Results.BadRequest(new { message = "Incomplete response" });
            var role = await access.RoleInAsync(http.User, ws);
            if (role == null) return Results.Json(new { message = "You don't have access to this workspace" }, statusCode: 403);
            var doc = await WorkspaceDocs.ReadAsync(db, ws);
            var it0 = doc == null ? null : FollowUps.Items(doc.Data).FirstOrDefault(x => FollowUps.Str(x["id"]) == id);
            if (doc == null || it0 == null) return Results.NotFound(new { message = "That action is no longer on the board" });

            // who is answering: an owner of the action (by name on the board or through its email list), the holder of their email link, or an editor
            var me = http.User.Email(); var mine = FollowUps.NamesOf(doc.Data, me, http.User.RawDisplayName());
            var owners = FollowUps.Owners(it0);
            var ok = WsRoles.CanWrite(role) || (owners.Contains(by) && mine.Contains(by));
            if (!ok && !string.IsNullOrEmpty(req.Token))
            {
                try
                {
                    var l = FollowUps.Read(dp, req.Token);
                    var linkEmail = l == null ? "" : FollowUps.EmailOf(doc.Data, l.B);
                    ok = l != null && l.W == ws && (l.I == null || l.I == id) && l.B == by && owners.Contains(by) && (linkEmail.Length == 0 || linkEmail == me || mine.Contains(by));
                }
                catch (CryptographicException) { return Results.Json(new { message = "That link has expired. Links from the follow-up email last 7 days." }, statusCode: 410); }
            }
            if (!ok) return Results.Json(new { message = owners.Count == 0 ? "This action has no owner yet" : $"Only {string.Join(" or ", owners)} can answer for this action" }, statusCode: 403);
            if (by.Length == 0) by = mine.FirstOrDefault(owners.Contains) ?? http.User.DisplayName();

            FollowUps.Result? res = null; string? error = null;
            var today = FollowUps.Today(cfg);
            var saved = await WorkspaceDocs.ChangeAsync(db, ws, o =>
            {
                var it = FollowUps.Items(o).FirstOrDefault(x => FollowUps.Str(x["id"]) == id);
                if (it == null) { error = "That action is no longer on the board"; return false; }
                try { res = FollowUps.Respond(it, FollowUps.RulesOf(o), kind, by, today, req.Note, req.To, req.Why, req.Text); return true; }
                catch (ArgumentException a) { error = a.Message; return false; }
            }, me);
            if (error != null || res == null) return Results.BadRequest(new { message = error ?? "Nothing changed" });
            if (saved is { } s) notify.Enqueue(ws, s.Before, s.After, me);
            await db.InsertAuditAsync(new AuditEntry { Actor = me, ActorName = http.User.DisplayName(), WorkspaceId = ws, Action = "cadence.respond", Detail = $"{by}: {res.Title} · {FollowUps.Str(it0["title"])}" });
            return Results.Ok(new { msg = res.Msg, title = res.Title, sub = res.Sub });
        });
    }
}
