-- 001_hotfix_sps.sql
-- Phase 0 Hotfix for DBRatesLiveApi stored procedures:
--   1. dbo.GetLiveRatesByZoneid: fix @DisplayType self-assignment, PKR->USD symbol check, and per-iteration variable reset.
--   2. dbo.GetZoneSettingsByZoneid: fix @ASKAED typo (@BIDAED -> @ASKAED), safe RateSettings fallback, and trimmed symbol join.
--   3. dbo.UpdateSettingsByZoneid: fix validation RAISERROR messages outside CATCH block.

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
        @ttrate        DECIMAL(18, 6) = 0,
        @DisplayType   NVARCHAR(50);

    SELECT
        @divident    = ISNULL(Z.[BIDAED], 0),
        @dividentSel = ISNULL(Z.[ASKAED], 0),
        @pkrDivident = ISNULL(Z.[BIDPKR], 0),
        @ttSelRate   = ISNULL(Z.[ASKPKR], 0),
        @ttDivident  = ISNULL(Z.[TTRATE], 0),
        @JsonSettings = CASE
            WHEN ISJSON(Z.RateSettings) = 1 THEN Z.RateSettings
            ELSE '{"RateSettings":[]}'
        END,
        @DisplayType = Z.DisplayType
    FROM dbo.Zones AS Z WITH (NOLOCK)
    WHERE Z.ZoneID = @ZoneId;

    IF @DisplayType = 'CUSTOMER-DISPLAY'
    BEGIN
        INSERT INTO @LiveRates
        SELECT IIF(SYMBOL = 'PKR', 'USD', SYMBOL) AS SYMBOL,
               ISNULL(BID, 0), ISNULL(ASK, 0), ISNULL(HIGH, 0), ISNULL(LOW, 0), ISNULL([OPEN], 0)
        FROM dbo.v_LiveRates WITH (NOLOCK)
        WHERE SYMBOL IN ('PKR', 'AED', 'EUR', 'GBP', 'SAR', 'AUD', 'CAD', 'SGD', 'MYR', 'THB');
    END
    ELSE IF @DisplayType = 'LOCATION-DISPLAY'
    BEGIN
        INSERT INTO @LiveRates
        SELECT IIF(SYMBOL = 'PKR', 'USD', SYMBOL) AS SYMBOL,
               ISNULL(BID, 0), ISNULL(ASK, 0), ISNULL(HIGH, 0), ISNULL(LOW, 0), ISNULL([OPEN], 0)
        FROM dbo.v_LiveRates WITH (NOLOCK)
        WHERE SYMBOL IN (
            'PKR', 'AED', 'EUR', 'GBP', 'SAR', 'JPY', 'CHF', 'DKK', 'NOK', 'SEK', 'AUD', 'CAD', 'SGD', 'ZAR', 'IEP', 'PHP', 'HKD', 'EGP', 'SYP', 'KES',
            'THB', 'BDT', 'KRW', 'DEM', 'FRF', 'NLG', 'ITL', 'BEF', 'ATS', 'ESP', 'OMR', 'QAR', 'KWD', 'IQD', 'INR', 'IRR', 'CNY', 'MYR', 'NZD'
        );
    END
    ELSE IF @DisplayType = 'INDIVIDUAL-DISPLAY'
    BEGIN
        INSERT INTO @LiveRates
        SELECT IIF(SYMBOL = 'PKR', 'USD', SYMBOL) AS SYMBOL,
               ISNULL(BID, 0), ISNULL(ASK, 0), ISNULL(HIGH, 0), ISNULL(LOW, 0), ISNULL([OPEN], 0)
        FROM dbo.v_LiveRates WITH (NOLOCK)
        WHERE SYMBOL IN (
            'PKR', 'AED', 'EUR', 'GBP', 'SAR', 'JPY', 'CHF', 'DKK', 'NOK', 'SEK', 'AUD', 'CAD', 'SGD', 'ZAR', 'IEP', 'PHP', 'HKD', 'EGP', 'SYP', 'KES',
            'THB', 'BDT', 'KRW', 'DEM', 'FRF', 'NLG', 'ITL', 'BEF', 'ATS', 'ESP', 'OMR', 'QAR', 'KWD', 'IQD', 'INR', 'IRR', 'CNY', 'MYR', 'NZD'
        );
    END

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
        @TTRATE       DECIMAL(18, 6) = 0,
        @DisplayType  NVARCHAR(50);

    SELECT
        @BIDAED      = Z.BIDAED,
        @ASKAED      = Z.ASKAED,
        @BIDPKR      = Z.BIDPKR,
        @ASKPKR      = Z.ASKPKR,
        @TTRATE      = Z.TTRATE,
        @json        = CASE
            WHEN ISJSON(Z.RateSettings) = 1 THEN Z.RateSettings
            ELSE '{"RateSettings":[]}'
        END,
        @DisplayType = Z.DisplayType
    FROM dbo.Zones AS Z WITH (NOLOCK)
    WHERE Z.ZoneID = @ZoneId;

    IF @DisplayType = 'CUSTOMER-DISPLAY'
    BEGIN
        INSERT INTO @SYMBOL
        SELECT IIF(SYMBOL = 'PKR', 'USD', SYMBOL) AS SYMBOL
        FROM dbo.v_LiveRates WITH (NOLOCK)
        WHERE SYMBOL IN ('PKR', 'AED', 'EUR', 'GBP', 'SAR', 'AUD', 'CAD', 'SGD', 'MYR', 'THB');
    END
    ELSE IF @DisplayType = 'LOCATION-DISPLAY'
    BEGIN
        INSERT INTO @SYMBOL
        SELECT IIF(SYMBOL = 'PKR', 'USD', SYMBOL) AS SYMBOL
        FROM dbo.v_LiveRates WITH (NOLOCK)
        WHERE SYMBOL IN (
            'PKR', 'AED', 'EUR', 'GBP', 'SAR', 'JPY', 'CHF', 'DKK', 'NOK', 'SEK', 'AUD', 'CAD', 'SGD', 'ZAR', 'IEP', 'PHP', 'HKD', 'EGP', 'SYP', 'KES',
            'THB', 'BDT', 'KRW', 'DEM', 'FRF', 'NLG', 'ITL', 'BEF', 'ATS', 'ESP', 'OMR', 'QAR', 'KWD', 'IQD', 'INR', 'IRR', 'CNY', 'MYR', 'NZD'
        );
    END
    ELSE IF @DisplayType = 'INDIVIDUAL-DISPLAY'
    BEGIN
        INSERT INTO @SYMBOL
        SELECT IIF(SYMBOL = 'PKR', 'USD', SYMBOL) AS SYMBOL
        FROM dbo.v_LiveRates WITH (NOLOCK)
        WHERE SYMBOL IN (
            'PKR', 'AED', 'EUR', 'GBP', 'SAR', 'JPY', 'CHF', 'DKK', 'NOK', 'SEK', 'AUD', 'CAD', 'SGD', 'ZAR', 'IEP', 'PHP', 'HKD', 'EGP', 'SYP', 'KES',
            'THB', 'BDT', 'KRW', 'DEM', 'FRF', 'NLG', 'ITL', 'BEF', 'ATS', 'ESP', 'OMR', 'QAR', 'KWD', 'IQD', 'INR', 'IRR', 'CNY', 'MYR', 'NZD'
        );
    END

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

