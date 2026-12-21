-- 024_drop_role_scopes.sql
-- Drops auth.RoleScopes (custom role grants are always system-wide ALL since migration 017,
-- and every (LoginGUID, RoleId) pair already lives in auth.UserRoles).
-- Updates admin.DeleteZone and admin.DeleteUser to remove auth.RoleScopes references.
-- Idempotent: safe to re-run.

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'auth.RoleScopes', N'U') IS NOT NULL
    DROP TABLE auth.RoleScopes;
GO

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

        IF EXISTS (SELECT 1 FROM dbo.Locations WITH (HOLDLOCK) WHERE ZoneId = @ZoneId)
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION DeleteZoneSave;

            SELECT 409 AS StatusCode, N'ZONE_IN_USE' AS Code,
                   N'Zone cannot be deleted while referenced by branches.' AS [Message];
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
