-- 014_drop_display_type_and_unused_roles.sql
-- PCE -> Zones -> Branches -> TVs. Zones no longer have a display type, and only three roles remain.
--   1. Live rates and zone settings return the full currency list for every zone.
--   2. admin.CreateZone / UpdateZone / DeleteZone no longer take or return DisplayType.
--   3. DisplayType is dropped from dbo.LocationZones, auth.Devices, auth.DevicePairings and dbo.Zones.
--   4. Roles: SuperAdmin, Admin and Individual stay (added if missing); Branch holders become
--      Individual users scoped to their own branch; every other role and its
--      assignments, scopes and permissions are deleted, with one audit row per removed assignment.
-- Safe to re-run. Deploy together with the API that no longer sends @DisplayType.

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

CREATE OR ALTER PROCEDURE [dbo].[GetLiveRatesByZoneid]
    @ZoneId INT
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @LiveRates AS TABLE
    (
        RecordId INT IDENTITY(1, 1) PRIMARY KEY,
        SYMBOL   NVARCHAR(50),
        BID      DECIMAL(18, 6),
        ASK      DECIMAL(18, 6),
        HIGH     DECIMAL(18, 6),
        LOW      DECIMAL(18, 6),
        [OPEN]   DECIMAL(18, 6)
    );

    DECLARE @FinalLiveRates AS TABLE
    (
        SYMBOL      NVARCHAR(50),
        BID         DECIMAL(18, 6),
        ASK         DECIMAL(18, 6),
        HIGH        DECIMAL(18, 6),
        LOW         DECIMAL(18, 6),
        [OPEN]      DECIMAL(18, 6),
        [BID AED]   DECIMAL(18, 6),
        [ASK AED]   DECIMAL(18, 6),
        [BID PKR]   DECIMAL(18, 6),
        [ASK PKR]   DECIMAL(18, 6),
        [TT RATE]   DECIMAL(18, 6),
        [COMMISSION] DECIMAL(18, 6)
    );

    DECLARE
        @TotalRec      INT,
        @Counter       INT = 1,
        @JsonLiveRates NVARCHAR(MAX),
        @divident      DECIMAL(18, 6) = 0,
        @dividentSel   DECIMAL(18, 6) = 0,
        @pkrDivident   DECIMAL(18, 6) = 0,
        @ttSelRate     DECIMAL(18, 6) = 0,
        @ttDivident    DECIMAL(18, 6) = 0,
        @bid           DECIMAL(18, 6) = 0,
        @ask           DECIMAL(18, 6) = 0,
        @symbol        NVARCHAR(50),
        @high          DECIMAL(18, 6) = 0,
        @low           DECIMAL(18, 6) = 0,
        @open          DECIMAL(18, 6) = 0,
        @commission    DECIMAL(18, 6) = 0,
        @bidmargin     DECIMAL(18, 6) = 0,
        @askmargin     DECIMAL(18, 6) = 0,
        @ttcommission  DECIMAL(18, 6) = 0,
        @JsonSettings  NVARCHAR(MAX),
        @bidaed        DECIMAL(18, 6) = 0,
        @askaed        DECIMAL(18, 6) = 0,
        @bidpkr        DECIMAL(18, 6) = 0,
        @askpkr        DECIMAL(18, 6) = 0,
        @ttrate        DECIMAL(18, 6) = 0;

    SELECT
        @divident    = ISNULL(Z.[BIDAED], 0),
        @dividentSel = ISNULL(Z.[ASKAED], 0),
        @pkrDivident = ISNULL(Z.[BIDPKR], 0),
        @ttSelRate   = ISNULL(Z.[ASKPKR], 0),
        @ttDivident  = ISNULL(Z.[TTRATE], 0),
        @JsonSettings = CASE
            WHEN ISJSON(Z.RateSettings) = 1 THEN Z.RateSettings
            ELSE '{"RateSettings":[]}'
        END
    FROM dbo.Zones AS Z WITH (NOLOCK)
    WHERE Z.ZoneID = @ZoneId;

    -- Every zone shows the full currency list (display types were removed in 014).
    INSERT INTO @LiveRates
    SELECT IIF(SYMBOL = 'PKR', 'USD', SYMBOL) AS SYMBOL,
           ISNULL(BID, 0), ISNULL(ASK, 0), ISNULL(HIGH, 0), ISNULL(LOW, 0), ISNULL([OPEN], 0)
    FROM dbo.v_LiveRates WITH (NOLOCK)
    WHERE SYMBOL IN (
        'PKR', 'AED', 'EUR', 'GBP', 'SAR', 'JPY', 'CHF', 'DKK', 'NOK', 'SEK', 'AUD', 'CAD', 'SGD', 'ZAR', 'IEP', 'PHP', 'HKD', 'EGP', 'SYP', 'KES',
        'THB', 'BDT', 'KRW', 'DEM', 'FRF', 'NLG', 'ITL', 'BEF', 'ATS', 'ESP', 'OMR', 'QAR', 'KWD', 'IQD', 'INR', 'IRR', 'CNY', 'MYR', 'NZD'
    );

    SELECT @TotalRec = COUNT(*) FROM @LiveRates;

    WHILE (@Counter <= @TotalRec)
    BEGIN
        SELECT
            @symbol = IIF(ISNULL(SYMBOL, '') = '', '-', LTRIM(RTRIM(SYMBOL))),
            @bid    = BID,
            @ask    = ASK,
            @high   = HIGH,
            @open   = [OPEN],
            @low    = LOW
        FROM @LiveRates
        WHERE RecordId = @Counter;

        -- Reset per-iteration variables so missing rows never inherit previous iteration values.
        SET @commission = 0;
        SET @bidmargin = 0;
        SET @askmargin = 0;
        SET @ttcommission = 0;
        SET @bidaed = 0;
        SET @askaed = 0;
        SET @bidpkr = 0;
        SET @askpkr = 0;
        SET @ttrate = 0;

        SELECT
            @commission   = ISNULL([Commission], 0),
            @bidmargin    = ISNULL([BIDMargin], 0),
            @askmargin    = ISNULL([ASKMargin], 0),
            @ttcommission = ISNULL([TTCommission], 0)
        FROM OPENJSON(@JsonSettings, '$.RateSettings')
        WITH
        (
            [Symbol]       VARCHAR(10)    '$.Symbol',
            [Commission]   DECIMAL(18, 6) '$.Commission',
            [BIDMargin]    DECIMAL(18, 6) '$.BIDMargin',
            [ASKMargin]    DECIMAL(18, 6) '$.ASKMargin',
            [TTCommission] DECIMAL(18, 6) '$.TTCommission'
        )
        WHERE LTRIM(RTRIM([Symbol])) = @symbol;

        SET @commission   = ISNULL(@commission, 0);
        SET @bidmargin    = ISNULL(@bidmargin, 0);
        SET @askmargin    = ISNULL(@askmargin, 0);
        SET @ttcommission = ISNULL(@ttcommission, 0);

        IF (@ask <> 0)
        BEGIN
            IF @symbol IN ('AUD', 'EUR', 'GBP', 'NZD', 'XAU', 'XAG', 'XPD', 'XPT', 'DOE', 'AUN', 'KRU', 'MAL', 'NSO', 'OSO')
            BEGIN
                IF @symbol IN ('XAU', 'XAG', 'XPD', 'XPT', 'DOE', 'AUN', 'KRU', 'MAL', 'NSO', 'OSO')
                BEGIN
                    SET @bidaed = ROUND(((@divident * @bid) - @commission), 6);
                    SET @askaed = ROUND(((@dividentSel * @bid) - @commission), 6);
                    SET @bidpkr = ROUND(((((@divident * @bid)) - @commission) * @pkrDivident) / 2.6666647 + @bidmargin, 6);
                    SET @ttrate = ROUND(((@ttDivident * @bid) - @commission) + @ttcommission, 6);
                    SET @askpkr = ROUND(((((@divident * @bid)) - @commission) * @ttSelRate) / 2.6666647 + @askmargin, 6);
                END
                ELSE
                BEGIN
                    SET @bidaed = ROUND(((@divident * @bid) - @commission), 6);
                    SET @askaed = ROUND(((@dividentSel * @bid) - @commission), 6);
                    SET @bidpkr = ROUND((((@divident * @bid) - @commission) * @pkrDivident) + @bidmargin, 6);
                    SET @ttrate = ROUND(((@ttDivident * @bid) - @commission) + @ttcommission, 6);
                    SET @askpkr = ROUND((((@divident * @bid) - @commission) * @ttSelRate) + @askmargin, 6);
                END
            END
            ELSE
            BEGIN
                IF @symbol IN ('PKR', 'USD')
                BEGIN
                    SET @bidaed = ROUND(((@divident / @ask) - @commission), 6);
                    SET @askaed = ROUND(((@dividentSel / @ask) - @commission), 6);
                    SET @bidpkr = ROUND((((@divident) - @commission) * @pkrDivident) + @bidmargin, 6);
                    SET @ttrate = ROUND((@ttDivident - @commission) + @ttcommission, 6);
                    SET @askpkr = ROUND((((@divident) - @commission) * @ttSelRate) + @askmargin, 6);
                END
                ELSE
                BEGIN
                    SET @bidaed = ROUND(((@divident / @ask) - @commission), 6);
                    SET @askaed = ROUND(((@dividentSel / @ask) - @commission), 6);
                    SET @bidpkr = ROUND((((@divident / @ask) - @commission) * @pkrDivident) + @bidmargin, 6);
                    SET @ttrate = ROUND(((@ttDivident / @ask) - @commission) + @ttcommission, 6);
                    SET @askpkr = ROUND((((@divident / @ask) - @commission) * @ttSelRate) + @askmargin, 6);
                END
            END
        END

        INSERT INTO @FinalLiveRates
        SELECT
            @symbol,
            ISNULL(@bid, 0),
            ISNULL(@ask, 0),
            ISNULL(@high, 0),
            ISNULL(@low, 0),
            ISNULL(@open, 0),
            ISNULL(@bidaed, 0),
            ISNULL(@askaed, 0),
            ISNULL(@bidpkr, 0),
            ISNULL(@askpkr, 0),
            ISNULL(@ttrate, 0),
            ISNULL(@commission, 0);

        SET @Counter = @Counter + 1;
    END

    SELECT @JsonLiveRates =
    (
        SELECT
            SYMBOL,
            BID,
            ASK,
            HIGH,
            LOW,
            [OPEN],
            [BID AED],
            [ASK AED],
            [BID PKR],
            [ASK PKR],
            [TT RATE],
            [COMMISSION]
        FROM @FinalLiveRates
        FOR JSON PATH, INCLUDE_NULL_VALUES
    );

    DELETE FROM @LiveRates;
    DELETE FROM @FinalLiveRates;

    SELECT @JsonLiveRates AS JsonLiveRates;
