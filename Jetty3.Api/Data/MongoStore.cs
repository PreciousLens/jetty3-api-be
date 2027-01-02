using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Jetty3.Api.Data;

/// <summary>MongoDB Atlas store for Jetty3 (replaces SQL Server / EF Core).</summary>
public sealed class MongoStore
{
    private readonly IMongoDatabase _db;
    public MongoStore(IMongoDatabase db) => _db = db;

    public IMongoCollection<AppState> States => _db.GetCollection<AppState>("appState");
    public IMongoCollection<StateHistory> History => _db.GetCollection<StateHistory>("stateHistory");
    public IMongoCollection<AppUser> Users => _db.GetCollection<AppUser>("users");
    public IMongoCollection<StoredFile> Files => _db.GetCollection<StoredFile>("storedFiles");
    public IMongoCollection<Workspace> Workspaces => _db.GetCollection<Workspace>("workspaces");
    public IMongoCollection<WorkspaceMember> Members => _db.GetCollection<WorkspaceMember>("workspaceMembers");
    public IMongoCollection<AccessGroup> Groups => _db.GetCollection<AccessGroup>("accessGroups");
    public IMongoCollection<GroupRole> GroupRoles => _db.GetCollection<GroupRole>("groupRoles");
    public IMongoCollection<WorkspaceModule> Modules => _db.GetCollection<WorkspaceModule>("workspaceModules");
    public IMongoCollection<RolePermission> Permissions => _db.GetCollection<RolePermission>("rolePermissions");
    public IMongoCollection<CustomRole> CustomRoles => _db.GetCollection<CustomRole>("customRoles");
    public IMongoCollection<AuditEntry> Audit => _db.GetCollection<AuditEntry>("auditLog");
    public IMongoCollection<UserPref> Prefs => _db.GetCollection<UserPref>("userPrefs");
    public IMongoCollection<WorkspaceState> WsStates => _db.GetCollection<WorkspaceState>("workspaceStates");
    public IMongoCollection<WorkspaceStateHistory> WsHistory => _db.GetCollection<WorkspaceStateHistory>("workspaceStateHistory");
    public IMongoCollection<AccessRequest> AccessRequests => _db.GetCollection<AccessRequest>("accessRequests");
    public IMongoCollection<NotificationLog> NotifyLog => _db.GetCollection<NotificationLog>("notificationLog");
    public IMongoCollection<DryCheck> DryChecks => _db.GetCollection<DryCheck>("dryRunChecks");
    public IMongoCollection<DryEvent> DryEvents => _db.GetCollection<DryEvent>("dryRunEvents");
    public IMongoCollection<SpadeItem> SpadeItems => _db.GetCollection<SpadeItem>("spadeItems");
    public IMongoCollection<SpadeEvent> SpadeEvents => _db.GetCollection<SpadeEvent>("spadeEvents");
    public IMongoCollection<ValveItem> ValveItems => _db.GetCollection<ValveItem>("valveItems");
    public IMongoCollection<ValveEvent> ValveEvents => _db.GetCollection<ValveEvent>("valveEvents");
    public IMongoCollection<Procedure> Procedures => _db.GetCollection<Procedure>("procedures");
    public IMongoCollection<ProcRun> ProcRuns => _db.GetCollection<ProcRun>("procRuns");
    public IMongoCollection<ProcCommentDoc> ProcComments => _db.GetCollection<ProcCommentDoc>("procComments");
    public IMongoCollection<ProcEventDoc> ProcEvents => _db.GetCollection<ProcEventDoc>("procEvents");
    public IMongoCollection<ProcReadDoc> ProcReads => _db.GetCollection<ProcReadDoc>("procReads");
    public IMongoCollection<ProcPersonTag> ProcPeople => _db.GetCollection<ProcPersonTag>("procPeople");
    public IMongoCollection<ProcReviewCopy> ProcReviewCopies => _db.GetCollection<ProcReviewCopy>("procReviewCopies");
    public IMongoCollection<ProcSavedStep> ProcSavedSteps => _db.GetCollection<ProcSavedStep>("procSavedSteps");
    public IMongoCollection<ProcCheckRules> ProcCheckRules => _db.GetCollection<ProcCheckRules>("procCheckRules");
    public IMongoCollection<ProcTechRun> ProcTechRuns => _db.GetCollection<ProcTechRun>("procTechRuns");
    public IMongoCollection<ProcLayout> ProcLayouts => _db.GetCollection<ProcLayout>("procLayouts");
    public IMongoCollection<ProcNotice> ProcNotices => _db.GetCollection<ProcNotice>("procNotices");
    public IMongoCollection<ProcNoticePrefs> ProcNoticePrefs => _db.GetCollection<ProcNoticePrefs>("procNoticePrefs");
    public IMongoCollection<ProcNoticeOut> ProcNoticeOut => _db.GetCollection<ProcNoticeOut>("procNoticeOutbox");
    private IMongoCollection<SeqCounter> Counters => _db.GetCollection<SeqCounter>("counters");

