-- 005_audit_changelog.sql
-- Creates an append-only audit trail for pricing, display settings, device pairing, and RBAC changes.

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'audit')
    EXEC(N'CREATE SCHEMA audit');
GO

IF OBJECT_ID(N'audit.ChangeLog', N'U') IS NULL
BEGIN
    CREATE TABLE audit.ChangeLog
    (
        AuditId        BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_AuditChangeLog PRIMARY KEY,
        OccurredAtUtc  DATETIME2(3)          NOT NULL CONSTRAINT DF_AuditChangeLog_OccurredAtUtc DEFAULT SYSUTCDATETIME(),
        ActorLoginGUID UNIQUEIDENTIFIER      NULL,
        ActorUsername  NVARCHAR(100)         NULL,
        Action         NVARCHAR(64)          NOT NULL,
        EntityType     NVARCHAR(40)          NOT NULL,
        EntityId       NVARCHAR(64)          NOT NULL,
        BeforeJson     NVARCHAR(MAX)         NULL,
        AfterJson      NVARCHAR(MAX)         NULL,
        IpAddress      NVARCHAR(64)          NULL,
        CorrelationId  NVARCHAR(64)          NULL
    );
END
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = N'IX_AuditChangeLog_OccurredAtUtc'
      AND object_id = OBJECT_ID(N'audit.ChangeLog')
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_AuditChangeLog_OccurredAtUtc
        ON audit.ChangeLog (OccurredAtUtc DESC, EntityType)
        INCLUDE (Action, EntityId, ActorUsername);
END
GO
