-- 023_normalize_location_zone.sql
-- Normalizes the 1:N Zone -> Locations relationship:
--   1. Backfills dbo.Locations.ZoneId from dbo.LocationZones and adds FK_Locations_Zones -> dbo.Zones(ZoneID).
--   2. Drops redundant ZoneId column from auth.Devices (already has LocationId) and replaces FK with FK_AuthDevices_Locations.
--   3. Drops redundant ZoneId column from auth.DevicePairings (already has LocationId) and adds FK_AuthDevicePairings_Locations.
--   4. Drops dbo.LocationZones, auth.UserScopes (scopes are role-derived since 017), and *_bak017 backup tables.
--   5. Updates admin.DeleteZone and admin.DeleteUser accordingly.
-- Idempotent: safe to re-run.

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

-- 1. Backfill dbo.Locations.ZoneId from dbo.LocationZones if still present
IF OBJECT_ID(N'dbo.LocationZones', N'U') IS NOT NULL
BEGIN
    EXEC sp_executesql N'
UPDATE L
SET L.ZoneId = LZ.ZoneId
FROM dbo.Locations AS L
JOIN dbo.LocationZones AS LZ ON LZ.LocationId = L.Id
WHERE L.ZoneId IS NULL OR L.ZoneId <> LZ.ZoneId;';
END;

IF EXISTS (SELECT 1 FROM dbo.Locations WHERE ZoneId IS NULL)
BEGIN
    RAISERROR(N'Cannot normalize dbo.Locations.ZoneId: one or more locations have ZoneId IS NULL.', 16, 1);
END;

-- Enforce NOT NULL on dbo.Locations.ZoneId
IF EXISTS (
    SELECT 1
    FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.Locations')
      AND name = N'ZoneId'
      AND is_nullable = 1
)
BEGIN
    ALTER TABLE dbo.Locations ALTER COLUMN ZoneId INT NOT NULL;
END;

-- Add FK dbo.Locations(ZoneId) -> dbo.Zones(ZoneID)
IF NOT EXISTS (
    SELECT 1
    FROM sys.foreign_keys
    WHERE name = N'FK_Locations_Zones'
      AND parent_object_id = OBJECT_ID(N'dbo.Locations')
)
BEGIN
    ALTER TABLE dbo.Locations
    ADD CONSTRAINT FK_Locations_Zones FOREIGN KEY (ZoneId) REFERENCES dbo.Zones(ZoneID);
END;

-- 2. Remove ZoneId from auth.Devices and bind LocationId directly to dbo.Locations(Id)
IF COL_LENGTH(N'auth.Devices', N'ZoneId') IS NOT NULL
BEGIN
    DECLARE @DropDevSql NVARCHAR(MAX) = N'';

    SELECT @DropDevSql += N'ALTER TABLE auth.Devices DROP CONSTRAINT ' + QUOTENAME(FK.name) + N';' + NCHAR(10)
    FROM sys.foreign_keys AS FK
    WHERE FK.parent_object_id = OBJECT_ID(N'auth.Devices')
      AND EXISTS (
          SELECT 1
          FROM sys.foreign_key_columns AS FKC
          JOIN sys.columns AS C ON C.object_id = FKC.parent_object_id AND C.column_id = FKC.parent_column_id
          WHERE FKC.constraint_object_id = FK.object_id
            AND C.name = N'ZoneId'
      );

    SELECT @DropDevSql += CASE
            WHEN I.is_unique_constraint = 1 THEN N'ALTER TABLE auth.Devices DROP CONSTRAINT ' + QUOTENAME(I.name) + N';'
            ELSE N'DROP INDEX ' + QUOTENAME(I.name) + N' ON auth.Devices;'
        END + NCHAR(10)
    FROM sys.indexes AS I
    WHERE I.object_id = OBJECT_ID(N'auth.Devices')
      AND I.index_id > 0
      AND I.is_primary_key = 0
      AND EXISTS (
          SELECT 1
          FROM sys.index_columns AS IC
          JOIN sys.columns AS C ON C.object_id = IC.object_id AND C.column_id = IC.column_id
          WHERE IC.object_id = I.object_id AND IC.index_id = I.index_id
            AND C.name = N'ZoneId'
      );

    SELECT @DropDevSql += N'ALTER TABLE auth.Devices DROP CONSTRAINT ' + QUOTENAME(DC.name) + N';' + NCHAR(10)
    FROM sys.default_constraints AS DC
    JOIN sys.columns AS C ON C.object_id = DC.parent_object_id AND C.column_id = DC.parent_column_id
    WHERE DC.parent_object_id = OBJECT_ID(N'auth.Devices') AND C.name = N'ZoneId';

    SELECT @DropDevSql += N'ALTER TABLE auth.Devices DROP CONSTRAINT ' + QUOTENAME(CC.name) + N';' + NCHAR(10)
    FROM sys.check_constraints AS CC
    WHERE CC.parent_object_id = OBJECT_ID(N'auth.Devices') AND CC.definition LIKE N'%ZoneId%';

    SET @DropDevSql += N'ALTER TABLE auth.Devices DROP COLUMN ZoneId;';
    EXEC sp_executesql @DropDevSql;
