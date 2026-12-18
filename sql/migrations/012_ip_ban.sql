-- 012_ip_ban.sql
-- Per-IP failed-attempt ban for Rates login / device pair-start (MTOs DocumentationPortalIpBan pattern).

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'auth')
    EXEC(N'CREATE SCHEMA auth');
GO

IF OBJECT_ID(N'auth.IpBan', N'U') IS NULL
BEGIN
    CREATE TABLE auth.IpBan
    (
        ClientIp            NVARCHAR(45)  NOT NULL,
        FailedAttemptCount  INT           NOT NULL
            CONSTRAINT DF_auth_IpBan_FailedAttemptCount DEFAULT (0),
        WindowStartedAt     DATETIME2(0)  NOT NULL
            CONSTRAINT DF_auth_IpBan_WindowStartedAt DEFAULT (SYSUTCDATETIME()),
        BannedUntil         DATETIME2(0)  NULL,
        LastReason          NVARCHAR(64)  NULL,
        UpdatedAt           DATETIME2(0)  NOT NULL
            CONSTRAINT DF_auth_IpBan_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_auth_IpBan PRIMARY KEY CLUSTERED (ClientIp)
    );
END
GO

CREATE OR ALTER PROCEDURE auth.IpBan_GetStatus
    @ClientIp NVARCHAR(45)
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Now DATETIME2(0) = SYSUTCDATETIME();

    UPDATE auth.IpBan
    SET BannedUntil = NULL,
        UpdatedAt = @Now
    WHERE ClientIp = @ClientIp
      AND BannedUntil IS NOT NULL
      AND BannedUntil <= @Now;

    SELECT CASE
               WHEN BannedUntil IS NOT NULL AND BannedUntil > @Now THEN CAST(1 AS BIT)
               ELSE CAST(0 AS BIT)
           END AS IsBanned,
           CASE
               WHEN BannedUntil IS NOT NULL AND BannedUntil > @Now
                   THEN DATEDIFF(SECOND, @Now, BannedUntil)
               ELSE NULL
           END AS RetryAfterSeconds,
           FailedAttemptCount,
           BannedUntil,
           LastReason,
           UpdatedAt
    FROM auth.IpBan WITH (NOLOCK)
    WHERE ClientIp = @ClientIp;
END
GO

CREATE OR ALTER PROCEDURE auth.IpBan_RecordFailure
    @ClientIp              NVARCHAR(45),
    @MaxFailedAttempts     INT,
    @BanDurationMinutes    INT,
    @AttemptWindowMinutes  INT,
    @Reason                NVARCHAR(64) = NULL
AS
BEGIN
    SET NOCOUNT ON;

    IF @ClientIp IS NULL OR LTRIM(RTRIM(@ClientIp)) = N''
        RETURN;

    IF @MaxFailedAttempts < 1
        SET @MaxFailedAttempts = 1;

    IF @BanDurationMinutes < 1
        SET @BanDurationMinutes = 1;

    IF @AttemptWindowMinutes < 1
        SET @AttemptWindowMinutes = 1;

    DECLARE @Now DATETIME2(0) = SYSUTCDATETIME();
    DECLARE @Count INT;
    DECLARE @WindowStartedAt DATETIME2(0);
    DECLARE @BannedUntil DATETIME2(0);

    SELECT @Count = FailedAttemptCount,
           @WindowStartedAt = WindowStartedAt,
           @BannedUntil = BannedUntil
    FROM auth.IpBan WITH (UPDLOCK, ROWLOCK)
    WHERE ClientIp = @ClientIp;

    IF @@ROWCOUNT = 0
    BEGIN
        INSERT INTO auth.IpBan (
            ClientIp,
            FailedAttemptCount,
            WindowStartedAt,
            BannedUntil,
            LastReason,
            UpdatedAt
        )
        VALUES (
            @ClientIp,
            1,
            @Now,
            NULL,
            @Reason,
            @Now
        );
        RETURN;
    END

    IF @BannedUntil IS NOT NULL AND @BannedUntil > @Now
        RETURN;

    IF DATEDIFF(MINUTE, @WindowStartedAt, @Now) > @AttemptWindowMinutes
    BEGIN
        SET @Count = 1;
        SET @WindowStartedAt = @Now;
        SET @BannedUntil = NULL;
    END
    ELSE
    BEGIN
        SET @Count = @Count + 1;
    END

    IF @Count >= @MaxFailedAttempts
        SET @BannedUntil = DATEADD(MINUTE, @BanDurationMinutes, @Now);

    UPDATE auth.IpBan
    SET FailedAttemptCount = @Count,
        WindowStartedAt = @WindowStartedAt,
        BannedUntil = @BannedUntil,
        LastReason = COALESCE(@Reason, LastReason),
        UpdatedAt = @Now
    WHERE ClientIp = @ClientIp;
END
GO

CREATE OR ALTER PROCEDURE auth.IpBan_Clear
    @ClientIp NVARCHAR(45)
AS
BEGIN
    SET NOCOUNT ON;

    DELETE FROM auth.IpBan
    WHERE ClientIp = @ClientIp;
END
GO

CREATE OR ALTER PROCEDURE auth.IpBan_List
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Now DATETIME2(0) = SYSUTCDATETIME();

    -- Clear expired bans so the admin list stays accurate.
    UPDATE auth.IpBan
    SET BannedUntil = NULL,
        UpdatedAt = @Now
    WHERE BannedUntil IS NOT NULL
      AND BannedUntil <= @Now;

    SELECT ClientIp,
           FailedAttemptCount,
           WindowStartedAt,
           BannedUntil,
           LastReason,
           UpdatedAt,
           CASE
               WHEN BannedUntil IS NOT NULL AND BannedUntil > @Now THEN CAST(1 AS BIT)
               ELSE CAST(0 AS BIT)
           END AS IsBanned,
           CASE
               WHEN BannedUntil IS NOT NULL AND BannedUntil > @Now
                   THEN DATEDIFF(SECOND, @Now, BannedUntil)
               ELSE NULL
           END AS RetryAfterSeconds
    FROM auth.IpBan WITH (NOLOCK)
    ORDER BY
        CASE WHEN BannedUntil IS NOT NULL AND BannedUntil > @Now THEN 0 ELSE 1 END,
        UpdatedAt DESC;
END
GO
