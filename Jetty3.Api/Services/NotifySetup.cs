namespace Jetty3.Api.Services;

/// <summary>Access requests and the notification send log (Dec 2026). Safe to run repeatedly; same as the block at the end of schema.sql.</summary>
public static class NotifySetup
{
    public const string Sql = """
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
        """;
}
