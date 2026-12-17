-- 011_admin_zones_crud.sql
-- Adds least-privilege stored procedures in schema admin for full Zones CRUD
-- (admin.CreateZone, admin.UpdateZone, admin.DeleteZone).

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'admin')
    EXEC(N'CREATE SCHEMA admin');
GO

CREATE OR ALTER PROCEDURE admin.CreateZone
(
    @ZoneName         NVARCHAR(100),
    @DisplayType      NVARCHAR(100),
    @Status           INT = 1,
    @CopyFromZoneId   INT = NULL,
    @ActorLoginGUID   UNIQUEIDENTIFIER = NULL,
    @ActorUsername    NVARCHAR(100) = NULL,
    @IpAddress        NVARCHAR(64) = NULL
)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @CleanName NVARCHAR(100) = LTRIM(RTRIM(ISNULL(@ZoneName, N'')));
    DECLARE @CleanDisplayType NVARCHAR(100) = UPPER(LTRIM(RTRIM(ISNULL(@DisplayType, N''))));
    DECLARE @CleanStatus INT = CASE WHEN @Status = 0 THEN 0 ELSE 1 END;

    IF LEN(@CleanName) = 0
    BEGIN
        SELECT 400 AS StatusCode, N'ZONE_NAME_REQUIRED' AS Code, N'Zone name is required.' AS [Message],
               CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS NVARCHAR(100)) AS DisplayType, CAST(NULL AS INT) AS Status;
        RETURN;
    END

    IF @CleanDisplayType NOT IN (N'CUSTOMER-DISPLAY', N'LOCATION-DISPLAY')
    BEGIN
        SELECT 400 AS StatusCode, N'INVALID_DISPLAY_TYPE' AS Code, N'DisplayType must be CUSTOMER-DISPLAY or LOCATION-DISPLAY.' AS [Message],
               CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS NVARCHAR(100)) AS DisplayType, CAST(NULL AS INT) AS Status;
        RETURN;
    END

    DECLARE @OwnTx BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;

    BEGIN TRY
        IF @OwnTx = 1
            BEGIN TRANSACTION;
        ELSE
            SAVE TRANSACTION CreateZoneSave;

        IF EXISTS (
            SELECT 1
            FROM dbo.Zones WITH (UPDLOCK, HOLDLOCK)
            WHERE LOWER(LTRIM(RTRIM(ISNULL(ZoneName, N'')))) = LOWER(@CleanName)
        )
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION CreateZoneSave;

            SELECT 409 AS StatusCode, N'DUPLICATE_ZONE' AS Code, N'A zone with this name already exists.' AS [Message],
                   CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS NVARCHAR(100)) AS DisplayType, CAST(NULL AS INT) AS Status;
            RETURN;
        END

        DECLARE
            @BIDAED DECIMAL(18, 6) = 3.672500,
            @ASKAED DECIMAL(18, 6) = 3.635000,
            @BIDPKR DECIMAL(18, 6) = 76.100000,
            @ASKPKR DECIMAL(18, 6) = 76.300000,
            @TTRATE DECIMAL(18, 6) = 286.000000,
            @RateSettings NVARCHAR(MAX) = N'{"RateSettings":[]}';

        IF @CopyFromZoneId IS NOT NULL
        BEGIN
            DECLARE @TemplateExists BIT = 0;

            SELECT
                @TemplateExists = 1,
                @BIDAED = ISNULL(Z.BIDAED, 3.672500),
                @ASKAED = ISNULL(Z.ASKAED, 3.635000),
                @BIDPKR = ISNULL(Z.BIDPKR, 76.100000),
                @ASKPKR = ISNULL(Z.ASKPKR, 76.300000),
                @TTRATE = ISNULL(Z.TTRATE, 286.000000),
                @RateSettings = CASE
                    WHEN Z.RateSettings IS NULL OR LTRIM(RTRIM(Z.RateSettings)) = N'' THEN N'{"RateSettings":[]}'
                    ELSE Z.RateSettings
                END
            FROM dbo.Zones AS Z WITH (HOLDLOCK)
            WHERE Z.ZoneID = @CopyFromZoneId;

            IF @TemplateExists = 0
            BEGIN
                IF @OwnTx = 1 ROLLBACK TRANSACTION;
                ELSE ROLLBACK TRANSACTION CreateZoneSave;

                SELECT 400 AS StatusCode, N'TEMPLATE_ZONE_NOT_FOUND' AS Code, N'Template zone was not found.' AS [Message],
                       CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS NVARCHAR(100)) AS DisplayType, CAST(NULL AS INT) AS Status;
                RETURN;
            END
        END

        DECLARE @NewZoneId INT;
        SELECT @NewZoneId = ISNULL(MAX(ZoneID), 0) + 1
        FROM dbo.Zones WITH (UPDLOCK, HOLDLOCK);

        INSERT INTO dbo.Zones
        (
            ZoneID,
            ZoneName,
            DisplayType,
            BIDAED,
            ASKAED,
            BIDPKR,
            ASKPKR,
            TTRATE,
            RateSettings,
            UpdatTime,
            Status
        )
        VALUES
        (
            @NewZoneId,
            @CleanName,
            @CleanDisplayType,
            @BIDAED,
            @ASKAED,
            @BIDPKR,
            @ASKPKR,
            @TTRATE,
            @RateSettings,
            SYSUTCDATETIME(),
            @CleanStatus
        );

        DECLARE @AfterJson NVARCHAR(MAX) =
        (
            SELECT
                @NewZoneId AS zoneId,
                @CleanName AS zoneName,
                @CleanDisplayType AS displayType,
                @CleanStatus AS status,
                @CopyFromZoneId AS copyFromZoneId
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
            N'ZONE_CREATED',
            N'ZONE',
            CONVERT(NVARCHAR(64), @NewZoneId),
            NULL,
            @AfterJson,
            @IpAddress
        );

        IF @OwnTx = 1
            COMMIT TRANSACTION;

        SELECT 200 AS StatusCode, N'OK' AS Code, N'Zone created.' AS [Message],
               @NewZoneId AS ZoneId, @CleanName AS ZoneName, @CleanDisplayType AS DisplayType, @CleanStatus AS Status;
    END TRY
    BEGIN CATCH
        IF @OwnTx = 1 AND @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;
        ELSE IF @OwnTx = 0 AND XACT_STATE() = 1
            ROLLBACK TRANSACTION CreateZoneSave;

        THROW;
    END CATCH