END;

IF NOT EXISTS (
    SELECT 1
    FROM sys.foreign_keys
    WHERE name = N'FK_AuthDevices_Locations'
      AND parent_object_id = OBJECT_ID(N'auth.Devices')
)
BEGIN
    ALTER TABLE auth.Devices
    ADD CONSTRAINT FK_AuthDevices_Locations FOREIGN KEY (LocationId) REFERENCES dbo.Locations(Id);
END;

-- 3. Remove ZoneId from auth.DevicePairings and bind LocationId to dbo.Locations(Id)
IF COL_LENGTH(N'auth.DevicePairings', N'ZoneId') IS NOT NULL
BEGIN
    DECLARE @DropPairSql NVARCHAR(MAX) = N'';

    SELECT @DropPairSql += N'ALTER TABLE auth.DevicePairings DROP CONSTRAINT ' + QUOTENAME(FK.name) + N';' + NCHAR(10)
    FROM sys.foreign_keys AS FK
    WHERE FK.parent_object_id = OBJECT_ID(N'auth.DevicePairings')
      AND EXISTS (
          SELECT 1
          FROM sys.foreign_key_columns AS FKC
          JOIN sys.columns AS C ON C.object_id = FKC.parent_object_id AND C.column_id = FKC.parent_column_id
          WHERE FKC.constraint_object_id = FK.object_id
            AND C.name = N'ZoneId'
      );

    SELECT @DropPairSql += CASE
            WHEN I.is_unique_constraint = 1 THEN N'ALTER TABLE auth.DevicePairings DROP CONSTRAINT ' + QUOTENAME(I.name) + N';'
            ELSE N'DROP INDEX ' + QUOTENAME(I.name) + N' ON auth.DevicePairings;'
        END + NCHAR(10)
    FROM sys.indexes AS I
    WHERE I.object_id = OBJECT_ID(N'auth.DevicePairings')
      AND I.index_id > 0
      AND I.is_primary_key = 0
      AND EXISTS (
          SELECT 1
          FROM sys.index_columns AS IC
          JOIN sys.columns AS C ON C.object_id = IC.object_id AND C.column_id = IC.column_id
          WHERE IC.object_id = I.object_id AND IC.index_id = I.index_id
            AND C.name = N'ZoneId'
      );

    SELECT @DropPairSql += N'ALTER TABLE auth.DevicePairings DROP CONSTRAINT ' + QUOTENAME(DC.name) + N';' + NCHAR(10)
    FROM sys.default_constraints AS DC
    JOIN sys.columns AS C ON C.object_id = DC.parent_object_id AND C.column_id = DC.parent_column_id
    WHERE DC.parent_object_id = OBJECT_ID(N'auth.DevicePairings') AND C.name = N'ZoneId';

    SELECT @DropPairSql += N'ALTER TABLE auth.DevicePairings DROP CONSTRAINT ' + QUOTENAME(CC.name) + N';' + NCHAR(10)
    FROM sys.check_constraints AS CC
    WHERE CC.parent_object_id = OBJECT_ID(N'auth.DevicePairings') AND CC.definition LIKE N'%ZoneId%';

    SET @DropPairSql += N'ALTER TABLE auth.DevicePairings DROP COLUMN ZoneId;';
    EXEC sp_executesql @DropPairSql;
