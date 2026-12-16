-- 003_rbac_auth_devices.sql
-- Adds PBKDF2 / TOTP / SecurityStamp columns on dbo.LoginUsers and creates auth schema tables
-- for RBAC roles, scoped permissions, server-side sessions, paired TV devices, and revocation epoch.

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'auth')
    EXEC(N'CREATE SCHEMA auth');
GO

IF COL_LENGTH(N'dbo.LoginUsers', N'SecurityStamp') IS NULL
    ALTER TABLE dbo.LoginUsers ADD SecurityStamp UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_LoginUsers_SecurityStamp DEFAULT NEWID();
GO

IF COL_LENGTH(N'dbo.LoginUsers', N'PasswordHashV2') IS NULL
    ALTER TABLE dbo.LoginUsers ADD PasswordHashV2 NVARCHAR(512) NULL;
GO

IF COL_LENGTH(N'dbo.LoginUsers', N'TotpSecretEnc') IS NULL
    ALTER TABLE dbo.LoginUsers ADD TotpSecretEnc NVARCHAR(512) NULL;
GO

IF COL_LENGTH(N'dbo.LoginUsers', N'TotpEnabled') IS NULL
    ALTER TABLE dbo.LoginUsers ADD TotpEnabled BIT NOT NULL CONSTRAINT DF_LoginUsers_TotpEnabled DEFAULT 0;
GO

IF COL_LENGTH(N'dbo.LoginUsers', N'FailedLoginCount') IS NULL
    ALTER TABLE dbo.LoginUsers ADD FailedLoginCount INT NOT NULL CONSTRAINT DF_LoginUsers_FailedLoginCount DEFAULT 0;
GO

IF COL_LENGTH(N'dbo.LoginUsers', N'LockoutEndUtc') IS NULL
    ALTER TABLE dbo.LoginUsers ADD LockoutEndUtc DATETIME2(3) NULL;
GO

IF OBJECT_ID(N'auth.Roles', N'U') IS NULL
BEGIN
    CREATE TABLE auth.Roles
    (
        RoleId      INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_AuthRoles PRIMARY KEY,
        RoleName    NVARCHAR(64)       NOT NULL CONSTRAINT UQ_AuthRoles_RoleName UNIQUE,
        Description NVARCHAR(256)      NULL
    );
END
GO

MERGE auth.Roles AS target
USING (VALUES
    (N'SuperAdmin',    N'Full system access across users, locations, zones, settings, devices, and audit'),
    (N'TreasuryAdmin', N'Manage pricing and margins across all zones and view audit history'),
    (N'ZoneManager',   N'Manage pricing and devices within assigned zone or location scopes'),
    (N'DisplayEditor', N'Edit global, zone, or location TV display layout and ticker settings'),
    (N'BranchStaff',   N'View authorized live market rates and branch display health'),
    (N'DisplayDevice', N'Bound kiosk/TV device identity for a single location display feed'),
    (N'Auditor',       N'Read-only access to pricing settings, devices, and immutable audit logs')
) AS src(RoleName, Description)
ON target.RoleName = src.RoleName
WHEN MATCHED THEN
    UPDATE SET target.Description = src.Description
WHEN NOT MATCHED THEN
    INSERT (RoleName, Description) VALUES (src.RoleName, src.Description);
GO

IF OBJECT_ID(N'auth.UserRoles', N'U') IS NULL
BEGIN
    CREATE TABLE auth.UserRoles
    (
        LoginGUID     UNIQUEIDENTIFIER NOT NULL,
        RoleId        INT              NOT NULL,
        AssignedAtUtc DATETIME2(3)     NOT NULL CONSTRAINT DF_AuthUserRoles_AssignedAtUtc DEFAULT SYSUTCDATETIME(),
        AssignedBy    UNIQUEIDENTIFIER NULL,
        CONSTRAINT PK_AuthUserRoles PRIMARY KEY (LoginGUID, RoleId),
        CONSTRAINT FK_AuthUserRoles_LoginUsers FOREIGN KEY (LoginGUID) REFERENCES dbo.LoginUsers(LoginGUID),
        CONSTRAINT FK_AuthUserRoles_Roles FOREIGN KEY (RoleId) REFERENCES auth.Roles(RoleId)
    );