END
GO

CREATE OR ALTER PROCEDURE admin.UpdateZone
(
    @ZoneId         INT,
    @ZoneName       NVARCHAR(100),
    @DisplayType    NVARCHAR(100) = NULL,
    @Status         INT = 1,
    @ActorLoginGUID UNIQUEIDENTIFIER = NULL,
    @ActorUsername  NVARCHAR(100) = NULL,
    @IpAddress      NVARCHAR(64) = NULL
)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @CleanName NVARCHAR(100) = LTRIM(RTRIM(ISNULL(@ZoneName, N'')));
    DECLARE @CleanDisplayType NVARCHAR(100) = UPPER(LTRIM(RTRIM(ISNULL(@DisplayType, N''))));
    DECLARE @CleanStatus INT = CASE WHEN @Status = 0 THEN 0 ELSE 1 END;

    IF LEN(@CleanName) = 0
    BEGIN
        SELECT 400 AS StatusCode, N'ZONE_NAME_REQUIRED' AS Code, N'Zone name is required.' AS [Message],
               CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS NVARCHAR(100)) AS DisplayType, CAST(NULL AS INT) AS Status;
        RETURN;
    END

    IF LEN(@CleanDisplayType) > 0 AND @CleanDisplayType NOT IN (N'CUSTOMER-DISPLAY', N'LOCATION-DISPLAY')
    BEGIN
        SELECT 400 AS StatusCode, N'INVALID_DISPLAY_TYPE' AS Code, N'DisplayType must be CUSTOMER-DISPLAY or LOCATION-DISPLAY.' AS [Message],
               CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS NVARCHAR(100)) AS DisplayType, CAST(NULL AS INT) AS Status;
        RETURN;
    END

    DECLARE @OwnTx BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;

    BEGIN TRY
        IF @OwnTx = 1
            BEGIN TRANSACTION;
        ELSE
            SAVE TRANSACTION UpdateZoneSave;

        DECLARE
            @OldName NVARCHAR(100),
            @OldDisplayType NVARCHAR(100),
            @OldStatus INT;

        SELECT
            @OldName = LTRIM(RTRIM(ISNULL(Z.ZoneName, N''))),
            @OldDisplayType = UPPER(LTRIM(RTRIM(Z.DisplayType))),
            @OldStatus = ISNULL(Z.Status, 1)
        FROM dbo.Zones AS Z WITH (UPDLOCK, HOLDLOCK)
        WHERE Z.ZoneID = @ZoneId;

        IF @OldDisplayType IS NULL
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION UpdateZoneSave;

            SELECT 404 AS StatusCode, N'ZONE_NOT_FOUND' AS Code, N'Zone not found.' AS [Message],
                   CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS NVARCHAR(100)) AS DisplayType, CAST(NULL AS INT) AS Status;
            RETURN;
        END

        DECLARE @TargetDisplayType NVARCHAR(100) = CASE WHEN LEN(@CleanDisplayType) > 0 THEN @CleanDisplayType ELSE @OldDisplayType END;

        IF @TargetDisplayType <> @OldDisplayType
           AND (
               EXISTS (SELECT 1 FROM dbo.LocationZones WITH (HOLDLOCK) WHERE ZoneId = @ZoneId)
               OR EXISTS (SELECT 1 FROM dbo.Locations WITH (HOLDLOCK) WHERE ZoneId = @ZoneId)
           )
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION UpdateZoneSave;

            SELECT 409 AS StatusCode, N'ZONE_DISPLAY_TYPE_LOCKED' AS Code,
                   N'Cannot change DisplayType while branches or branch display links reference this zone.' AS [Message],
                   CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS NVARCHAR(100)) AS DisplayType, CAST(NULL AS INT) AS Status;
            RETURN;
        END

        IF EXISTS (
            SELECT 1
            FROM dbo.Zones WITH (UPDLOCK, HOLDLOCK)
            WHERE ZoneID <> @ZoneId
              AND LOWER(LTRIM(RTRIM(ISNULL(ZoneName, N'')))) = LOWER(@CleanName)
        )
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION UpdateZoneSave;

            SELECT 409 AS StatusCode, N'DUPLICATE_ZONE' AS Code, N'Another zone with this name already exists.' AS [Message],
                   CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS NVARCHAR(100)) AS DisplayType, CAST(NULL AS INT) AS Status;
            RETURN;
        END

        UPDATE dbo.Zones
        SET ZoneName = @CleanName,
            DisplayType = @TargetDisplayType,
            Status = @CleanStatus,
            UpdatTime = SYSUTCDATETIME()
        WHERE ZoneID = @ZoneId;

        DECLARE @BeforeJson NVARCHAR(MAX) =
        (
            SELECT @ZoneId AS zoneId, @OldName AS zoneName, @OldDisplayType AS displayType, @OldStatus AS status
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
        );

        DECLARE @AfterJson NVARCHAR(MAX) =
        (
            SELECT @ZoneId AS zoneId, @CleanName AS zoneName, @TargetDisplayType AS displayType, @CleanStatus AS status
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
            N'ZONE_UPDATED',
            N'ZONE',
            CONVERT(NVARCHAR(64), @ZoneId),
            @BeforeJson,
            @AfterJson,
            @IpAddress
        );

        IF @OwnTx = 1
            COMMIT TRANSACTION;

        SELECT 200 AS StatusCode, N'OK' AS Code, N'Zone updated.' AS [Message],
               @ZoneId AS ZoneId, @CleanName AS ZoneName, @TargetDisplayType AS DisplayType, @CleanStatus AS Status;
    END TRY
    BEGIN CATCH
        IF @OwnTx = 1 AND @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;
        ELSE IF @OwnTx = 0 AND XACT_STATE() = 1
            ROLLBACK TRANSACTION UpdateZoneSave;

        THROW;
    END CATCH
