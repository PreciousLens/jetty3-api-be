using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Jetty3.Api.Data;

/// <summary>The whole app works on one shared JSON document (gates, org chart, WEFS, schedule, risks, …).
/// Jetty 3 lives in appState (_id=1); other workspaces use workspaceStates.</summary>
public class AppState
{
    [BsonId] public int Id { get; set; } = 1;
    /// <summary>Document body as JSON text (matches API save/load).</summary>
    [BsonElement("json")] public string Json { get; set; } = "{}";
    [BsonElement("version")] public int Version { get; set; } = 1;
    [BsonElement("updatedAt")] public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("updatedBy")] public string UpdatedBy { get; set; } = "";
}

public class StateHistory
{
    [BsonId] public long Id { get; set; }
    [BsonElement("version")] public int Version { get; set; }
    [BsonElement("json")] public string Json { get; set; } = "{}";
    [BsonElement("updatedAt")] public DateTime UpdatedAt { get; set; }
    [BsonElement("updatedBy")] public string UpdatedBy { get; set; } = "";
}

public static class Roles
{
    public const string Owner = "owner", Editor = "editor", Viewer = "viewer";
}

public static class WsRoles
{
    public const string Admin = "Admin", Owner = "Owner", Editor = "Editor", Contributor = "Contributor", Viewer = "Viewer", Signatory = "Signatory";
    public static readonly string[] All = { Owner, Editor, Contributor, Viewer, Signatory };
    public static readonly string[] ForGroups = { Contributor, Viewer };
    public static bool CanWrite(string? r) => r is Admin or Owner or Editor or Contributor;
    public static bool CanManage(string? r) => r is Admin or Owner;
}

public static class Ws { public const string Jetty3 = "j3"; }

public class AppUser
{
    [BsonId] public string Email { get; set; } = "";
    [BsonElement("email")] public string EmailField { get => Email; set => Email = value; }
    [BsonElement("displayName")] public string DisplayName { get; set; } = "";
    [BsonElement("isAdmin")] public bool IsAdmin { get; set; }
    [BsonElement("department")] public string Department { get; set; } = "";
    [BsonElement("departmentByAdmin")] public bool DepartmentByAdmin { get; set; }
    [BsonElement("refInd")] public string RefInd { get; set; } = "";
    [BsonElement("totpSecret")] public string? TotpSecret { get; set; }
    [BsonElement("totpEnabled")] public bool TotpEnabled { get; set; }
    [BsonElement("totpLastStep")] public long TotpLastStep { get; set; }
    [BsonElement("accessEnds")] public DateTime? AccessEnds { get; set; }
    [BsonElement("status")] public string Status { get; set; } = "active";
    [BsonElement("lastSeenAt")] public DateTime? LastSeenAt { get; set; }
    [BsonElement("role")] public string Role { get; set; } = Roles.Editor;
    [BsonElement("isLocal")] public bool IsLocal { get; set; }
    [BsonElement("passwordHash")] public string? PasswordHash { get; set; }
    [BsonElement("failedLogins")] public int FailedLogins { get; set; }
    [BsonElement("lockedUntil")] public DateTime? LockedUntil { get; set; }
    [BsonElement("createdAt")] public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("createdBy")] public string CreatedBy { get; set; } = "";
}

public class StoredFile
{
    [BsonId] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [BsonElement("fileName")] public string FileName { get; set; } = "";
    [BsonElement("contentType")] public string ContentType { get; set; } = "application/octet-stream";
    [BsonElement("size")] public long Size { get; set; }
    [BsonElement("data")] public byte[] Data { get; set; } = Array.Empty<byte>();
    [BsonElement("uploadedAt")] public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("uploadedBy")] public string UploadedBy { get; set; } = "";
}

public class Workspace
{
    [BsonId] public string Id { get; set; } = "w" + Guid.NewGuid().ToString("N")[..12];
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("icon")] public string Icon { get; set; } = "";
    [BsonElement("color")] public int Color { get; set; }
    [BsonElement("definition")] public string Definition { get; set; } = "{}";
    [BsonElement("createdBy")] public string CreatedBy { get; set; } = "";
    [BsonElement("createdByName")] public string CreatedByName { get; set; } = "";
    [BsonElement("createdAt")] public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("updatedAt")] public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("updatedBy")] public string UpdatedBy { get; set; } = "";
}

public class WorkspaceMember
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("email")] public string Email { get; set; } = "";
    [BsonElement("role")] public string Role { get; set; } = WsRoles.Viewer;
    [BsonElement("updatedAt")] public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("updatedBy")] public string UpdatedBy { get; set; } = "";
    public static string Key(string ws, string email) => $"{ws}:{email.ToLowerInvariant()}";
    public void EnsureId() => Id = Key(WorkspaceId, Email);
}

public class AccessGroup
{
    [BsonId] public string Id { get; set; } = "g" + Guid.NewGuid().ToString("N")[..10];
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("domains")] public string Domains { get; set; } = "";
    [BsonElement("sortOrder")] public int SortOrder { get; set; }
}

