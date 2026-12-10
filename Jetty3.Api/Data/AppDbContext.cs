using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Data;

/// <summary>The whole app works on one shared JSON document (gates, org chart, WEFS, schedule, risks, …).
/// It is stored as a single row; every save is versioned and the previous version is kept in StateHistory.</summary>
public class AppState
{
    public int Id { get; set; } = 1;
    public string Json { get; set; } = "{}";
    /// <summary>Application version number the client sends back on save (optimistic concurrency).</summary>
    public int Version { get; set; } = 1;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string UpdatedBy { get; set; } = "";
    /// <summary>SQL Server rowversion — guards against two saves racing inside the same millisecond.</summary>
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

public class StateHistory
{
    public long Id { get; set; }
    public int Version { get; set; }
    public string Json { get; set; } = "{}";
    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>Legacy single-document roles (AppUsers.Role). Access is now per workspace: see <see cref="WsRoles"/>.</summary>
public static class Roles
{
    public const string Owner = "owner", Editor = "editor", Viewer = "viewer";
}

/// <summary>Per-workspace roles (Dec 2026 RBAC). Admin is app-wide (AppUsers.IsAdmin), never a workspace role.</summary>
public static class WsRoles
{
    public const string Admin = "Admin", Owner = "Owner", Editor = "Editor", Contributor = "Contributor", Viewer = "Viewer", Signatory = "Signatory";
    /// <summary>Workspace roles in the order the permission matrix uses.</summary>
    public static readonly string[] All = { Owner, Editor, Contributor, Viewer, Signatory };
    /// <summary>Roles a company group row may give (groups never own or edit everything).</summary>
    public static readonly string[] ForGroups = { Contributor, Viewer };
    public static bool CanWrite(string? r) => r is Admin or Owner or Editor or Contributor;
    public static bool CanManage(string? r) => r is Admin or Owner;
}

/// <summary>The Jetty 3 workspace id. Its data is the original shared document (AppState row 1).</summary>
public static class Ws { public const string Jetty3 = "j3"; }

/// <summary>People with explicit access. NLNG staff (single sign-on) not listed here are view-only.
/// Partner/contractor accounts are local users with a password hash.</summary>
public class AppUser
{
    public string Email { get; set; } = "";          // lower-case, primary key
    public string DisplayName { get; set; } = "";
    /// <summary>App-wide administrator: every workspace, every permission, and Administration in Settings.</summary>
    public bool IsAdmin { get; set; }
    /// <summary>From NLNG sign-in; the administrator can correct it (then sign-in no longer overwrites it).</summary>
    public string Department { get; set; } = "";
    public bool DepartmentByAdmin { get; set; }
    /// <summary>Ref indicator (e.g. NPO/28C), from NLNG sign-in.</summary>
    public string RefInd { get; set; } = "";
    /// <summary>Contractor two-step sign-in (authenticator app). The secret is encrypted with ASP.NET Data Protection.</summary>
    public string? TotpSecret { get; set; }
    public bool TotpEnabled { get; set; }
    public long TotpLastStep { get; set; }
    /// <summary>Contractor access stops after this date (null = no end date).</summary>
    public DateTime? AccessEnds { get; set; }
    /// <summary>active | suspended (suspended people keep their roles but can't open anything)</summary>
    public string Status { get; set; } = "active";
    /// <summary>Updated on every sign-in, so the directory follows NLNG sign-in names.</summary>
    public DateTime? LastSeenAt { get; set; }
    public string Role { get; set; } = Roles.Editor;  // owner | editor | viewer
    public bool IsLocal { get; set; }
    public string? PasswordHash { get; set; }
    public int FailedLogins { get; set; }
    public DateTime? LockedUntil { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string CreatedBy { get; set; } = "";
}

public class StoredFile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public long Size { get; set; }
    public byte[] Data { get; set; } = Array.Empty<byte>();
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    public string UploadedBy { get; set; } = "";
}

/// <summary>A start-up workspace card on the home page (e.g. "Jetty 3 Start-Up", "Train 8 Start-Up").
/// Jetty 3 itself is the existing shared document (AppState); rows here are the workspaces people add with "New workspace".
/// Definition holds what the set-up wizard collected (phases, milestones, starting point) as JSON.</summary>
public class Workspace
{
    public string Id { get; set; } = "w" + Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "";
    public int Color { get; set; }
    public string Definition { get; set; } = "{}";
    public string CreatedBy { get; set; } = "";       // e-mail, lower-case
    public string CreatedByName { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string UpdatedBy { get; set; } = "";
}

/// <summary>A person's role in one workspace ("j3" = Jetty 3). One Owner per workspace.</summary>
public class WorkspaceMember
{
    public string WorkspaceId { get; set; } = "";
    public string Email { get; set; } = "";
    public string Role { get; set; } = WsRoles.Viewer;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string UpdatedBy { get; set; } = "";
}

/// <summary>What everyone signed in from a company gets when they aren't listed by name (e.g. All Staff = nlng.com).</summary>
public class AccessGroup
{
    public string Id { get; set; } = "g" + Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "";
    /// <summary>Comma-separated e-mail domains, lower-case.</summary>
    public string Domains { get; set; } = "";
    public int SortOrder { get; set; }
}

public class GroupRole
{
    public string GroupId { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string Role { get; set; } = WsRoles.Viewer;
}

/// <summary>A module (tab) switched on in a workspace. No row = switched off. Cadence is always on.</summary>
public class WorkspaceModule
{
    public string WorkspaceId { get; set; } = "";
    public string Module { get; set; } = "";
}

/// <summary>A permission that differs from the built-in default. Scope "*" = all workspaces, otherwise one workspace id.</summary>
public class RolePermission
{
    public string Scope { get; set; } = "*";
    public string Role { get; set; } = "";
    public string Permission { get; set; } = "";
    public bool Allowed { get; set; }
}

/// <summary>Every change to access, roles, modules and workspace settings: who, when and what.</summary>
public class AuditEntry
{
    public long Id { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
    public string Actor { get; set; } = "";
    public string ActorName { get; set; } = "";
    public string? WorkspaceId { get; set; }
    public string Action { get; set; } = "";
    public string Detail { get; set; } = "";
}

/// <summary>Personal preferences (theme, board view, card fields, notifications) as JSON. Never shared.</summary>
public class UserPref
{
    public string Email { get; set; } = "";
    public string Json { get; set; } = "{}";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>The data of a workspace other than Jetty 3 (each workspace has its own document, versioned like AppState).</summary>
public class WorkspaceState
{
    public string WorkspaceId { get; set; } = "";
    public string Json { get; set; } = "{}";
    public int Version { get; set; } = 1;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string UpdatedBy { get; set; } = "";
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

public class WorkspaceStateHistory
{
    public long Id { get; set; }
    public string WorkspaceId { get; set; } = "";
    public int Version { get; set; }
    public string Json { get; set; } = "{}";
    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>Someone without access (or whose access ended) asked the administrator for it from the home page.
/// The administrator approves (with a role, saved with the directory) or declines it in Settings › People &amp; groups.</summary>
public class AccessRequest
{
    public long Id { get; set; }
    public string Email { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime At { get; set; } = DateTime.UtcNow;
    /// <summary>pending | approved | declined</summary>
    public string Status { get; set; } = "pending";
    public DateTime? DecidedAt { get; set; }
    public string DecidedBy { get; set; } = "";
}

/// <summary>One row per notification already sent (follow-up run, morning nudge, weekly summary), so nothing goes twice
/// even with several API instances. Key examples: fu|j3|2026-12-10|evening, nudge|a@b.com|j3|2026-12-10.</summary>
public class NotificationLog
{
    public string Key { get; set; } = "";
    public DateTime SentAt { get; set; } = DateTime.UtcNow;
}

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<AccessRequest> AccessRequests => Set<AccessRequest>();
    public DbSet<NotificationLog> NotifyLog => Set<NotificationLog>();
    public DbSet<WorkspaceMember> Members => Set<WorkspaceMember>();
    public DbSet<AccessGroup> Groups => Set<AccessGroup>();
    public DbSet<GroupRole> GroupRoles => Set<GroupRole>();
    public DbSet<WorkspaceModule> Modules => Set<WorkspaceModule>();
    public DbSet<RolePermission> Permissions => Set<RolePermission>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<UserPref> Prefs => Set<UserPref>();
    public DbSet<WorkspaceState> WsStates => Set<WorkspaceState>();
    public DbSet<WorkspaceStateHistory> WsHistory => Set<WorkspaceStateHistory>();
    public DbSet<AppState> States => Set<AppState>();
    public DbSet<StateHistory> History => Set<StateHistory>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<StoredFile> Files => Set<StoredFile>();
    public DbSet<Workspace> Workspaces => Set<Workspace>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AccessRequest>(e =>
        {
            e.ToTable("AccessRequests");
            e.HasKey(x => x.Id);
            e.Property(x => x.Email).HasMaxLength(256);
            e.Property(x => x.Name).HasMaxLength(256);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.DecidedBy).HasMaxLength(256);
            e.HasIndex(x => x.Email);
        });
        b.Entity<NotificationLog>(e =>
        {
            e.ToTable("NotificationLog");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(300);
            e.HasIndex(x => x.SentAt);
        });
        b.Entity<AppState>(e =>
        {
            e.ToTable("AppState");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Json).HasColumnType("nvarchar(max)");
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
            e.Property(x => x.RowVersion).IsRowVersion();
        });
        b.Entity<StateHistory>(e =>
        {
            e.ToTable("StateHistory");
            e.HasKey(x => x.Id);
            e.Property(x => x.Json).HasColumnType("nvarchar(max)");
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
            e.HasIndex(x => x.UpdatedAt);
        });
        b.Entity<AppUser>(e =>
        {
            e.ToTable("AppUsers");
            e.HasKey(x => x.Email);
            e.Property(x => x.Email).HasMaxLength(256);
            e.Property(x => x.DisplayName).HasMaxLength(256);
            e.Property(x => x.Role).HasMaxLength(16);
            e.Property(x => x.PasswordHash).HasMaxLength(512);
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            e.Property(x => x.Department).HasMaxLength(200);
            e.Property(x => x.RefInd).HasMaxLength(64);
            e.Property(x => x.TotpSecret).HasMaxLength(1000);
            e.Property(x => x.Status).HasMaxLength(16);
        });
        b.Entity<WorkspaceMember>(e =>
        {
            e.ToTable("WorkspaceMembers");
            e.HasKey(x => new { x.WorkspaceId, x.Email });
            e.Property(x => x.WorkspaceId).HasMaxLength(64);
            e.Property(x => x.Email).HasMaxLength(256);
            e.Property(x => x.Role).HasMaxLength(16);
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
            e.HasIndex(x => x.Email);
        });
        b.Entity<AccessGroup>(e =>
        {
            e.ToTable("AccessGroups");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Domains).HasMaxLength(1000);
        });
        b.Entity<GroupRole>(e =>
        {
            e.ToTable("GroupRoles");
            e.HasKey(x => new { x.GroupId, x.WorkspaceId });
            e.Property(x => x.GroupId).HasMaxLength(64);
            e.Property(x => x.WorkspaceId).HasMaxLength(64);
            e.Property(x => x.Role).HasMaxLength(16);
        });
        b.Entity<WorkspaceModule>(e =>
        {
            e.ToTable("WorkspaceModules");
            e.HasKey(x => new { x.WorkspaceId, x.Module });
            e.Property(x => x.WorkspaceId).HasMaxLength(64);
            e.Property(x => x.Module).HasMaxLength(32);
        });
        b.Entity<RolePermission>(e =>
        {
            e.ToTable("RolePermissions");
            e.HasKey(x => new { x.Scope, x.Role, x.Permission });
            e.Property(x => x.Scope).HasMaxLength(64);
            e.Property(x => x.Role).HasMaxLength(16);
            e.Property(x => x.Permission).HasMaxLength(64);
        });
        b.Entity<AuditEntry>(e =>
        {
            e.ToTable("AuditLog");
            e.HasKey(x => x.Id);
            e.Property(x => x.Actor).HasMaxLength(256);
            e.Property(x => x.ActorName).HasMaxLength(256);
            e.Property(x => x.WorkspaceId).HasMaxLength(64);
            e.Property(x => x.Action).HasMaxLength(64);
            e.Property(x => x.Detail).HasMaxLength(2000);
            e.HasIndex(x => x.At);
        });
        b.Entity<UserPref>(e =>
        {
            e.ToTable("UserPrefs");
            e.HasKey(x => x.Email);
            e.Property(x => x.Email).HasMaxLength(256);
            e.Property(x => x.Json).HasColumnType("nvarchar(max)");
        });
        b.Entity<WorkspaceState>(e =>
        {
            e.ToTable("WorkspaceStates");
            e.HasKey(x => x.WorkspaceId);
            e.Property(x => x.WorkspaceId).HasMaxLength(64);
            e.Property(x => x.Json).HasColumnType("nvarchar(max)");
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
            e.Property(x => x.RowVersion).IsRowVersion();
        });
        b.Entity<WorkspaceStateHistory>(e =>
        {
            e.ToTable("WorkspaceStateHistory");
            e.HasKey(x => x.Id);
            e.Property(x => x.WorkspaceId).HasMaxLength(64);
            e.Property(x => x.Json).HasColumnType("nvarchar(max)");
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
            e.HasIndex(x => new { x.WorkspaceId, x.Id });
        });
        b.Entity<StoredFile>(e =>
        {
            e.ToTable("StoredFiles");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.FileName).HasMaxLength(400);
            e.Property(x => x.ContentType).HasMaxLength(200);
            e.Property(x => x.UploadedBy).HasMaxLength(256);
            e.Property(x => x.Data).HasColumnType("varbinary(max)");
        });
        b.Entity<Workspace>(e =>
        {
            e.ToTable("Workspaces");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Icon).HasMaxLength(32);
            e.Property(x => x.Definition).HasColumnType("nvarchar(max)");
            e.Property(x => x.CreatedBy).HasMaxLength(256);
            e.Property(x => x.CreatedByName).HasMaxLength(256);
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
            e.HasIndex(x => x.CreatedAt);
        });
    }
}