END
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
            @OldDisplayType NVARCHAR(100),
            @OldStatus INT;

        SELECT
            @OldName = LTRIM(RTRIM(ISNULL(Z.ZoneName, N''))),
            @OldDisplayType = UPPER(LTRIM(RTRIM(Z.DisplayType))),
            @OldStatus = ISNULL(Z.Status, 1)
        FROM dbo.Zones AS Z WITH (UPDLOCK, HOLDLOCK)
        WHERE Z.ZoneID = @ZoneId;

        IF @OldDisplayType IS NULL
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
            @LinkCount INT = (SELECT COUNT(1) FROM dbo.LocationZones WITH (HOLDLOCK) WHERE ZoneId = @ZoneId),
            @DeviceCount INT = (SELECT COUNT(1) FROM auth.Devices WITH (HOLDLOCK) WHERE ZoneId = @ZoneId),
            @UserScopeCount INT = (SELECT COUNT(1) FROM auth.UserScopes WITH (HOLDLOCK) WHERE ZoneId = @ZoneId),
            @RoleScopeCount INT = (SELECT COUNT(1) FROM auth.RoleScopes WITH (HOLDLOCK) WHERE ScopeType = 'ZONE' AND ScopeId = @ZoneId);

        IF (@LocCount + @LinkCount + @DeviceCount + @UserScopeCount + @RoleScopeCount) > 0
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION DeleteZoneSave;

            SELECT 409 AS StatusCode, N'ZONE_IN_USE' AS Code,
                   N'Zone cannot be deleted while referenced by branches, branch display links, TV devices, or user/role scopes.' AS [Message];
            RETURN;
        END

        DELETE FROM auth.DevicePairings WHERE ZoneId = @ZoneId;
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
            SELECT @ZoneId AS zoneId, @OldName AS zoneName, @OldDisplayType AS displayType, @OldStatus AS status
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

IF DATABASE_PRINCIPAL_ID(N'pps_write_role') IS NOT NULL
BEGIN
    GRANT EXECUTE ON OBJECT::admin.CreateZone TO pps_write_role;
    GRANT EXECUTE ON OBJECT::admin.UpdateZone TO pps_write_role;
    GRANT EXECUTE ON OBJECT::admin.DeleteZone TO pps_write_role;
END
GO