END
GO

IF OBJECT_ID(N'auth.UserScopes', N'U') IS NULL
BEGIN
    CREATE TABLE auth.UserScopes
    (
        ScopeId      BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_AuthUserScopes PRIMARY KEY,
        LoginGUID    UNIQUEIDENTIFIER      NOT NULL,
        ScopeType    NVARCHAR(20)          NOT NULL CONSTRAINT CK_AuthUserScopes_Type CHECK (ScopeType IN (N'ALL', N'ZONE', N'LOCATION')),
        ZoneId       INT                   NULL,
        LocationId   INT                   NULL,
        CreatedAtUtc DATETIME2(3)          NOT NULL CONSTRAINT DF_AuthUserScopes_CreatedAtUtc DEFAULT SYSUTCDATETIME(),
        CONSTRAINT FK_AuthUserScopes_LoginUsers FOREIGN KEY (LoginGUID) REFERENCES dbo.LoginUsers(LoginGUID),
        CONSTRAINT FK_AuthUserScopes_Zones FOREIGN KEY (ZoneId) REFERENCES dbo.Zones(ZoneID),
        CONSTRAINT FK_AuthUserScopes_Locations FOREIGN KEY (LocationId) REFERENCES dbo.Locations(Id)
    );
END
GO

IF OBJECT_ID(N'auth.Sessions', N'U') IS NULL
BEGIN
    CREATE TABLE auth.Sessions
    (
        SessionId          UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AuthSessions PRIMARY KEY,
        LoginGUID          UNIQUEIDENTIFIER NOT NULL,
        TokenHash          VARBINARY(32)    NOT NULL CONSTRAINT UQ_AuthSessions_TokenHash UNIQUE,
        CsrfToken          NVARCHAR(64)     NOT NULL,
        SecurityStamp      UNIQUEIDENTIFIER NOT NULL,
        CreatedAtUtc       DATETIME2(3)     NOT NULL CONSTRAINT DF_AuthSessions_CreatedAtUtc DEFAULT SYSUTCDATETIME(),
        LastSeenAtUtc      DATETIME2(3)     NOT NULL CONSTRAINT DF_AuthSessions_LastSeenAtUtc DEFAULT SYSUTCDATETIME(),
        ExpiresAtUtc       DATETIME2(3)     NOT NULL,
        AbsoluteExpiresAtUtc DATETIME2(3)   NOT NULL,
        RevokedAtUtc       DATETIME2(3)     NULL,
        IpAddress          NVARCHAR(64)     NULL,
        UserAgent          NVARCHAR(256)    NULL,
        CONSTRAINT FK_AuthSessions_LoginUsers FOREIGN KEY (LoginGUID) REFERENCES dbo.LoginUsers(LoginGUID)
    );
END
GO

IF OBJECT_ID(N'auth.Devices', N'U') IS NULL
BEGIN
    CREATE TABLE auth.Devices
    (
        DeviceId      UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AuthDevices PRIMARY KEY,
        Name          NVARCHAR(120)    NOT NULL,
        LocationId    INT              NOT NULL,
        ZoneId        INT              NOT NULL,
        DisplayType   NVARCHAR(100)    NOT NULL,
        TokenHash     VARBINARY(32)    NOT NULL CONSTRAINT UQ_AuthDevices_TokenHash UNIQUE,
        Status        NVARCHAR(20)     NOT NULL CONSTRAINT CK_AuthDevices_Status CHECK (Status IN (N'ACTIVE', N'REVOKED')),
        PairedBy      UNIQUEIDENTIFIER NULL,
        PairedAtUtc   DATETIME2(3)     NOT NULL CONSTRAINT DF_AuthDevices_PairedAtUtc DEFAULT SYSUTCDATETIME(),
        LastSeenAtUtc DATETIME2(3)     NULL,
        LastIp        NVARCHAR(64)     NULL,
        CONSTRAINT FK_AuthDevices_LocationZones FOREIGN KEY (LocationId, ZoneId) REFERENCES dbo.LocationZones(LocationId, ZoneId)
    );
