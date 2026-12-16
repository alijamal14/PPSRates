-- 006_admin_update_zone_pricing.sql
-- Adds optimistic-concurrency, strictly validated, audited pricing update procedure.

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'admin')
    EXEC(N'CREATE SCHEMA admin');
GO

CREATE OR ALTER PROCEDURE admin.UpdateZonePricing
(
    @ZoneId             INT,
    @ZoneSettings       NVARCHAR(MAX),
    @ExpectedRowVersion VARBINARY(8)     = NULL,
    @ActorLoginGUID     UNIQUEIDENTIFIER = NULL,
    @ActorUsername      NVARCHAR(100)    = NULL,
    @IpAddress          NVARCHAR(64)     = NULL,
    @CorrelationId      NVARCHAR(64)     = NULL
)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF ISNULL(ISJSON(@ZoneSettings), 0) <> 1
    BEGIN
        SELECT 400 AS StatusCode, N'Invalid JSON format.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
        RETURN;
    END

    IF EXISTS
    (
        SELECT 1
        FROM OPENJSON(@ZoneSettings)
        WHERE [key] IN (N'BIDAED', N'ASKAED', N'BIDPKR', N'ASKPKR', N'TTRATE')
          AND [type] <> 2
    )
    BEGIN
        SELECT 400 AS StatusCode, N'Base FX rates must be numeric.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
        RETURN;
    END

    IF NOT EXISTS
    (
        SELECT 1
        FROM OPENJSON(@ZoneSettings)
        WHERE [key] = N'RateSettings' AND [type] = 4
    )
    BEGIN
        SELECT 400 AS StatusCode, N'RateSettings array is missing or invalid.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
        RETURN;
    END

    DECLARE
        @BidAed DECIMAL(38, 12),
        @AskAed DECIMAL(38, 12),
        @BidPkr DECIMAL(38, 12),
        @AskPkr DECIMAL(38, 12),
        @TtRate DECIMAL(38, 12);

    SELECT
        @BidAed = S.BIDAED,
        @AskAed = S.ASKAED,
        @BidPkr = S.BIDPKR,
        @AskPkr = S.ASKPKR,
        @TtRate = S.TTRATE
    FROM OPENJSON(@ZoneSettings)
    WITH
    (
        BIDAED DECIMAL(38, 12) '$.BIDAED',
        ASKAED DECIMAL(38, 12) '$.ASKAED',
        BIDPKR DECIMAL(38, 12) '$.BIDPKR',
        ASKPKR DECIMAL(38, 12) '$.ASKPKR',
        TTRATE DECIMAL(38, 12) '$.TTRATE'
    ) AS S;

    IF @BidAed IS NULL OR @AskAed IS NULL OR @BidPkr IS NULL OR @AskPkr IS NULL OR @TtRate IS NULL
       OR @BidAed <= 0 OR @BidAed > 100
       OR @AskAed <= 0 OR @AskAed > 100
       OR @BidPkr <= 0 OR @BidPkr > 10000
       OR @AskPkr <= 0 OR @AskPkr > 10000
       OR @TtRate <= 0 OR @TtRate > 10000
       OR ROUND(@BidAed, 6) <> @BidAed OR ROUND(@AskAed, 6) <> @AskAed
       OR ROUND(@BidPkr, 6) <> @BidPkr OR ROUND(@AskPkr, 6) <> @AskPkr
       OR ROUND(@TtRate, 6) <> @TtRate
    BEGIN
        SELECT 400 AS StatusCode, N'Base rate values are out of bounds or exceed 6 decimal places.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
        RETURN;
    END

    DECLARE @Rows AS TABLE
    (
        Symbol       NVARCHAR(50)    NOT NULL,
        Commission   DECIMAL(38, 12) NOT NULL,
        BIDMargin    DECIMAL(38, 12) NOT NULL,
        ASKMargin    DECIMAL(38, 12) NOT NULL,
        TTCommission DECIMAL(38, 12) NOT NULL
    );

    INSERT INTO @Rows (Symbol, Commission, BIDMargin, ASKMargin, TTCommission)
    SELECT
        Symbol,
        Commission,
        BIDMargin,
        ASKMargin,
        TTCommission
    FROM OPENJSON(@ZoneSettings, N'$.RateSettings')
    WITH
    (
        Symbol       NVARCHAR(50)    '$.Symbol',
        Commission   DECIMAL(38, 12) '$.Commission',
        BIDMargin    DECIMAL(38, 12) '$.BIDMargin',
        ASKMargin    DECIMAL(38, 12) '$.ASKMargin',
        TTCommission DECIMAL(38, 12) '$.TTCommission'
    );

    IF NOT EXISTS (SELECT 1 FROM @Rows)
    BEGIN
        SELECT 400 AS StatusCode, N'RateSettings must contain at least one currency row.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
        RETURN;
    END

    IF EXISTS (
        SELECT 1
        FROM @Rows
        WHERE LTRIM(RTRIM(ISNULL(Symbol, N''))) = N''
           OR Commission < -20 OR Commission > 20
           OR TTCommission < -20 OR TTCommission > 20
           OR BIDMargin < -500 OR BIDMargin > 500
           OR ASKMargin < -500 OR ASKMargin > 500
           OR ROUND(Commission, 6) <> Commission
           OR ROUND(BIDMargin, 6) <> BIDMargin
           OR ROUND(ASKMargin, 6) <> ASKMargin
           OR ROUND(TTCommission, 6) <> TTCommission
    )
    BEGIN
        SELECT 400 AS StatusCode, N'One or more currency margin or commission values are out of range or exceed 6 decimals.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
        RETURN;
    END

    IF EXISTS (
        SELECT UPPER(LTRIM(RTRIM(Symbol)))
        FROM @Rows
        GROUP BY UPPER(LTRIM(RTRIM(Symbol)))
        HAVING COUNT(*) > 1
    )
    BEGIN
        SELECT 400 AS StatusCode, N'Duplicate currency symbols are not allowed.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
        RETURN;
    END

    DECLARE @RateSettingsJson NVARCHAR(MAX);
    SELECT @RateSettingsJson =
    (
        SELECT JSON_QUERY(JSON_QUERY(@ZoneSettings, N'$.RateSettings')) AS RateSettings
        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
    );

    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @CurrentVersion VARBINARY(8);
        DECLARE @BeforeJson NVARCHAR(MAX);

        SELECT
            @CurrentVersion = Z.RowVersion,
            @BeforeJson =
            (
                SELECT
                    Z.BIDAED,
                    Z.ASKAED,
                    Z.BIDPKR,
                    Z.ASKPKR,
                    Z.TTRATE,
                    JSON_QUERY(CASE WHEN ISJSON(Z.RateSettings) = 1 THEN Z.RateSettings ELSE N'{"RateSettings":[]}' END) AS StoredRateSettings
                FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
            )
        FROM dbo.Zones AS Z WITH (UPDLOCK, HOLDLOCK)
        WHERE Z.ZoneID = @ZoneId;

        IF @CurrentVersion IS NULL
        BEGIN
            ROLLBACK TRANSACTION;
            SELECT 404 AS StatusCode, N'Invalid ZoneId.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
            RETURN;
        END

        IF @ExpectedRowVersion IS NOT NULL AND @ExpectedRowVersion <> @CurrentVersion
        BEGIN
            ROLLBACK TRANSACTION;
            SELECT 412 AS StatusCode, N'Concurrent modification detected; reload latest zone settings before saving.' AS [Message], @CurrentVersion AS NewRowVersion;
            RETURN;
        END

        UPDATE Z
        SET
            Z.BIDAED       = CAST(@BidAed AS DECIMAL(18, 6)),
            Z.ASKAED       = CAST(@AskAed AS DECIMAL(18, 6)),
            Z.BIDPKR       = CAST(@BidPkr AS DECIMAL(18, 6)),
            Z.ASKPKR       = CAST(@AskPkr AS DECIMAL(18, 6)),
            Z.TTRATE       = CAST(@TtRate AS DECIMAL(18, 6)),
            Z.RateSettings = ISNULL(@RateSettingsJson, N'{"RateSettings":[]}'),
            Z.UpdatTime    = GETDATE()
        FROM dbo.Zones AS Z
        WHERE Z.ZoneID = @ZoneId;

        DECLARE @NewVersion VARBINARY(8);
        SELECT @NewVersion = Z.RowVersion FROM dbo.Zones AS Z WHERE Z.ZoneID = @ZoneId;

        INSERT INTO audit.ChangeLog
        (
            ActorLoginGUID,
            ActorUsername,
            Action,
            EntityType,
            EntityId,
            BeforeJson,
            AfterJson,
            IpAddress,
            CorrelationId
        )
        VALUES
        (
            @ActorLoginGUID,
            @ActorUsername,
            N'ZONE_PRICING_UPDATED',
            N'ZONE',
            CAST(@ZoneId AS NVARCHAR(64)),
            @BeforeJson,
            @ZoneSettings,
            @IpAddress,
            @CorrelationId
        );

        COMMIT TRANSACTION;

        SELECT 200 AS StatusCode, N'Settings updated successfully.' AS [Message], @NewVersion AS NewRowVersion;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;

        DECLARE @ErrMsg NVARCHAR(2048) = ERROR_MESSAGE();
        RAISERROR (@ErrMsg, 16, 1);
    END CATCH
END
GO