public class GroupRole
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("groupId")] public string GroupId { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("role")] public string Role { get; set; } = WsRoles.Viewer;
    public static string Key(string groupId, string ws) => $"{groupId}:{ws}";
    public void EnsureId() => Id = Key(GroupId, WorkspaceId);
}

public class WorkspaceModule
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("module")] public string Module { get; set; } = "";
    public static string Key(string ws, string module) => $"{ws}:{module}";
    public void EnsureId() => Id = Key(WorkspaceId, Module);
}

public class RolePermission
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("scope")] public string Scope { get; set; } = "*";
    [BsonElement("role")] public string Role { get; set; } = "";
    [BsonElement("permission")] public string Permission { get; set; } = "";
    [BsonElement("allowed")] public bool Allowed { get; set; }
    public static string Key(string scope, string role, string perm) => $"{scope}|{role}|{perm}";
    public void EnsureId() => Id = Key(Scope, Role, Permission);
}

public class AuditEntry
{
    [BsonId] public long Id { get; set; }
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    [BsonElement("actor")] public string Actor { get; set; } = "";
    [BsonElement("actorName")] public string ActorName { get; set; } = "";
    [BsonElement("workspaceId")] public string? WorkspaceId { get; set; }
    [BsonElement("action")] public string Action { get; set; } = "";
    [BsonElement("detail")] public string Detail { get; set; } = "";
}

public class UserPref
{
    [BsonId] public string Email { get; set; } = "";
    [BsonElement("json")] public string Json { get; set; } = "{}";
    [BsonElement("updatedAt")] public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class WorkspaceState
{
    [BsonId] public string WorkspaceId { get; set; } = "";
    [BsonElement("json")] public string Json { get; set; } = "{}";
    [BsonElement("version")] public int Version { get; set; } = 1;
    [BsonElement("updatedAt")] public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("updatedBy")] public string UpdatedBy { get; set; } = "";
}

public class WorkspaceStateHistory
{
    [BsonId] public long Id { get; set; }
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("version")] public int Version { get; set; }
    [BsonElement("json")] public string Json { get; set; } = "{}";
    [BsonElement("updatedAt")] public DateTime UpdatedAt { get; set; }
    [BsonElement("updatedBy")] public string UpdatedBy { get; set; } = "";
}

public class AccessRequest
{
    [BsonId] public long Id { get; set; }
    [BsonElement("email")] public string Email { get; set; } = "";
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    [BsonElement("status")] public string Status { get; set; } = "pending";
    [BsonElement("decidedAt")] public DateTime? DecidedAt { get; set; }
    [BsonElement("decidedBy")] public string DecidedBy { get; set; } = "";
}

public class NotificationLog
{
    [BsonId] public string Key { get; set; } = "";
    [BsonElement("sentAt")] public DateTime SentAt { get; set; } = DateTime.UtcNow;
}

internal class SeqCounter
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("seq")] public long Seq { get; set; }
}

/// <summary>Dry Run tab: one checklist item. Owner is a position code (e.g. NPO/23) matched against the person's RefInd;
/// Delegate is a second code that may also update it (the contractor's checks are updated by NPO/23).</summary>
public class DryCheck
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("ref")] public string Ref { get; set; } = "";
    [BsonElement("section")] public string Section { get; set; } = "pre";
    [BsonElement("title")] public string Title { get; set; } = "";
    [BsonElement("criteria")] public string Criteria { get; set; } = "";
    [BsonElement("owner")] public string Owner { get; set; } = "";
    [BsonElement("delegate")] public string Delegate { get; set; } = "";
    [BsonElement("status")] public string Status { get; set; } = "Not Tested";
    [BsonElement("statusAt")] public DateTime? StatusAt { get; set; }
    [BsonElement("statusBy")] public string StatusBy { get; set; } = "";
    [BsonElement("deleted")] public bool Deleted { get; set; }
    [BsonElement("createdAt")] public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("createdBy")] public string CreatedBy { get; set; } = "";
}

public class DryFile
{
    [BsonElement("id")] public string Id { get; set; } = "";
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("type")] public string Type { get; set; } = "";
    [BsonElement("size")] public long Size { get; set; }
}

/// <summary>Dry Run tab: a comment, status change or edit on a check (its activity feed).</summary>
public class DryEvent
{
    [BsonId] public long Id { get; set; }
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("checkId")] public string CheckId { get; set; } = "";
    /// <summary>cm = comment, st = status change, ed = edit (Field says what: title, criteria, owner, section, add, del, restore)</summary>
    [BsonElement("kind")] public string Kind { get; set; } = "cm";
    [BsonElement("field")] public string Field { get; set; } = "";
    [BsonElement("from")] public string From { get; set; } = "";
    [BsonElement("to")] public string To { get; set; } = "";
    [BsonElement("text")] public string Text { get; set; } = "";
    /// <summary>attachments of a comment (the files themselves are in storedFiles)</summary>
    [BsonElement("files")] public List<DryFile> Files { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    [BsonElement("by")] public string By { get; set; } = "";
    [BsonElement("byName")] public string ByName { get; set; } = "";
    /// <summary>when the writer last edited this comment (null = never)</summary>
    [BsonElement("editedAt")] public DateTime? EditedAt { get; set; }
}