END
GO

CREATE OR ALTER PROCEDURE [dbo].[GetZoneSettingsByZoneid]
    @ZoneId INT
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @SYMBOL AS TABLE (RecordId INT IDENTITY(1, 1) PRIMARY KEY, SYMBOL NVARCHAR(50));
    DECLARE @RateSettings AS TABLE
    (
        Symbol       NVARCHAR(50),
        Commission   DECIMAL(18, 6),
        BIDMargin    DECIMAL(18, 6),
        ASKMargin    DECIMAL(18, 6),
        TTCommission DECIMAL(18, 6)
    );

    DECLARE
        @ZoneSettings NVARCHAR(MAX),
        @json         NVARCHAR(MAX),
        @BIDAED       DECIMAL(18, 6) = 0,
        @ASKAED       DECIMAL(18, 6) = 0,
        @BIDPKR       DECIMAL(18, 6) = 0,
        @ASKPKR       DECIMAL(18, 6) = 0,
        @TTRATE       DECIMAL(18, 6) = 0;

    SELECT
        @BIDAED      = Z.BIDAED,
        @ASKAED      = Z.ASKAED,
        @BIDPKR      = Z.BIDPKR,
        @ASKPKR      = Z.ASKPKR,
        @TTRATE      = Z.TTRATE,
        @json        = CASE
            WHEN ISJSON(Z.RateSettings) = 1 THEN Z.RateSettings
            ELSE '{"RateSettings":[]}'
        END
    FROM dbo.Zones AS Z WITH (NOLOCK)
    WHERE Z.ZoneID = @ZoneId;

    -- Every zone shows the full currency list (display types were removed in 014).
    INSERT INTO @SYMBOL
    SELECT IIF(SYMBOL = 'PKR', 'USD', SYMBOL) AS SYMBOL
    FROM dbo.v_LiveRates WITH (NOLOCK)
    WHERE SYMBOL IN (
        'PKR', 'AED', 'EUR', 'GBP', 'SAR', 'JPY', 'CHF', 'DKK', 'NOK', 'SEK', 'AUD', 'CAD', 'SGD', 'ZAR', 'IEP', 'PHP', 'HKD', 'EGP', 'SYP', 'KES',
        'THB', 'BDT', 'KRW', 'DEM', 'FRF', 'NLG', 'ITL', 'BEF', 'ATS', 'ESP', 'OMR', 'QAR', 'KWD', 'IQD', 'INR', 'IRR', 'CNY', 'MYR', 'NZD'
    );

    INSERT INTO @RateSettings
    SELECT
        Symbol,
        Commission,
        BIDMargin,
        ASKMargin,
        TTCommission
    FROM OPENJSON(@json, '$.RateSettings')
    WITH
    (
        Symbol       VARCHAR(10)    '$.Symbol',
        Commission   DECIMAL(18, 6) '$.Commission',
        BIDMargin    DECIMAL(18, 6) '$.BIDMargin',
        ASKMargin    DECIMAL(18, 6) '$.ASKMargin',
        TTCommission DECIMAL(18, 6) '$.TTCommission'
    );

    SELECT @ZoneSettings =
    (
        SELECT
            ISNULL(@BIDAED, 3.6725) AS BIDAED,
            ISNULL(@ASKAED, 3.635)  AS ASKAED,
            ISNULL(@BIDPKR, 76.1)   AS BIDPKR,
            ISNULL(@ASKPKR, 76.3)   AS ASKPKR,
            ISNULL(@TTRATE, 286)    AS TTRATE,
            JSON_QUERY
            (
                (
                    SELECT
                        S.SYMBOL AS Symbol,
                        ISNULL(R.Commission, 0)   AS Commission,
                        ISNULL(R.BIDMargin, 0)    AS BIDMargin,
                        ISNULL(R.ASKMargin, 0)    AS ASKMargin,
                        ISNULL(R.TTCommission, 0) AS TTCommission
                    FROM @SYMBOL AS S
                    LEFT JOIN @RateSettings AS R
                        ON LTRIM(RTRIM(S.SYMBOL)) = LTRIM(RTRIM(R.Symbol))
                    FOR JSON PATH, INCLUDE_NULL_VALUES
                )
            ) AS RateSettings
        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES
    );

    SELECT @ZoneSettings AS ZoneSettings;

    DELETE FROM @RateSettings;
    DELETE FROM @SYMBOL;
