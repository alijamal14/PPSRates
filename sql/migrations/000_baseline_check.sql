-- 000_baseline_check.sql
-- Read-only diagnostic check for DBRatesLiveApi Zones and required Stored Procedures.

SET NOCOUNT ON;

SELECT
    Z.ZoneID,
    Z.ZoneName,
    Z.DisplayType,
    Z.Status,
    Z.BIDAED,
    Z.ASKAED,
    Z.BIDPKR,
    Z.ASKPKR,
    Z.TTRATE,
    ISNULL(ISJSON(Z.RateSettings), 0) AS IsValidRateSettingsJson,
    CASE
        WHEN Z.RateSettings IS NULL THEN 'NULL'
        WHEN LTRIM(RTRIM(Z.RateSettings)) = '' THEN 'EMPTY'
        WHEN JSON_QUERY(Z.RateSettings, '$.RateSettings') IS NOT NULL THEN 'NESTED_OBJECT'
        WHEN ISJSON(Z.RateSettings) = 1 AND LEFT(LTRIM(Z.RateSettings), 1) = '[' THEN 'FLAT_ARRAY'
        ELSE 'OTHER'
    END AS RateSettingsShape
FROM dbo.Zones AS Z WITH (NOLOCK)
ORDER BY Z.ZoneID;

SELECT
    O.name AS ProcedureName,
    O.modify_date AS LastModifiedUtc
FROM sys.objects AS O
WHERE O.type = 'P'
  AND O.name IN (
      'GetLiveRates',
      'GetZones',
      'GetLiveRatesByZoneid',
      'GetZoneSettingsByZoneid',
      'UpdateSettingsByZoneid'
  )
ORDER BY O.name;
GO
