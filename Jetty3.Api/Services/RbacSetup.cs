using Jetty3.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Jetty3.Api.Services;

/// <summary>Role-based access per workspace and per-workspace data (Dec 2026). The SQL is safe to run repeatedly
/// and is the same as the block at the end of schema.sql.</summary>
public static class RbacSetup
{
    public const string Sql = """
        IF COL_LENGTH('dbo.AppUsers', 'IsAdmin') IS NULL ALTER TABLE dbo.AppUsers ADD IsAdmin BIT NOT NULL CONSTRAINT DF_AppUsers_IsAdmin DEFAULT 0;
        IF COL_LENGTH('dbo.AppUsers', 'Department') IS NULL ALTER TABLE dbo.AppUsers ADD Department NVARCHAR(200) NOT NULL CONSTRAINT DF_AppUsers_Department DEFAULT '';
        IF COL_LENGTH('dbo.AppUsers', 'DepartmentByAdmin') IS NULL ALTER TABLE dbo.AppUsers ADD DepartmentByAdmin BIT NOT NULL CONSTRAINT DF_AppUsers_DepartmentByAdmin DEFAULT 0;
        IF COL_LENGTH('dbo.AppUsers', 'RefInd') IS NULL ALTER TABLE dbo.AppUsers ADD RefInd NVARCHAR(64) NOT NULL CONSTRAINT DF_AppUsers_RefInd DEFAULT '';
        IF COL_LENGTH('dbo.AppUsers', 'Status') IS NULL ALTER TABLE dbo.AppUsers ADD Status NVARCHAR(16) NOT NULL CONSTRAINT DF_AppUsers_Status DEFAULT 'active';
        IF COL_LENGTH('dbo.AppUsers', 'LastSeenAt') IS NULL ALTER TABLE dbo.AppUsers ADD LastSeenAt DATETIME2 NULL;
        IF COL_LENGTH('dbo.AppUsers', 'TotpSecret') IS NULL ALTER TABLE dbo.AppUsers ADD TotpSecret NVARCHAR(1000) NULL;
        IF COL_LENGTH('dbo.AppUsers', 'TotpEnabled') IS NULL ALTER TABLE dbo.AppUsers ADD TotpEnabled BIT NOT NULL CONSTRAINT DF_AppUsers_TotpEnabled DEFAULT 0;
        IF COL_LENGTH('dbo.AppUsers', 'TotpLastStep') IS NULL ALTER TABLE dbo.AppUsers ADD TotpLastStep BIGINT NOT NULL CONSTRAINT DF_AppUsers_TotpLastStep DEFAULT 0;
        IF COL_LENGTH('dbo.AppUsers', 'AccessEnds') IS NULL ALTER TABLE dbo.AppUsers ADD AccessEnds DATETIME2 NULL;
        IF OBJECT_ID(N'dbo.WorkspaceMembers', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.WorkspaceMembers (
                WorkspaceId NVARCHAR(64)  NOT NULL,
                Email       NVARCHAR(256) NOT NULL,
                Role        NVARCHAR(16)  NOT NULL,   -- Owner | Editor | Contributor | Viewer | Signatory
                UpdatedAt   DATETIME2     NOT NULL,
                UpdatedBy   NVARCHAR(256) NOT NULL,
                CONSTRAINT PK_WorkspaceMembers PRIMARY KEY (WorkspaceId, Email)
            );
            CREATE INDEX IX_WorkspaceMembers_Email ON dbo.WorkspaceMembers (Email);
        END
        IF OBJECT_ID(N'dbo.AccessGroups', N'U') IS NULL
            CREATE TABLE dbo.AccessGroups (
                Id        NVARCHAR(64)   NOT NULL PRIMARY KEY,
                Name      NVARCHAR(200)  NOT NULL,
                Domains   NVARCHAR(1000) NOT NULL,   -- comma-separated e-mail domains
                SortOrder INT            NOT NULL
            );
        IF OBJECT_ID(N'dbo.GroupRoles', N'U') IS NULL
            CREATE TABLE dbo.GroupRoles (
                GroupId     NVARCHAR(64) NOT NULL,
                WorkspaceId NVARCHAR(64) NOT NULL,
                Role        NVARCHAR(16) NOT NULL,   -- Contributor | Viewer
                CONSTRAINT PK_GroupRoles PRIMARY KEY (GroupId, WorkspaceId)
            );
        IF OBJECT_ID(N'dbo.WorkspaceModules', N'U') IS NULL
            CREATE TABLE dbo.WorkspaceModules (
                WorkspaceId NVARCHAR(64) NOT NULL,
                Module      NVARCHAR(32) NOT NULL,
                CONSTRAINT PK_WorkspaceModules PRIMARY KEY (WorkspaceId, Module)
            );
        IF OBJECT_ID(N'dbo.RolePermissions', N'U') IS NULL
            CREATE TABLE dbo.RolePermissions (
                Scope      NVARCHAR(64) NOT NULL,    -- '*' = all workspaces, else a workspace id
                Role       NVARCHAR(16) NOT NULL,
                Permission NVARCHAR(64) NOT NULL,
                Allowed    BIT          NOT NULL,
                CONSTRAINT PK_RolePermissions PRIMARY KEY (Scope, Role, Permission)
            );
        IF OBJECT_ID(N'dbo.AuditLog', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.AuditLog (
                Id          BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                At          DATETIME2      NOT NULL,
                Actor       NVARCHAR(256)  NOT NULL,
                ActorName   NVARCHAR(256)  NOT NULL,
                WorkspaceId NVARCHAR(64)   NULL,
                Action      NVARCHAR(64)   NOT NULL,
                Detail      NVARCHAR(2000) NOT NULL
            );
            CREATE INDEX IX_AuditLog_At ON dbo.AuditLog (At);
        END
        IF OBJECT_ID(N'dbo.UserPrefs', N'U') IS NULL
            CREATE TABLE dbo.UserPrefs (
                Email     NVARCHAR(256) NOT NULL PRIMARY KEY,
                Json      NVARCHAR(MAX) NOT NULL,
                UpdatedAt DATETIME2     NOT NULL
            );
        IF OBJECT_ID(N'dbo.WorkspaceStates', N'U') IS NULL
            CREATE TABLE dbo.WorkspaceStates (
                WorkspaceId NVARCHAR(64)  NOT NULL PRIMARY KEY,
                Json        NVARCHAR(MAX) NOT NULL,
                Version     INT           NOT NULL,
                UpdatedAt   DATETIME2     NOT NULL,
                UpdatedBy   NVARCHAR(256) NOT NULL,
                RowVersion  ROWVERSION    NOT NULL
            );
        IF OBJECT_ID(N'dbo.WorkspaceStateHistory', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.WorkspaceStateHistory (
                Id          BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                WorkspaceId NVARCHAR(64)  NOT NULL,
                Version     INT           NOT NULL,
                Json        NVARCHAR(MAX) NOT NULL,
                UpdatedAt   DATETIME2     NOT NULL,
                UpdatedBy   NVARCHAR(256) NOT NULL
            );
            CREATE INDEX IX_WorkspaceStateHistory_Ws ON dbo.WorkspaceStateHistory (WorkspaceId, Id);
        END
        """;