END
GO

CREATE OR ALTER PROCEDURE admin.CreateZone
(
    @ZoneName         NVARCHAR(100),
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
    DECLARE @CleanStatus INT = CASE WHEN @Status = 0 THEN 0 ELSE 1 END;

    IF LEN(@CleanName) = 0
    BEGIN
        SELECT 400 AS StatusCode, N'ZONE_NAME_REQUIRED' AS Code, N'Zone name is required.' AS [Message],
               CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS INT) AS Status;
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
                   CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS INT) AS Status;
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
                       CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS INT) AS Status;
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
               @NewZoneId AS ZoneId, @CleanName AS ZoneName, @CleanStatus AS Status;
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
    DECLARE @CleanStatus INT = CASE WHEN @Status = 0 THEN 0 ELSE 1 END;

    IF LEN(@CleanName) = 0
    BEGIN
        SELECT 400 AS StatusCode, N'ZONE_NAME_REQUIRED' AS Code, N'Zone name is required.' AS [Message],
               CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS INT) AS Status;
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
            @OldStatus INT;

        SELECT
            @OldName = LTRIM(RTRIM(ISNULL(Z.ZoneName, N''))),
            @OldStatus = ISNULL(Z.Status, 1)
        FROM dbo.Zones AS Z WITH (UPDLOCK, HOLDLOCK)
        WHERE Z.ZoneID = @ZoneId;

        IF @OldName IS NULL
        BEGIN
            IF @OwnTx = 1 ROLLBACK TRANSACTION;
            ELSE ROLLBACK TRANSACTION UpdateZoneSave;

            SELECT 404 AS StatusCode, N'ZONE_NOT_FOUND' AS Code, N'Zone not found.' AS [Message],
                   CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS INT) AS Status;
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
                   CAST(NULL AS INT) AS ZoneId, CAST(NULL AS NVARCHAR(100)) AS ZoneName, CAST(NULL AS INT) AS Status;
            RETURN;
        END

        UPDATE dbo.Zones
        SET ZoneName = @CleanName,
            Status = @CleanStatus,
            UpdatTime = SYSUTCDATETIME()
        WHERE ZoneID = @ZoneId;

        DECLARE @BeforeJson NVARCHAR(MAX) =
        (
            SELECT @ZoneId AS zoneId, @OldName AS zoneName, @OldStatus AS status
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
        );

        DECLARE @AfterJson NVARCHAR(MAX) =
        (
            SELECT @ZoneId AS zoneId, @CleanName AS zoneName, @CleanStatus AS status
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
               @ZoneId AS ZoneId, @CleanName AS ZoneName, @CleanStatus AS Status;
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

IF DATABASE_PRINCIPAL_ID(N'pps_write_role') IS NOT NULL
BEGIN
    GRANT EXECUTE ON OBJECT::admin.CreateZone TO pps_write_role;
    GRANT EXECUTE ON OBJECT::admin.UpdateZone TO pps_write_role;
    GRANT EXECUTE ON OBJECT::admin.DeleteZone TO pps_write_role;
END
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @Corr NVARCHAR(64) = N'014_drop_display_type_and_unused_roles';
DECLARE @Sql NVARCHAR(MAX);

-- 1. Stop if any other procedure, view or function still reads DisplayType.
DECLARE @Readers NVARCHAR(MAX) = (
    SELECT STRING_AGG(QUOTENAME(OBJECT_SCHEMA_NAME(M.object_id)) + N'.' + QUOTENAME(OBJECT_NAME(M.object_id)), N', ')
    FROM sys.sql_modules AS M
    WHERE M.definition LIKE N'%DisplayType%');
IF @Readers IS NOT NULL
BEGIN
    DECLARE @Msg NVARCHAR(2048) = LEFT(N'014: these objects still read DisplayType; update them first: ' + @Readers, 2048);
    THROW 51014, @Msg, 1;
END

-- 2. The branch link points at the zone alone.
IF EXISTS (
    SELECT 1 FROM sys.foreign_key_columns AS FKC
    JOIN sys.columns AS C ON C.object_id = FKC.parent_object_id AND C.column_id = FKC.parent_column_id
    WHERE FKC.parent_object_id = OBJECT_ID(N'dbo.LocationZones') AND C.name = N'DisplayType')
BEGIN
    SELECT @Sql = STRING_AGG(CONVERT(NVARCHAR(MAX), N'ALTER TABLE dbo.LocationZones DROP CONSTRAINT ' + QUOTENAME(FK.name) + N';'), NCHAR(10))
    FROM sys.foreign_keys AS FK
    WHERE FK.parent_object_id = OBJECT_ID(N'dbo.LocationZones')
      AND FK.referenced_object_id = OBJECT_ID(N'dbo.Zones');
    EXEC sys.sp_executesql @Sql;
END

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE parent_object_id = OBJECT_ID(N'dbo.LocationZones') AND referenced_object_id = OBJECT_ID(N'dbo.Zones'))
    ALTER TABLE dbo.LocationZones ADD CONSTRAINT FK_LocationZones_Zones FOREIGN KEY (ZoneId) REFERENCES dbo.Zones(ZoneID);