    public async Task PingAsync(CancellationToken ct = default) =>
        await _db.Client.GetDatabase("admin").RunCommandAsync((Command<BsonDocument>)"{ping:1}", cancellationToken: ct);

    /// <summary>Reads the administrator's custom roles into WsRoles (start-up, first use, and after each change).</summary>
    public async Task<List<CustomRole>> LoadCustomRolesAsync(CancellationToken ct = default)
    {
        var list = await CustomRoles.Find(FilterDefinition<CustomRole>.Empty).SortBy(x => x.CreatedAt).ToListAsync(ct);
        WsRoles.SetCustom(list);
        return list;
    }

    public async Task EnsureIndexesAsync(CancellationToken ct = default)
    {
        await Members.Indexes.CreateOneAsync(new CreateIndexModel<WorkspaceMember>(
            Builders<WorkspaceMember>.IndexKeys.Ascending(x => x.Email)), cancellationToken: ct);
        // stateHistory / counters use numeric _id — do not create a descending _id index (Atlas rejects it).
        await WsHistory.Indexes.CreateOneAsync(new CreateIndexModel<WorkspaceStateHistory>(
            Builders<WorkspaceStateHistory>.IndexKeys.Ascending(x => x.WorkspaceId).Ascending(x => x.Id)), cancellationToken: ct);
        await Audit.Indexes.CreateOneAsync(new CreateIndexModel<AuditEntry>(
            Builders<AuditEntry>.IndexKeys.Descending(x => x.At)), cancellationToken: ct);
        await AccessRequests.Indexes.CreateOneAsync(new CreateIndexModel<AccessRequest>(
            Builders<AccessRequest>.IndexKeys.Ascending(x => x.Email)), cancellationToken: ct);
        // the lookups behind nearly every request's access check, and the Procedures comments and review copies (1 Jan, speed).
        // Each on its own: one that can't be made is logged and skipped, never stops the server starting.
        await TryIndex(Permissions, Builders<RolePermission>.IndexKeys.Ascending(x => x.Role).Ascending(x => x.Scope).Ascending(x => x.Permission), ct);
        await TryIndex(Members, Builders<WorkspaceMember>.IndexKeys.Ascending(x => x.WorkspaceId).Ascending(x => x.Role), ct);
        await TryIndex(Modules, Builders<WorkspaceModule>.IndexKeys.Ascending(x => x.WorkspaceId), ct);
        await TryIndex(Users, Builders<AppUser>.IndexKeys.Ascending(x => x.IsAdmin), ct);
        await TryIndex(ProcComments, Builders<ProcCommentDoc>.IndexKeys.Ascending(x => x.ProcedureId), ct);
        await TryIndex(ProcReviewCopies, Builders<ProcReviewCopy>.IndexKeys.Ascending(x => x.ProcedureId), ct);
    }