END;

-- Null out any stale LocationId on historical pairings that no longer exist in dbo.Locations
UPDATE P
SET P.LocationId = NULL
FROM auth.DevicePairings AS P
WHERE P.LocationId IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM dbo.Locations AS L WHERE L.Id = P.LocationId);

IF NOT EXISTS (
    SELECT 1
    FROM sys.foreign_keys
    WHERE name = N'FK_AuthDevicePairings_Locations'
      AND parent_object_id = OBJECT_ID(N'auth.DevicePairings')
)
BEGIN
    ALTER TABLE auth.DevicePairings
    ADD CONSTRAINT FK_AuthDevicePairings_Locations FOREIGN KEY (LocationId) REFERENCES dbo.Locations(Id);
END;

-- 4. Drop redundant tables
IF OBJECT_ID(N'dbo.LocationZones', N'U') IS NOT NULL
    DROP TABLE dbo.LocationZones;

IF OBJECT_ID(N'auth.UserScopes', N'U') IS NOT NULL
    DROP TABLE auth.UserScopes;

IF OBJECT_ID(N'auth.UserScopes_bak017', N'U') IS NOT NULL
    DROP TABLE auth.UserScopes_bak017;

IF OBJECT_ID(N'auth.RoleScopes_bak017', N'U') IS NOT NULL
    DROP TABLE auth.RoleScopes_bak017;

COMMIT;
GO

-- 5. Update admin.DeleteZone (no LocationZones, auth.Devices.ZoneId, auth.DevicePairings.ZoneId, or auth.UserScopes)
CREATE OR ALTER PROCEDURE admin.DeleteZone
(
    @ZoneId           INT,
    @ExpectedZoneName NVARCHAR(100) = NULL,
    @ActorLoginGUID   UNIQUEIDENTIFIER = NULL,
    @ActorUsername    NVARCHAR(100) = NULL,
    @IpAddress        NVARCHAR(64) = NULL
)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @OwnTx BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;

    BEGIN TRY
        IF @OwnTx = 1
            BEGIN TRANSACTION;
        ELSE
            SAVE TRANSACTION DeleteZoneSave;

        DECLARE
            @OldName NVARCHAR(100),
            @OldStatus INT;

        SELECT
            @OldName = LTRIM(RTRIM(ISNULL(Z.ZoneName, N''))),
            @OldStatus = ISNULL(Z.Status, 1)
        FROM dbo.Zones AS Z WITH (UPDLOCK, HOLDLOCK)
        WHERE Z.ZoneID = @ZoneId;

        IF @OldName IS NULL
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION DeleteZoneSave;

            SELECT 404 AS StatusCode, N'ZONE_NOT_FOUND' AS Code, N'Zone not found.' AS [Message];
            RETURN;
        END

        IF @ExpectedZoneName IS NOT NULL
           AND LOWER(@OldName) <> LOWER(LTRIM(RTRIM(@ExpectedZoneName)))
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION DeleteZoneSave;

            SELECT 400 AS StatusCode, N'CONFIRMATION_MISMATCH' AS Code, N'Confirmation zone name does not match.' AS [Message];
            RETURN;
        END

        DECLARE
            @LocCount INT = (SELECT COUNT(1) FROM dbo.Locations WITH (HOLDLOCK) WHERE ZoneId = @ZoneId),
            @RoleScopeCount INT = (SELECT COUNT(1) FROM auth.RoleScopes WITH (HOLDLOCK) WHERE ScopeType = 'ZONE' AND ScopeId = @ZoneId);

        IF (@LocCount + @RoleScopeCount) > 0
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION DeleteZoneSave;

            SELECT 409 AS StatusCode, N'ZONE_IN_USE' AS Code,
                   N'Zone cannot be deleted while referenced by branches or role scopes.' AS [Message];
            RETURN;
        END

        DELETE FROM display.Settings WHERE ScopeType = N'ZONE' AND ScopeId = @ZoneId;
        DELETE FROM dbo.Zones WHERE ZoneID = @ZoneId;

        IF @@ROWCOUNT <> 1
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION DeleteZoneSave;

            SELECT 404 AS StatusCode, N'ZONE_NOT_FOUND' AS Code, N'Zone not found.' AS [Message];
            RETURN;
        END

        DECLARE @BeforeJson NVARCHAR(MAX) =
        (
            SELECT @ZoneId AS zoneId, @OldName AS zoneName, @OldStatus AS status
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
        );

        INSERT INTO audit.ChangeLog
        (
            ActorLoginGUID,
            ActorUsername,
            Action,
            EntityType,
            EntityId,
            BeforeJson,
            AfterJson,
            IpAddress
        )
        VALUES
        (
            @ActorLoginGUID,
            @ActorUsername,
            N'ZONE_DELETED',
            N'ZONE',
            CONVERT(NVARCHAR(64), @ZoneId),
            @BeforeJson,
            N'{"deleted":true}',
            @IpAddress
        );

        IF @OwnTx = 1
            COMMIT TRANSACTION;

        SELECT 200 AS StatusCode, N'OK' AS Code, N'Zone deleted.' AS [Message];
    END TRY
    BEGIN CATCH
        IF @OwnTx = 1 AND @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;
        ELSE IF @OwnTx = 0 AND XACT_STATE() = 1
            ROLLBACK TRANSACTION DeleteZoneSave;

        THROW;
    END CATCH
