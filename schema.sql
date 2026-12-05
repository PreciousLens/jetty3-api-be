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
-- The service account needs: SELECT, INSERT, UPDATE, DELETE on these five tables.