-- 3. Drop DisplayType and anything built on it: child tables first, dbo.Zones last.
DECLARE @Targets TABLE (Ord INT, TableName SYSNAME);
INSERT INTO @Targets VALUES (1, N'dbo.LocationZones'), (2, N'auth.Devices'), (3, N'auth.DevicePairings'), (4, N'dbo.Zones');

DECLARE @Ord INT = 1, @Table SYSNAME, @Obj INT;
WHILE @Ord <= 4
BEGIN
    SELECT @Table = TableName FROM @Targets WHERE Ord = @Ord;
    SET @Obj = OBJECT_ID(@Table);
    IF COL_LENGTH(@Table, N'DisplayType') IS NOT NULL
    BEGIN
        DECLARE @ColId INT = COLUMNPROPERTY(@Obj, N'DisplayType', 'ColumnId');
        SET @Sql = N'';

        -- Foreign keys from other tables onto keys that include the column.
        SELECT @Sql += N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(FK.parent_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(FK.parent_object_id))
                     + N' DROP CONSTRAINT ' + QUOTENAME(FK.name) + N';' + NCHAR(10)
        FROM sys.foreign_keys AS FK
        WHERE FK.referenced_object_id = @Obj
          AND EXISTS (SELECT 1 FROM sys.foreign_key_columns AS FKC
                      WHERE FKC.constraint_object_id = FK.object_id AND FKC.referenced_column_id = @ColId);

        -- Foreign keys on this table that use the column.
        SELECT @Sql += N'ALTER TABLE ' + @Table + N' DROP CONSTRAINT ' + QUOTENAME(FK.name) + N';' + NCHAR(10)
        FROM sys.foreign_keys AS FK
        WHERE FK.parent_object_id = @Obj
          AND EXISTS (SELECT 1 FROM sys.foreign_key_columns AS FKC
                      WHERE FKC.constraint_object_id = FK.object_id AND FKC.parent_column_id = @ColId);

        -- Unique keys, then plain indexes, that include the column.
        SELECT @Sql += CASE WHEN I.is_unique_constraint = 1 OR I.is_primary_key = 1
                            THEN N'ALTER TABLE ' + @Table + N' DROP CONSTRAINT ' + QUOTENAME(I.name) + N';'
                            ELSE N'DROP INDEX ' + QUOTENAME(I.name) + N' ON ' + @Table + N';' END + NCHAR(10)
        FROM sys.indexes AS I
        WHERE I.object_id = @Obj
          AND EXISTS (SELECT 1 FROM sys.index_columns AS IC
                      WHERE IC.object_id = I.object_id AND IC.index_id = I.index_id AND IC.column_id = @ColId);

        -- Defaults, checks and user statistics on the column.
        SELECT @Sql += N'ALTER TABLE ' + @Table + N' DROP CONSTRAINT ' + QUOTENAME(D.name) + N';' + NCHAR(10)
        FROM sys.default_constraints AS D WHERE D.parent_object_id = @Obj AND D.parent_column_id = @ColId;
        SELECT @Sql += N'ALTER TABLE ' + @Table + N' DROP CONSTRAINT ' + QUOTENAME(K.name) + N';' + NCHAR(10)
        FROM sys.check_constraints AS K
        WHERE K.parent_object_id = @Obj AND (K.parent_column_id = @ColId OR K.definition LIKE N'%DisplayType%');
        SELECT @Sql += N'DROP STATISTICS ' + @Table + N'.' + QUOTENAME(S.name) + N';' + NCHAR(10)
        FROM sys.stats AS S
        WHERE S.object_id = @Obj AND S.user_created = 1
          AND EXISTS (SELECT 1 FROM sys.stats_columns AS SC
                      WHERE SC.object_id = S.object_id AND SC.stats_id = S.stats_id AND SC.column_id = @ColId);

        SET @Sql += N'ALTER TABLE ' + @Table + N' DROP COLUMN DisplayType;';
        EXEC sys.sp_executesql @Sql;
    END
    SET @Ord += 1;