    private static async Task TryIndex<T>(IMongoCollection<T> c, IndexKeysDefinition<T> keys, CancellationToken ct)
    {
        try { await c.Indexes.CreateOneAsync(new CreateIndexModel<T>(keys), cancellationToken: ct); }
        catch (Exception e) { Console.Error.WriteLine($"Index on {c.CollectionNamespace.CollectionName} skipped: {e.Message}"); }
    }

    public async Task<long> NextIdAsync(string name, CancellationToken ct = default)
    {
        var opts = new FindOneAndUpdateOptions<SeqCounter> { IsUpsert = true, ReturnDocument = ReturnDocument.After };
        var doc = await Counters.FindOneAndUpdateAsync(
            Builders<SeqCounter>.Filter.Eq(x => x.Id, name),
            Builders<SeqCounter>.Update.Inc(x => x.Seq, 1L),
            opts, ct);
        return doc.Seq;
    }

    /// <summary>n ids in one trip (a big import): the first of a block of n that nobody else gets.</summary>
    public async Task<long> NextIdsAsync(string name, int n, CancellationToken ct = default)
    {
        if (n < 1) n = 1;
        var opts = new FindOneAndUpdateOptions<SeqCounter> { IsUpsert = true, ReturnDocument = ReturnDocument.After };
        var doc = await Counters.FindOneAndUpdateAsync(
            Builders<SeqCounter>.Filter.Eq(x => x.Id, name),
            Builders<SeqCounter>.Update.Inc(x => x.Seq, (long)n),
            opts, ct);
        return doc.Seq - n + 1;
    }

    /// <summary>Only the version, when and by whom: what the 30-second check needs, without reading the document (1 Jan, speed).</summary>
    public async Task<(int Version, DateTime UpdatedAt, string UpdatedBy)?> GetAppStateVersionAsync(CancellationToken ct = default)
    {
        var raw = await _db.GetCollection<BsonDocument>("appState").Find(Builders<BsonDocument>.Filter.Eq("_id", 1))
            .Project(Builders<BsonDocument>.Projection.Include("version").Include("updatedAt").Include("updatedBy")).FirstOrDefaultAsync(ct);
        if (raw == null) return null;
        return (raw.GetValue("version", 1).ToInt32(), raw.GetValue("updatedAt", DateTime.UtcNow).ToUniversalTime(), raw.GetValue("updatedBy", "").AsString);
    }

