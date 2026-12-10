-- Jetty 3 Start-Up — SQL Server schema (equivalent to what the API creates itself when Database:AutoCreate = true).
-- Use this if your DBA prefers to create the database objects; then set Database:AutoCreate = false.
CREATE TABLE dbo.AppState (
    Id          INT            NOT NULL PRIMARY KEY,
    Json        NVARCHAR(MAX)  NOT NULL,
    Version     INT            NOT NULL,
    UpdatedAt   DATETIME2      NOT NULL,
    UpdatedBy   NVARCHAR(256)  NOT NULL,
    RowVersion  ROWVERSION     NOT NULL
);
CREATE TABLE dbo.StateHistory (
    Id          BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    Version     INT            NOT NULL,
    Json        NVARCHAR(MAX)  NOT NULL,
    UpdatedAt   DATETIME2      NOT NULL,
    UpdatedBy   NVARCHAR(256)  NOT NULL
);
CREATE INDEX IX_StateHistory_UpdatedAt ON dbo.StateHistory (UpdatedAt);
CREATE TABLE dbo.AppUsers (
    Email        NVARCHAR(256) NOT NULL PRIMARY KEY,
    DisplayName  NVARCHAR(256) NOT NULL,
    Role         NVARCHAR(16)  NOT NULL,      -- owner | editor | viewer
    IsLocal      BIT           NOT NULL,      -- 1 = partner account with password
    PasswordHash NVARCHAR(512) NULL,
    FailedLogins INT           NOT NULL,
    LockedUntil  DATETIME2     NULL,
    CreatedAt    DATETIME2     NOT NULL,
    CreatedBy    NVARCHAR(256) NOT NULL
);
CREATE TABLE dbo.StoredFiles (
    Id           NVARCHAR(64)   NOT NULL PRIMARY KEY,
    FileName     NVARCHAR(400)  NOT NULL,
    ContentType  NVARCHAR(200)  NOT NULL,
    Size         BIGINT         NOT NULL,
    Data         VARBINARY(MAX) NOT NULL,
    UploadedAt   DATETIME2      NOT NULL,
    UploadedBy   NVARCHAR(256)  NOT NULL
);
-- Start-up workspaces on the home page (added Dec 2026; the API also creates it on start-up when Database:AutoCreate = true)
IF OBJECT_ID(N'dbo.Workspaces', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Workspaces (
        Id            NVARCHAR(64)  NOT NULL PRIMARY KEY,
        Name          NVARCHAR(200) NOT NULL,
        Icon          NVARCHAR(32)  NOT NULL,
        Color         INT           NOT NULL,
        Definition    NVARCHAR(MAX) NOT NULL,   -- JSON: phases, milestones, starting point
        CreatedBy     NVARCHAR(256) NOT NULL,
        CreatedByName NVARCHAR(256) NOT NULL,
        CreatedAt     DATETIME2     NOT NULL,
        UpdatedAt     DATETIME2     NOT NULL,
        UpdatedBy     NVARCHAR(256) NOT NULL
    );
    CREATE INDEX IX_Workspaces_CreatedAt ON dbo.Workspaces (CreatedAt);
END

-- ===== Per-workspace access and per-workspace data (Dec 2026). Safe to run more than once; the API runs the same
-- statements on start-up when Database:AutoCreate = true. On first start the API carries today's access over
-- (Jetty 3 owner -> administrator, editors -> Jetty 3 Editors, NLNG sign-ins -> Jetty 3 Viewers through "All Staff").
IF COL_LENGTH('dbo.AppUsers', 'IsAdmin') IS NULL ALTER TABLE dbo.AppUsers ADD IsAdmin BIT NOT NULL CONSTRAINT DF_AppUsers_IsAdmin DEFAULT 0;
IF COL_LENGTH('dbo.AppUsers', 'Department') IS NULL ALTER TABLE dbo.AppUsers ADD Department NVARCHAR(200) NOT NULL CONSTRAINT DF_AppUsers_Department DEFAULT '';
IF COL_LENGTH('dbo.AppUsers', 'JobTitle') IS NULL ALTER TABLE dbo.AppUsers ADD JobTitle NVARCHAR(200) NOT NULL CONSTRAINT DF_AppUsers_JobTitle DEFAULT '';
IF COL_LENGTH('dbo.AppUsers', 'RefInd') IS NULL ALTER TABLE dbo.AppUsers ADD RefInd NVARCHAR(64) NOT NULL CONSTRAINT DF_AppUsers_RefInd DEFAULT '';
IF COL_LENGTH('dbo.AppUsers', 'Status') IS NULL ALTER TABLE dbo.AppUsers ADD Status NVARCHAR(16) NOT NULL CONSTRAINT DF_AppUsers_Status DEFAULT 'active';
IF COL_LENGTH('dbo.AppUsers', 'LastSeenAt') IS NULL ALTER TABLE dbo.AppUsers ADD LastSeenAt DATETIME2 NULL;
IF COL_LENGTH('dbo.AppUsers', 'Phone') IS NULL ALTER TABLE dbo.AppUsers ADD Phone NVARCHAR(64) NOT NULL CONSTRAINT DF_AppUsers_Phone DEFAULT '';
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


-- The service account needs SELECT, INSERT, UPDATE, DELETE on every table above (14 tables), and ALTER on dbo.AppUsers
-- the first time if the API applies the column changes itself.

-- ---------- Access requests and the notification send log (Dec 2026; same as Services/NotifySetup.cs) ----------
IF OBJECT_ID(N'dbo.AccessRequests', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AccessRequests (
        Id        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Email     NVARCHAR(256) NOT NULL,
        Name      NVARCHAR(256) NOT NULL,
        At        DATETIME2     NOT NULL,
        Status    NVARCHAR(16)  NOT NULL,   -- pending | approved | declined
        DecidedAt DATETIME2     NULL,
        DecidedBy NVARCHAR(256) NOT NULL
    );
    CREATE INDEX IX_AccessRequests_Email ON dbo.AccessRequests (Email);
END
IF OBJECT_ID(N'dbo.NotificationLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.NotificationLog (
        [Key]  NVARCHAR(300) NOT NULL PRIMARY KEY,
        SentAt DATETIME2     NOT NULL
    );
    CREATE INDEX IX_NotificationLog_SentAt ON dbo.NotificationLog (SentAt);
END
GO