END

-- 4. The three roles that remain.
MERGE auth.Roles AS target
USING (VALUES
    (N'SuperAdmin', N'Developer level full system access across PCE'),
    (N'Admin',      N'Changes rates for all zones'),
    (N'Individual', N'Separate user who sees a single branch display feed')
) AS src(RoleName, Description)
ON target.RoleName = src.RoleName
WHEN NOT MATCHED THEN
    INSERT (RoleName, Description) VALUES (src.RoleName, src.Description);

-- Branch logins become Individual users scoped to their own branch (LoginUsers.LocationsId),
-- so they keep a role when Branch is deleted below. Audited as USER_ROLES_UPDATED.
DECLARE @IndividualId INT = (SELECT RoleId FROM auth.Roles WHERE RoleName = N'Individual');
DECLARE @Moved TABLE (LoginGUID UNIQUEIDENTIFIER PRIMARY KEY, LocationId INT NULL);
INSERT INTO @Moved (LoginGUID, LocationId)
SELECT DISTINCT UR.LoginGUID, L.Id
FROM auth.UserRoles AS UR
JOIN auth.Roles AS R ON R.RoleId = UR.RoleId AND R.RoleName = N'Branch'
JOIN dbo.LoginUsers AS U ON U.LoginGUID = UR.LoginGUID
LEFT JOIN dbo.Locations AS L ON L.Id = U.LocationsId;