    /// <summary>Load Jetty 3 app state; migrates legacy seed shape ({ data: object }) to { json: string }.</summary>
    public async Task<AppState?> GetAppStateAsync(CancellationToken ct = default)
    {
        var raw = await _db.GetCollection<BsonDocument>("appState").Find(Builders<BsonDocument>.Filter.Eq("_id", 1)).FirstOrDefaultAsync(ct);
        if (raw == null) return null;
        if (raw.Contains("json") && raw["json"].IsString)
            return new AppState
            {
                Id = 1,
                Json = raw["json"].AsString,
                Version = raw.GetValue("version", 1).ToInt32(),
                UpdatedAt = raw.GetValue("updatedAt", DateTime.UtcNow).ToUniversalTime(),
                UpdatedBy = raw.GetValue("updatedBy", "").AsString,
            };
        if (raw.Contains("data") && raw["data"].IsBsonDocument)
        {
            var json = raw["data"].ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson });
            // Prefer System.Text.Json round-trip for API consumers
            try { json = JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(json)); } catch { /* keep bson json */ }
            var s = new AppState
            {
                Id = 1,
                Json = json,
                Version = raw.GetValue("version", 1).ToInt32(),
                UpdatedAt = raw.GetValue("updatedAt", DateTime.UtcNow).ToUniversalTime(),
                UpdatedBy = raw.GetValue("updatedBy", "").AsString,
            };
            await ReplaceAppStateAsync(s, expectedVersion: null, ct);
            return s;
        }
        return null;
    }

    public Task ReplaceAppStateAsync(AppState s, int? expectedVersion, CancellationToken ct = default)
    {
        var filter = expectedVersion is int v
            ? Builders<AppState>.Filter.Eq(x => x.Id, 1) & Builders<AppState>.Filter.Eq(x => x.Version, v)
            : Builders<AppState>.Filter.Eq(x => x.Id, 1);
        return States.ReplaceOneAsync(filter, s, new ReplaceOptions { IsUpsert = expectedVersion == null }, ct);
    }

    /// <summary>Atomic version bump: returns null when expectedVersion did not match.</summary>
    public async Task<AppState?> SaveAppStateIfVersionAsync(int expectedVersion, string json, string by, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var update = Builders<AppState>.Update
            .Set(x => x.Json, json)
            .Set(x => x.Version, expectedVersion + 1)
            .Set(x => x.UpdatedAt, now)
            .Set(x => x.UpdatedBy, by);
        var filter = Builders<AppState>.Filter.Eq(x => x.Id, 1) & Builders<AppState>.Filter.Eq(x => x.Version, expectedVersion);
        var opts = new FindOneAndUpdateOptions<AppState> { ReturnDocument = ReturnDocument.After, IsUpsert = false };
        return await States.FindOneAndUpdateAsync(filter, update, opts, ct);
    }

    public async Task<WorkspaceState?> SaveWsStateIfVersionAsync(string ws, int expectedVersion, string json, string by, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var update = Builders<WorkspaceState>.Update
            .Set(x => x.Json, json)
            .Set(x => x.Version, expectedVersion + 1)
            .Set(x => x.UpdatedAt, now)
            .Set(x => x.UpdatedBy, by);
        var filter = Builders<WorkspaceState>.Filter.Eq(x => x.WorkspaceId, ws) & Builders<WorkspaceState>.Filter.Eq(x => x.Version, expectedVersion);
        var opts = new FindOneAndUpdateOptions<WorkspaceState> { ReturnDocument = ReturnDocument.After, IsUpsert = false };
        return await WsStates.FindOneAndUpdateAsync(filter, update, opts, ct);
    }

    public async Task InsertHistoryAsync(StateHistory h, CancellationToken ct = default)
    {
        if (h.Id == 0) h.Id = await NextIdAsync("stateHistory", ct);
        await History.InsertOneAsync(h, cancellationToken: ct);
    }

    public async Task InsertWsHistoryAsync(WorkspaceStateHistory h, CancellationToken ct = default)
    {
        if (h.Id == 0) h.Id = await NextIdAsync("workspaceStateHistory", ct);
        await WsHistory.InsertOneAsync(h, cancellationToken: ct);
    }

    public async Task InsertAuditAsync(AuditEntry e, CancellationToken ct = default)
    {
        if (e.Id == 0) e.Id = await NextIdAsync("auditLog", ct);
        await Audit.InsertOneAsync(e, cancellationToken: ct);
    }

    public async Task InsertAccessRequestAsync(AccessRequest r, CancellationToken ct = default)
    {
        if (r.Id == 0) r.Id = await NextIdAsync("accessRequests", ct);
        await AccessRequests.InsertOneAsync(r, cancellationToken: ct);
    }

    public async Task UpsertUserAsync(AppUser u, CancellationToken ct = default)
    {
        u.Email = u.Email.Trim().ToLowerInvariant();
        await Users.ReplaceOneAsync(x => x.Email == u.Email, u, new ReplaceOptions { IsUpsert = true }, ct);
    }

    public async Task UpsertMemberAsync(WorkspaceMember m, CancellationToken ct = default)
    {
        m.Email = m.Email.Trim().ToLowerInvariant();
        m.EnsureId();
        await Members.ReplaceOneAsync(x => x.Id == m.Id, m, new ReplaceOptions { IsUpsert = true }, ct);
    }
}
