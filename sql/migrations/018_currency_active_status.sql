-- 018_currency_active_status.sql
-- Adds per-zone currency IsActive flag (default 1 / active) to RateSettings JSON:
--   1. dbo.GetZoneSettingsByZoneid returns IsActive per currency row.
--   2. admin.UpdateZonePricing persists IsActive per currency row (defaults to 1 if omitted).
--   3. dbo.GetLiveRatesByZoneid excludes currencies marked IsActive = 0 for that zone.
-- Safe to re-run.

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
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
        @isActive      BIT = 1,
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

        SET @commission = 0;
        SET @bidmargin = 0;
        SET @askmargin = 0;
        SET @ttcommission = 0;
        SET @isActive = 1;
        SET @bidaed = 0;
        SET @askaed = 0;
        SET @bidpkr = 0;
        SET @askpkr = 0;
        SET @ttrate = 0;

        SELECT
            @commission   = ISNULL([Commission], 0),
            @bidmargin    = ISNULL([BIDMargin], 0),
            @askmargin    = ISNULL([ASKMargin], 0),
            @ttcommission = ISNULL([TTCommission], 0),
            @isActive     = ISNULL([IsActive], 1)
        FROM OPENJSON(@JsonSettings, '$.RateSettings')
        WITH
        (
            [Symbol]       VARCHAR(10)    '$.Symbol',
            [Commission]   DECIMAL(18, 6) '$.Commission',
            [BIDMargin]    DECIMAL(18, 6) '$.BIDMargin',
            [ASKMargin]    DECIMAL(18, 6) '$.ASKMargin',
            [TTCommission] DECIMAL(18, 6) '$.TTCommission',
            [IsActive]     BIT            '$.IsActive'
        )
        WHERE LTRIM(RTRIM([Symbol])) = @symbol;

        IF (@isActive = 0)
        BEGIN
            SET @Counter = @Counter + 1;
            CONTINUE;
        END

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

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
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
        TTCommission DECIMAL(18, 6),
        IsActive     BIT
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
        TTCommission,
        ISNULL(IsActive, CAST(1 AS BIT))
    FROM OPENJSON(@json, '$.RateSettings')
    WITH
    (
        Symbol       VARCHAR(10)    '$.Symbol',
        Commission   DECIMAL(18, 6) '$.Commission',
        BIDMargin    DECIMAL(18, 6) '$.BIDMargin',
        ASKMargin    DECIMAL(18, 6) '$.ASKMargin',
        TTCommission DECIMAL(18, 6) '$.TTCommission',
        IsActive     BIT            '$.IsActive'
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
                        ISNULL(R.Commission, 0)              AS Commission,
                        ISNULL(R.BIDMargin, 0)               AS BIDMargin,
                        ISNULL(R.ASKMargin, 0)               AS ASKMargin,
                        ISNULL(R.TTCommission, 0)            AS TTCommission,
                        ISNULL(R.IsActive, CAST(1 AS BIT))   AS IsActive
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

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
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
        TTCommission DECIMAL(38, 12) NOT NULL,
        IsActive     BIT             NOT NULL
    );

    INSERT INTO @Rows (Symbol, Commission, BIDMargin, ASKMargin, TTCommission, IsActive)
    SELECT
        Symbol,
        Commission,
        BIDMargin,
        ASKMargin,
        TTCommission,
        ISNULL(IsActive, CAST(1 AS BIT))
    FROM OPENJSON(@ZoneSettings, N'$.RateSettings')
    WITH
    (
        Symbol       NVARCHAR(50)    '$.Symbol',
        Commission   DECIMAL(38, 12) '$.Commission',
        BIDMargin    DECIMAL(38, 12) '$.BIDMargin',
        ASKMargin    DECIMAL(38, 12) '$.ASKMargin',
        TTCommission DECIMAL(38, 12) '$.TTCommission',
        IsActive     BIT             '$.IsActive'
    );

    IF NOT EXISTS (SELECT 1 FROM @Rows)
    BEGIN
        SELECT 400 AS StatusCode, N'RateSettings must contain at least one currency row.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
        RETURN;
    END

    IF EXISTS (SELECT 1 FROM @Rows WHERE LTRIM(RTRIM(Symbol)) = N'')
    BEGIN
        SELECT 400 AS StatusCode, N'Every RateSettings row must have a non-empty Symbol.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
        RETURN;
    END

    IF EXISTS
    (
        SELECT 1
        FROM @Rows
        GROUP BY UPPER(LTRIM(RTRIM(Symbol)))
        HAVING COUNT(*) > 1
    )
    BEGIN
        SELECT 400 AS StatusCode, N'Duplicate currency symbols are not allowed.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
        RETURN;
    END

    IF EXISTS
    (
        SELECT 1
        FROM @Rows
        WHERE Commission < -20 OR Commission > 20
           OR TTCommission < -20 OR TTCommission > 20
           OR BIDMargin < -500 OR BIDMargin > 500
           OR ASKMargin < -500 OR ASKMargin > 500
           OR ROUND(Commission, 6) <> Commission
           OR ROUND(BIDMargin, 6) <> BIDMargin
           OR ROUND(ASKMargin, 6) <> ASKMargin
           OR ROUND(TTCommission, 6) <> TTCommission
    )
    BEGIN
        SELECT 400 AS StatusCode, N'One or more currency margins/commissions are out of bounds or exceed 6 decimal places.' AS [Message], CAST(NULL AS VARBINARY(8)) AS NewRowVersion;
        RETURN;
    END

    DECLARE @RateSettingsJson NVARCHAR(MAX) =
    (
        SELECT
            R.Symbol,
            CAST(R.Commission AS DECIMAL(18, 6))   AS Commission,
            CAST(R.BIDMargin AS DECIMAL(18, 6))    AS BIDMargin,
            CAST(R.ASKMargin AS DECIMAL(18, 6))    AS ASKMargin,
            CAST(R.TTCommission AS DECIMAL(18, 6)) AS TTCommission,
            R.IsActive                             AS IsActive
        FROM @Rows AS R
        FOR JSON PATH, ROOT(N'RateSettings')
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