INSERT INTO auth.UserRoles (LoginGUID, RoleId)
SELECT M.LoginGUID, @IndividualId FROM @Moved AS M
WHERE NOT EXISTS (SELECT 1 FROM auth.UserRoles AS X WHERE X.LoginGUID = M.LoginGUID AND X.RoleId = @IndividualId);

INSERT INTO auth.UserScopes (LoginGUID, ScopeType, ZoneId, LocationId)
SELECT M.LoginGUID, N'LOCATION', NULL, M.LocationId FROM @Moved AS M
WHERE M.LocationId IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM auth.UserScopes AS X
                  WHERE X.LoginGUID = M.LoginGUID AND X.ScopeType = N'LOCATION' AND X.LocationId = M.LocationId);

UPDATE U SET AccessVersion = U.AccessVersion + 1
FROM dbo.LoginUsers AS U JOIN @Moved AS M ON M.LoginGUID = U.LoginGUID;

INSERT INTO audit.ChangeLog (ActorLoginGUID, ActorUsername, Action, EntityType, EntityId, BeforeJson, AfterJson, IpAddress, CorrelationId)
SELECT NULL, N'migration:014', N'USER_ROLES_UPDATED', N'USER', CONVERT(NVARCHAR(64), M.LoginGUID),
       N'{"role":"Branch"}',
       (SELECT N'Individual' AS role, N'LOCATION' AS scopeType, M.LocationId AS locationId FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
       NULL, @Corr
FROM @Moved AS M;

DECLARE @Removed TABLE (RoleId INT PRIMARY KEY, RoleName NVARCHAR(64));
INSERT INTO @Removed (RoleId, RoleName)
SELECT RoleId, RoleName FROM auth.Roles
WHERE RoleName NOT IN (N'SuperAdmin', N'Admin', N'Individual');

-- One audit row per assignment that goes, naming the user, role and scopes.
INSERT INTO audit.ChangeLog (ActorLoginGUID, ActorUsername, Action, EntityType, EntityId, BeforeJson, AfterJson, IpAddress, CorrelationId)
SELECT NULL, N'migration:014', N'USER_ROLE_REMOVED', N'USER', CONVERT(NVARCHAR(64), UR.LoginGUID),
       (SELECT R.RoleName AS role,
               (SELECT RS.ScopeType AS scopeType, RS.ScopeId AS scopeId
                FROM auth.RoleScopes AS RS WHERE RS.LoginGUID = UR.LoginGUID AND RS.RoleId = UR.RoleId
                FOR JSON PATH) AS scopes
        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
       NULL, NULL, @Corr
FROM auth.UserRoles AS UR
JOIN @Removed AS R ON R.RoleId = UR.RoleId;

IF OBJECT_ID(N'auth.RoleScopes', N'U') IS NOT NULL
    DELETE RS FROM auth.RoleScopes AS RS JOIN @Removed AS R ON R.RoleId = RS.RoleId;
DELETE UR FROM auth.UserRoles AS UR JOIN @Removed AS R ON R.RoleId = UR.RoleId;
IF OBJECT_ID(N'auth.RolePermissions', N'U') IS NOT NULL
    DELETE RP FROM auth.RolePermissions AS RP JOIN @Removed AS R ON R.RoleId = RP.RoleId;
IF OBJECT_ID(N'auth.CustomRoles', N'U') IS NOT NULL
    DELETE CR FROM auth.CustomRoles AS CR JOIN @Removed AS R ON R.RoleId = CR.RoleId;
DELETE RL FROM auth.Roles AS RL JOIN @Removed AS R ON R.RoleId = RL.RoleId;

INSERT INTO audit.ChangeLog (ActorLoginGUID, ActorUsername, Action, EntityType, EntityId, BeforeJson, AfterJson, IpAddress, CorrelationId)
SELECT NULL, N'migration:014', N'ROLE_DELETED', N'ROLE', CONVERT(NVARCHAR(64), R.RoleId),
       (SELECT R.RoleName AS role FOR JSON PATH, WITHOUT_ARRAY_WRAPPER), N'{"deleted":true}', NULL, @Corr
FROM @Removed AS R;

-- Some databases carry an auth.Roles.Status column that no migration created; the remaining roles are active.
IF COL_LENGTH(N'auth.Roles', N'Status') IS NOT NULL
    EXEC sys.sp_executesql N'UPDATE auth.Roles SET Status = 1;';

-- 5. TVs re-fetch their feed, which now carries the full currency list.
UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() WHERE Id = 1;

COMMIT TRANSACTION;
GO