CREATE OR ALTER PROCEDURE [dbo].[UpdateSettingsByZoneid]
(
    @ZoneId       INT,
    @ZoneSettings NVARCHAR(MAX)
)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @msg NVARCHAR(2048);

    -- 1. Validate JSON
    IF ISNULL(ISJSON(@ZoneSettings), 0) <> 1
    BEGIN
        RAISERROR ('Invalid JSON format.', 16, 1);
        RETURN -1;
    END

    -- 2. Validate ZoneId
    IF NOT EXISTS (SELECT 1 FROM dbo.Zones WHERE ZoneID = @ZoneId)
    BEGIN
        RAISERROR ('Invalid ZoneId.', 16, 1);
        RETURN -1;
    END

    -- 3. Validate required zone settings
    IF EXISTS
    (
        SELECT 1
        FROM OPENJSON(@ZoneSettings)
        WHERE [key] IN ('BIDAED', 'ASKAED', 'BIDPKR', 'ASKPKR', 'TTRATE')
          AND [type] <> 2
    )
    BEGIN
        RAISERROR ('Invalid zone rate values.', 16, 1);
        RETURN -1;
    END

    IF NOT EXISTS
    (
        SELECT 1
        FROM OPENJSON(@ZoneSettings)
        WHERE [key] = 'RateSettings' AND [type] = 4
    )
    BEGIN
        RAISERROR ('RateSettings array is missing or invalid.', 16, 1);
        RETURN -1;
    END

    DECLARE @RateSettingsJson NVARCHAR(MAX);

    SELECT @RateSettingsJson =
    (
        SELECT JSON_QUERY(JSON_QUERY(@ZoneSettings, '$.RateSettings')) AS RateSettings
        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
    );

    IF ISNULL(ISJSON(@RateSettingsJson), 0) <> 1
    BEGIN
        RAISERROR ('Invalid RateSettings JSON format.', 16, 1);
        RETURN -1;
    END

    BEGIN TRY
        BEGIN TRANSACTION;

        -- 4. Update Zone Settings
        UPDATE Z
        SET
            Z.BIDAED       = ISNULL(S.BIDAED, 0),
            Z.ASKAED       = ISNULL(S.ASKAED, 0),
            Z.BIDPKR       = ISNULL(S.BIDPKR, 0),
            Z.ASKPKR       = ISNULL(S.ASKPKR, 0),
            Z.TTRATE       = ISNULL(S.TTRATE, 0),
            Z.RateSettings = ISNULL(@RateSettingsJson, '{"RateSettings":[]}')
        FROM dbo.Zones AS Z
        CROSS APPLY OPENJSON(@ZoneSettings)
        WITH
        (
            BIDAED DECIMAL(18, 6) '$.BIDAED',
            ASKAED DECIMAL(18, 6) '$.ASKAED',
            BIDPKR DECIMAL(18, 6) '$.BIDPKR',
            ASKPKR DECIMAL(18, 6) '$.ASKPKR',
            TTRATE DECIMAL(18, 6) '$.TTRATE'
        ) AS S
        WHERE Z.ZoneID = @ZoneId;

        COMMIT TRANSACTION;

        SELECT 1 AS Status, 'Settings updated successfully.' AS [Message];
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0
            ROLLBACK TRANSACTION;

        SET @msg = ERROR_MESSAGE();
        RAISERROR (@msg, 16, 1);
        RETURN -1;
    END CATCH
END
GO
