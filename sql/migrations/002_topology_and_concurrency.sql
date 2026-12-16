-- 002_topology_and_concurrency.sql
-- Adds optimistic concurrency (Zones.RowVersion), enforces non-null DisplayType uniqueness,
-- and introduces dbo.LocationZones supporting multiple display types per branch location.

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF EXISTS (SELECT 1 FROM dbo.Zones WHERE DisplayType IS NULL OR LTRIM(RTRIM(DisplayType)) = N'')
BEGIN
    UPDATE dbo.Zones
    SET DisplayType = N'CUSTOMER-DISPLAY'
    WHERE DisplayType IS NULL OR LTRIM(RTRIM(DisplayType)) = N'';
END
GO

IF EXISTS (
    SELECT 1
    FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.Zones')
      AND name = N'DisplayType'
      AND is_nullable = 1
)
BEGIN
    ALTER TABLE dbo.Zones ALTER COLUMN DisplayType NVARCHAR(100) NOT NULL;
END
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.key_constraints
    WHERE name = N'UQ_Zones_ZoneID_DisplayType'
      AND parent_object_id = OBJECT_ID(N'dbo.Zones')
)
BEGIN
    ALTER TABLE dbo.Zones
    ADD CONSTRAINT UQ_Zones_ZoneID_DisplayType UNIQUE (ZoneID, DisplayType);
END
GO

IF COL_LENGTH(N'dbo.Zones', N'RowVersion') IS NULL
BEGIN
    ALTER TABLE dbo.Zones ADD RowVersion ROWVERSION NOT NULL;
END
GO

IF OBJECT_ID(N'dbo.LocationZones', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.LocationZones
    (
        LocationId   INT           NOT NULL,
        ZoneId       INT           NOT NULL,
        DisplayType  NVARCHAR(100) NOT NULL,
        CreatedAtUtc DATETIME2(3)  NOT NULL CONSTRAINT DF_LocationZones_CreatedAtUtc DEFAULT SYSUTCDATETIME(),
        CONSTRAINT PK_LocationZones PRIMARY KEY (LocationId, ZoneId),
        CONSTRAINT UQ_LocationZones_Location_DisplayType UNIQUE (LocationId, DisplayType),
        CONSTRAINT FK_LocationZones_Locations FOREIGN KEY (LocationId) REFERENCES dbo.Locations(Id),
        CONSTRAINT FK_LocationZones_Zones FOREIGN KEY (ZoneId, DisplayType) REFERENCES dbo.Zones(ZoneID, DisplayType)
    );
END
GO

INSERT INTO dbo.LocationZones (LocationId, ZoneId, DisplayType)
SELECT
    L.Id,
    L.ZoneId,
    Z.DisplayType
FROM dbo.Locations AS L
JOIN dbo.Zones AS Z
    ON Z.ZoneID = L.ZoneId
WHERE L.ZoneId IS NOT NULL
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.LocationZones AS LZ
      WHERE LZ.LocationId = L.Id
        AND LZ.DisplayType = Z.DisplayType
  );
GO