END
GO

-- 6. Update admin.DeleteUser (no auth.UserScopes)
CREATE OR ALTER PROCEDURE admin.DeleteUser
(
    @TargetLoginGUID        UNIQUEIDENTIFIER,
    @ExpectedUsername       NVARCHAR(100),
    @ExpectedProfileVersion BIGINT,
    @ExpectedAccessVersion  BIGINT,
    @ActorLoginGUID         UNIQUEIDENTIFIER,
    @ActorUsername          NVARCHAR(100),
    @IpAddress              NVARCHAR(64) = NULL
)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @TargetLoginGUID = @ActorLoginGUID
    BEGIN
        SELECT 403 AS StatusCode, N'SELF_DELETE_BLOCKED' AS Code, N'You cannot delete your own account.' AS [Message], CAST(NULL AS BIGINT) AS NewEpoch;
        RETURN;
    END

    DECLARE @OwnTx BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;

    BEGIN TRY
        IF @OwnTx = 1
            BEGIN TRANSACTION;
        ELSE
            SAVE TRANSACTION DeleteUserSave;

        DECLARE
            @CurrentUsername NVARCHAR(100),
            @CurrentDisplayName NVARCHAR(200),
            @CurrentLocationsId INT,
            @CurrentStatus INT,
            @CurrentProfileVersion BIGINT,
            @CurrentAccessVersion BIGINT;

        SELECT
            @CurrentUsername = LTRIM(RTRIM(U.LoginUser)),
            @CurrentDisplayName = LTRIM(RTRIM(ISNULL(U.LoginName, U.LoginUser))),
            @CurrentLocationsId = U.LocationsId,
            @CurrentStatus = ISNULL(U.Status, 1),
            @CurrentProfileVersion = U.ProfileVersion,
            @CurrentAccessVersion = U.AccessVersion
        FROM dbo.LoginUsers AS U WITH (UPDLOCK, HOLDLOCK)
        WHERE U.LoginGUID = @TargetLoginGUID;

        IF @CurrentUsername IS NULL
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION DeleteUserSave;
            SELECT 404 AS StatusCode, N'USER_NOT_FOUND' AS Code, N'User not found.' AS [Message], CAST(NULL AS BIGINT) AS NewEpoch;
            RETURN;
        END

        IF @CurrentProfileVersion <> @ExpectedProfileVersion OR @CurrentAccessVersion <> @ExpectedAccessVersion
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION DeleteUserSave;
            SELECT 412 AS StatusCode, N'STALE_ACCOUNT' AS Code, N'Account changed since you loaded it. Reload before deleting.' AS [Message], CAST(NULL AS BIGINT) AS NewEpoch;
            RETURN;
        END

        IF LOWER(@CurrentUsername) <> LOWER(LTRIM(RTRIM(ISNULL(@ExpectedUsername, N''))))
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION DeleteUserSave;
            SELECT 400 AS StatusCode, N'CONFIRMATION_MISMATCH' AS Code, N'Confirmation username does not match this account.' AS [Message], CAST(NULL AS BIGINT) AS NewEpoch;
            RETURN;
        END

        IF @CurrentStatus = 1 AND EXISTS (
            SELECT 1
            FROM auth.UserRoles AS UR WITH (UPDLOCK, HOLDLOCK)
            JOIN auth.Roles AS R ON R.RoleId = UR.RoleId
            WHERE UR.LoginGUID = @TargetLoginGUID
              AND R.RoleName = N'SuperAdmin'
        )
        BEGIN
            IF NOT EXISTS (
                SELECT 1
                FROM dbo.LoginUsers AS U WITH (UPDLOCK, HOLDLOCK)
                JOIN auth.UserRoles AS UR WITH (UPDLOCK, HOLDLOCK) ON U.LoginGUID = UR.LoginGUID
                JOIN auth.Roles AS R ON R.RoleId = UR.RoleId
                WHERE R.RoleName = N'SuperAdmin'
                  AND ISNULL(U.Status, 1) = 1
                  AND U.LoginGUID <> @TargetLoginGUID
            )
            BEGIN
                IF @OwnTx = 1 ROLLBACK TRANSACTION;
                ELSE ROLLBACK TRANSACTION DeleteUserSave;
                SELECT 409 AS StatusCode, N'LAST_SUPERADMIN' AS Code, N'Cannot delete the last active SuperAdmin.' AS [Message], CAST(NULL AS BIGINT) AS NewEpoch;
                RETURN;
            END
        END

        DECLARE @BeforeJson NVARCHAR(MAX);
        SELECT @BeforeJson =
        (
            SELECT
                @CurrentUsername AS username,
                @CurrentDisplayName AS displayName,
                @CurrentLocationsId AS locationsId,
                @CurrentStatus AS status,
                @CurrentProfileVersion AS profileVersion,
                @CurrentAccessVersion AS accessVersion
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
        );

        DELETE FROM auth.Sessions WHERE LoginGUID = @TargetLoginGUID;
        DELETE FROM auth.RoleScopes WHERE LoginGUID = @TargetLoginGUID;
        DELETE FROM auth.UserRoles WHERE LoginGUID = @TargetLoginGUID;
        DELETE FROM dbo.LoginUsers WHERE LoginGUID = @TargetLoginGUID;

        IF @@ROWCOUNT <> 1
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION DeleteUserSave;
            SELECT 404 AS StatusCode, N'USER_NOT_FOUND' AS Code, N'User not found.' AS [Message], CAST(NULL AS BIGINT) AS NewEpoch;
            RETURN;
        END

        DECLARE @NewEpoch BIGINT = 1;
        UPDATE auth.RevocationEpoch
        SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME()
        WHERE Id = 1;

        SELECT @NewEpoch = ISNULL((SELECT Epoch FROM auth.RevocationEpoch WHERE Id = 1), 1);

        INSERT INTO audit.ChangeLog
        (
            ActorLoginGUID,
            ActorUsername,
            Action,
            EntityType,
            EntityId,
            BeforeJson,
            AfterJson,
            IpAddress
        )
        VALUES
        (
            @ActorLoginGUID,
            @ActorUsername,
            N'USER_DELETED',
            N'USER',
            CONVERT(NVARCHAR(64), @TargetLoginGUID),
            @BeforeJson,
            N'{"deleted":true}',
            @IpAddress
        );

        IF @OwnTx = 1
            COMMIT TRANSACTION;

        SELECT 200 AS StatusCode, N'OK' AS Code, N'User deleted.' AS [Message], @NewEpoch AS NewEpoch;
    END TRY
    BEGIN CATCH
        IF @OwnTx = 1 AND @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;
        ELSE IF @OwnTx = 0 AND XACT_STATE() = 1
            ROLLBACK TRANSACTION DeleteUserSave;

        THROW;
    END CATCH
END
GO

IF DATABASE_PRINCIPAL_ID(N'pps_write_role') IS NOT NULL
BEGIN
    GRANT EXECUTE ON OBJECT::admin.DeleteZone TO pps_write_role;
    GRANT EXECUTE ON OBJECT::admin.DeleteUser TO pps_write_role;
END
GO
