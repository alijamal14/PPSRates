-- 016_account_password_options.sql
-- Windows-style account options for each user, plus a password expiry period you can configure.
--   1. dbo.LoginUsers gets MustChangePassword, CannotChangePassword, PasswordNeverExpires (all BIT,
--      default 0) and PasswordChangedAtUtc. Existing users start their expiry clock now.
--   2. auth.PasswordPolicy (one row, Id 1) holds MaxAgeDays: 0 = passwords never expire. Seeded with 90.
--   3. "Account is disabled" is the existing dbo.LoginUsers.Status (0 = disabled).
-- Safe to re-run.

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF COL_LENGTH(N'dbo.LoginUsers', N'MustChangePassword') IS NULL
    ALTER TABLE dbo.LoginUsers ADD MustChangePassword BIT NOT NULL CONSTRAINT DF_LoginUsers_MustChangePassword DEFAULT 0;
IF COL_LENGTH(N'dbo.LoginUsers', N'CannotChangePassword') IS NULL
    ALTER TABLE dbo.LoginUsers ADD CannotChangePassword BIT NOT NULL CONSTRAINT DF_LoginUsers_CannotChangePassword DEFAULT 0;
IF COL_LENGTH(N'dbo.LoginUsers', N'PasswordNeverExpires') IS NULL
    ALTER TABLE dbo.LoginUsers ADD PasswordNeverExpires BIT NOT NULL CONSTRAINT DF_LoginUsers_PasswordNeverExpires DEFAULT 0;
IF COL_LENGTH(N'dbo.LoginUsers', N'PasswordChangedAtUtc') IS NULL
    ALTER TABLE dbo.LoginUsers ADD PasswordChangedAtUtc DATETIME2(3) NULL;
GO

UPDATE dbo.LoginUsers SET PasswordChangedAtUtc = SYSUTCDATETIME() WHERE PasswordChangedAtUtc IS NULL;
GO

IF OBJECT_ID(N'auth.PasswordPolicy', N'U') IS NULL
BEGIN
    CREATE TABLE auth.PasswordPolicy
    (
        Id           INT NOT NULL CONSTRAINT PK_PasswordPolicy PRIMARY KEY CONSTRAINT CK_PasswordPolicy_Single CHECK (Id = 1),
        MaxAgeDays   INT NOT NULL CONSTRAINT CK_PasswordPolicy_MaxAge CHECK (MaxAgeDays BETWEEN 0 AND 3650),
        UpdatedAtUtc DATETIME2(3) NOT NULL CONSTRAINT DF_PasswordPolicy_UpdatedAt DEFAULT SYSUTCDATETIME(),
        UpdatedBy    UNIQUEIDENTIFIER NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM auth.PasswordPolicy WHERE Id = 1)
BEGIN
    INSERT INTO auth.PasswordPolicy (Id, MaxAgeDays) VALUES (1, 90);
    INSERT INTO audit.ChangeLog (ActorLoginGUID, ActorUsername, Action, EntityType, EntityId, BeforeJson, AfterJson, IpAddress, CorrelationId)
    VALUES (NULL, N'migration:016', N'PASSWORD_POLICY_UPDATED', N'POLICY', N'password', NULL, N'{"maxAgeDays":90}', NULL, N'016_account_password_options');
END
GO

IF DATABASE_PRINCIPAL_ID(N'pps_read_role') IS NOT NULL
    GRANT SELECT ON OBJECT::auth.PasswordPolicy TO pps_read_role;
IF DATABASE_PRINCIPAL_ID(N'pps_write_role') IS NOT NULL
    GRANT SELECT, UPDATE ON OBJECT::auth.PasswordPolicy TO pps_write_role;
GO