END
GO

IF OBJECT_ID(N'auth.DevicePairings', N'U') IS NULL
BEGIN
    CREATE TABLE auth.DevicePairings
    (
        PairingId        UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AuthDevicePairings PRIMARY KEY,
        Code             NVARCHAR(12)     NOT NULL CONSTRAINT UQ_AuthDevicePairings_Code UNIQUE,
        DeviceId         UNIQUEIDENTIFIER NULL,
        RequestedName    NVARCHAR(120)    NULL,
        Status           NVARCHAR(20)     NOT NULL CONSTRAINT CK_AuthDevicePairings_Status CHECK (Status IN (N'PENDING', N'APPROVED', N'CLAIMED', N'EXPIRED', N'REJECTED')),
        LocationId       INT              NULL,
        ZoneId           INT              NULL,
        DisplayType      NVARCHAR(100)    NULL,
        ApprovedBy       UNIQUEIDENTIFIER NULL,
        ApprovedAtUtc    DATETIME2(3)     NULL,
        IssuedTokenPlain NVARCHAR(128)    NULL,
        CreatedAtUtc     DATETIME2(3)     NOT NULL CONSTRAINT DF_AuthDevicePairings_CreatedAtUtc DEFAULT SYSUTCDATETIME(),
        ExpiresAtUtc     DATETIME2(3)     NOT NULL
    );
END
GO

IF OBJECT_ID(N'auth.RevocationEpoch', N'U') IS NULL
BEGIN
    CREATE TABLE auth.RevocationEpoch
    (
        Id           TINYINT      NOT NULL CONSTRAINT PK_AuthRevocationEpoch PRIMARY KEY CONSTRAINT CK_AuthRevocationEpoch_Id CHECK (Id = 1),
        Epoch        BIGINT       NOT NULL CONSTRAINT DF_AuthRevocationEpoch_Epoch DEFAULT 1,
        UpdatedAtUtc DATETIME2(3) NOT NULL CONSTRAINT DF_AuthRevocationEpoch_UpdatedAtUtc DEFAULT SYSUTCDATETIME()
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM auth.RevocationEpoch WHERE Id = 1)
    INSERT INTO auth.RevocationEpoch (Id, Epoch) VALUES (1, 1);
GO

-- Ensure existing seed admin user receives SuperAdmin + ALL scope idempotently.
DECLARE @SeedGuid UNIQUEIDENTIFIER;
DECLARE @SuperRoleId INT;
SELECT @SeedGuid = LoginGUID FROM dbo.LoginUsers WHERE LoginUser = N'SPCE01IBD2';
SELECT @SuperRoleId = RoleId FROM auth.Roles WHERE RoleName = N'SuperAdmin';

IF @SeedGuid IS NOT NULL AND @SuperRoleId IS NOT NULL
BEGIN
    IF NOT EXISTS (SELECT 1 FROM auth.UserRoles WHERE LoginGUID = @SeedGuid AND RoleId = @SuperRoleId)
        INSERT INTO auth.UserRoles (LoginGUID, RoleId) VALUES (@SeedGuid, @SuperRoleId);

    IF NOT EXISTS (SELECT 1 FROM auth.UserScopes WHERE LoginGUID = @SeedGuid AND ScopeType = N'ALL')
        INSERT INTO auth.UserScopes (LoginGUID, ScopeType) VALUES (@SeedGuid, N'ALL');
END
GO