    /// <summary>First run of per-workspace access: carries today's access over so nobody gains or loses anything.
    /// Access:Admin becomes the administrator (or, if it isn't set, the Jetty 3 owner); Jetty 3 editors stay editors there; NLNG staff keep view access
    /// through the All Staff group; each workspace's creator becomes its Owner. Runs once (when no group exists yet).</summary>
    /// <summary>Access:Admin may be one email or a comma-separated list.</summary>
    public static HashSet<string> AdminEmails(IConfiguration cfg)
    {
        var raw = (cfg["Access:Admin"] ?? "").Trim();
        if (raw.Length == 0) raw = (cfg["Access:InitialOwner"] ?? "").Trim();
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant()).Where(x => x.Contains('@')).ToHashSet();
    }

    /// <summary>Addresses in Access:RemoveUsers (comma-separated) are wrong or retired accounts: removed from the directory,
    /// every workspace role and preferences on each start, and never made administrator. Safe to run repeatedly.</summary>
    public static HashSet<string> Listed(IConfiguration cfg)
    {
        var admins = AdminEmails(cfg);
        return (cfg["Access:RemoveUsers"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant()).Where(x => x.Contains('@') && !admins.Contains(x)).ToHashSet();
    }

    public static async Task RemoveListedAsync(AppDbContext db, IConfiguration cfg, ILogger log)
    {
        var remove = Listed(cfg);
        if (remove.Count == 0) return;
        var users = await db.Users.Where(x => remove.Contains(x.Email)).ToListAsync();
        var members = await db.Members.Where(x => remove.Contains(x.Email)).ToListAsync();
        var prefs = await db.Prefs.Where(x => remove.Contains(x.Email)).ToListAsync();
        if (users.Count + members.Count + prefs.Count == 0) return;
        db.Users.RemoveRange(users); db.Members.RemoveRange(members); db.Prefs.RemoveRange(prefs);
        foreach (var e in users.Select(x => x.Email).Union(members.Select(x => x.Email)).Distinct())
            db.Audit.Add(new AuditEntry { Actor = "system", ActorName = "System", Action = "person.remove", Detail = $"Removed {e} (listed in Access:RemoveUsers)" });
        await db.SaveChangesAsync();
        log.LogWarning("Removed {N} listed account(s) from the directory", users.Count);
    }

    /// <summary>Keeps every Access:Admin email as IsAdmin even after RBAC was already initialised (safe to run every start).</summary>
    public static async Task SyncConfiguredAdminAsync(AppDbContext db, IConfiguration cfg, ILogger log)
    {
        var admins = AdminEmails(cfg);
        if (admins.Count == 0) return;
        var remove = Listed(cfg);
        var changed = false;
        foreach (var admin in admins)
        {
            if (remove.Contains(admin)) continue;
            var u = await db.Users.FirstOrDefaultAsync(x => x.Email == admin);
            if (u is { IsAdmin: true }) continue;
            if (u != null) u.IsAdmin = true;
            else db.Users.Add(new AppUser { Email = admin, IsAdmin = true, Role = Roles.Owner, CreatedBy = "system" });
            changed = true;
            log.LogWarning("Synced Access:Admin → IsAdmin for {Admin}", admin);
        }
        if (changed) await db.SaveChangesAsync();
    }

    public static async Task InitAsync(AppDbContext db, IConfiguration cfg, ILogger log)
    {
        if (await db.Groups.AnyAsync()) return;
        var now = DateTime.UtcNow;
        var admins = AdminEmails(cfg);
        var remove = Listed(cfg);
        var users = (await db.Users.ToListAsync()).Where(u => !remove.Contains(u.Email)).ToList();
        foreach (var u in users)
        {
            // Access:Admin names administrator(s); only when none are set does the old Jetty 3 owner become administrator.
            // (The old owner, e.g. a wrong address, otherwise stays on as a Jetty 3 Editor.)
            var makeAdmin = admins.Count > 0 ? admins.Contains(u.Email) : u.Role == Roles.Owner;
            if (makeAdmin) u.IsAdmin = true;
            else db.Members.Add(new WorkspaceMember { WorkspaceId = Ws.Jetty3, Email = u.Email, Role = u.Role is Roles.Owner or Roles.Editor ? WsRoles.Editor : WsRoles.Viewer, UpdatedAt = now, UpdatedBy = "migration" });
        }
        foreach (var admin in admins)
            if (users.All(x => x.Email != admin) && db.Users.Local.All(x => x.Email != admin))
                db.Users.Add(new AppUser { Email = admin, IsAdmin = true, Role = Roles.Owner, CreatedBy = "migration" });

        // Workspace owners from configuration (Access:WorkspaceOwners:j3 = e-mail), then each workspace's creator
        var owners = cfg.GetSection("Access:WorkspaceOwners").GetChildren().ToDictionary(x => x.Key, x => (x.Value ?? "").Trim().ToLowerInvariant());
        var wss = await db.Workspaces.AsNoTracking().ToListAsync();
        void Own(string ws, string email)
        {
            if (email.Length == 0) return;
            var m = db.Members.Local.FirstOrDefault(x => x.WorkspaceId == ws && x.Email == email);
            if (m != null) m.Role = WsRoles.Owner;
            else db.Members.Add(new WorkspaceMember { WorkspaceId = ws, Email = email, Role = WsRoles.Owner, UpdatedAt = now, UpdatedBy = "migration" });
            if (users.All(x => x.Email != email) && db.Users.Local.All(x => x.Email != email)) db.Users.Add(new AppUser { Email = email, Role = Roles.Viewer, CreatedBy = "migration" });
        }
        Own(Ws.Jetty3, owners.GetValueOrDefault(Ws.Jetty3, ""));
        foreach (var w in wss) Own(w.Id, owners.GetValueOrDefault(w.Id, w.CreatedBy));

        foreach (var m in Modules.Jetty3Default) db.Modules.Add(new WorkspaceModule { WorkspaceId = Ws.Jetty3, Module = m });
        foreach (var w in wss) foreach (var m in Modules.NewDefault) db.Modules.Add(new WorkspaceModule { WorkspaceId = w.Id, Module = m });

        var staff = cfg["Access:StaffDomains"] ?? "nlng.com,nsml.com"; // NLNG and NSML staff sign in with single sign-on
        var contractors = cfg["Access:ContractorDomains"] ?? "";
        db.Groups.Add(new AccessGroup { Id = "g-staff", Name = "All Staff", Domains = staff, SortOrder = 0 });
        db.Groups.Add(new AccessGroup { Id = "g-contractors", Name = "All contractors", Domains = contractors, SortOrder = 1 });
        db.GroupRoles.Add(new GroupRole { GroupId = "g-staff", WorkspaceId = Ws.Jetty3, Role = WsRoles.Viewer }); // as before: any NLNG sign-in can view Jetty 3
        db.Audit.Add(new AuditEntry { Actor = "system", ActorName = "System", Action = "rbac.init", Detail = $"Per-workspace access set up from the existing editors list ({users.Count} people)" });
        await db.SaveChangesAsync();
        log.LogWarning("Per-workspace access initialised: {N} people carried over", users.Count);
    }
}
