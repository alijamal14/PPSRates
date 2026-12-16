-- 004_display_settings.sql
-- Moves TV display layout & ticker configuration out of R2 CDN (live-config.mk313.com) into SQL Server.

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'display')
    EXEC(N'CREATE SCHEMA display');
GO

IF OBJECT_ID(N'display.Settings', N'U') IS NULL
BEGIN
    CREATE TABLE display.Settings
    (
        SettingId    INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_DisplaySettings PRIMARY KEY,
        ScopeType    NVARCHAR(20)       NOT NULL CONSTRAINT CK_DisplaySettings_ScopeType CHECK (ScopeType IN (N'GLOBAL', N'ZONE', N'LOCATION')),
        ScopeId      INT                NOT NULL CONSTRAINT DF_DisplaySettings_ScopeId DEFAULT 0,
        Revision     NVARCHAR(48)       NOT NULL,
        ConfigJson   NVARCHAR(MAX)      NOT NULL CONSTRAINT CK_DisplaySettings_ConfigJson CHECK (ISJSON(ConfigJson) = 1),
        UpdatedBy    UNIQUEIDENTIFIER   NULL,
        UpdatedAtUtc DATETIME2(3)       NOT NULL CONSTRAINT DF_DisplaySettings_UpdatedAtUtc DEFAULT SYSUTCDATETIME(),
        RowVersion   ROWVERSION         NOT NULL,
        CONSTRAINT UQ_DisplaySettings_Scope UNIQUE (ScopeType, ScopeId)
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM display.Settings WHERE ScopeType = N'GLOBAL' AND ScopeId = 0)
BEGIN
    INSERT INTO display.Settings (ScopeType, ScopeId, Revision, ConfigJson)
    VALUES (
        N'GLOBAL',
        0,
        N'r2-mxngtvp4',
        N'{"displayProfile":"compact24","compactRowsPerPage":5,"compactPageSeconds":9,"compactSpotlightEveryCycles":2,"compactSpotlightSeconds":7,"globeQrSpotlightSeconds":12,"autoHideEmptyTt":false,"showTicker":true,"showSidePanel":true,"showGlobe":false,"sideVisualMode":"graph","graphDefaultSymbol":"EUR","graphRotateEnabled":true,"graphRotateSeconds":7,"graphRotateSymbols":["PKR","AED","EUR","GBP","AUD","SAR","CAD","SGD","THB","MYR"],"graphShowAskLine":false,"globeOptions":{"showBoxes":true,"showRates":true,"showTimes":true,"showMaps":true,"showFlags":true,"showLines":true,"showSunlight":true},"showFeedbackQr":true,"showChanges":true,"showDayRange":false,"decimalPlaces":6,"pctDecimalPlaces":6,"pollIntervalSeconds":7,"weekendSlowPoll":true,"changeFadeSeconds":60,"enableFeedStallShield":true,"stallShieldWeekdaysOnly":false,"enableStallShieldSaturday":true,"enableStallShieldSunday":true,"feedStallSeconds":120,"stallTempRevealSeconds":180,"ppsSupportPhones":"051-2297776, 0304-2225616","columnsByProfile":{"compact24":[{"key":"currency","label":"Currency","visible":true},{"key":"localTime","label":"Local Time","visible":false},{"key":"bid","label":"Bid PKR","visible":true},{"key":"ask","label":"Ask PKR","visible":true},{"key":"tt","label":"TT Rate","visible":true},{"key":"openDay","label":"Open · Day","visible":false},{"key":"dayRange","label":"Day Range","visible":false}],"compact32":[{"key":"currency","label":"Currency","visible":true},{"key":"localTime","label":"Local Time","visible":false},{"key":"bid","label":"Bid PKR","visible":true},{"key":"ask","label":"Ask PKR","visible":true},{"key":"tt","label":"TT Rate","visible":true},{"key":"openDay","label":"Open · Day","visible":false},{"key":"dayRange","label":"Day Range","visible":false}],"standard":[{"key":"currency","label":"Currency","visible":true},{"key":"localTime","label":"Local Time","visible":false},{"key":"bid","label":"Bid PKR","visible":true},{"key":"ask","label":"Ask PKR","visible":true},{"key":"tt","label":"TT Rate","visible":true},{"key":"openDay","label":"Open · Day","visible":false},{"key":"dayRange","label":"Day Range","visible":false}]},"autoRefreshOnRelease":true,"showVersionBadge":true,"announcementRotateSeconds":9,"tickerFooterText":"Pakistan Currency Exchange · Open Market Rates · UAN 111-242-242","symbolOrder":[],"announcements":[{"id":"live-tt-disclaimer","icon":"shield","kicker":"Important Customer Notice","title":"Live & T.T. Rates Notice","body":"Displayed live and T.T. rates are indicative and move with live markets. Kindly confirm your final rate with the branch manager (subject to bank charges and exchange rate fluctuations).","active":true},{"id":"cash-slip-check","icon":"sparkles","kicker":"For Your Peace of Mind","title":"Verify Cash & Computerized Slip","body":"Please check your cash before leaving the counter and always collect your computer-generated slip. If a slip is not provided, please call toll-free 0800-13537.","active":true},{"id":"tt-rate-support","icon":"phone","kicker":"Dedicated Customer Care","title":"T.T. & Exchange Rate Support","body":"For any complaints or assistance regarding T.T. or exchange rates, please call 0304-2227008 or lodge a complaint online at www.pakistancurrency.com.","active":true},{"id":"hours","icon":"clock","kicker":"For our customers","title":"Branch hours","body":"Monday–Saturday, 9:00 AM – 5:00 PM. Closed Sunday.","active":true},{"id":"uan","icon":"phone","kicker":"For our customers","title":"Call us","body":"UAN 111-242-242 · Toll-free 0800-13537","active":true},{"id":"whatsapp","icon":"whatsapp","kicker":"For our customers","title":"WhatsApp rates","body":"Message +92 304 666 8810 for the best rate today.","active":true},{"id":"cnic","icon":"id-card","kicker":"Regulatory notice","title":"Bring your CNIC","body":"An original CNIC is required for every exchange at the counter.","active":true},{"id":"reserve","icon":"calendar","kicker":"For our customers","title":"Reserve your rate","body":"Book online to hold today’s sell rate for 2 hours. Show your reference here.","active":true},{"id":"sbp","icon":"shield","kicker":"Licensed & regulated","title":"Licensed & regulated","body":"Pakistan Currency Exchange is a licensed exchange company.","active":true}],"updatedAt":"2026-12-14T16:06:54.403Z"}'
    );
END
GO
