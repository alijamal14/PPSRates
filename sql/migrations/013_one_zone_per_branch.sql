-- 013_one_zone_per_branch.sql
-- Changes branch-to-zone links from one zone per display type to exactly one zone per branch.
-- A zone can still serve many branches. Runs in one transaction and is safe to re-run.
-- Stops (THROW 50013) if a branch has no zone link at all: link it first, then rerun.

SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRANSACTION;

IF EXISTS (
    SELECT 1
    FROM dbo.Locations AS L
    WHERE NOT EXISTS (SELECT 1 FROM dbo.LocationZones AS LZ WHERE LZ.LocationId = L.Id)
)
    THROW 50013, N'013: a branch has no zone link. Link each branch to one zone, then rerun.', 1;

-- 1. The primary zone must be one of the branch's links (earliest link when missing or broken).
UPDATE L
SET L.ZoneId = X.ZoneId
FROM dbo.Locations AS L
CROSS APPLY (
    SELECT TOP (1) LZ.ZoneId
    FROM dbo.LocationZones AS LZ
    WHERE LZ.LocationId = L.Id
    ORDER BY LZ.CreatedAtUtc, LZ.ZoneId
) AS X
WHERE L.ZoneId IS NULL
   OR NOT EXISTS (SELECT 1 FROM dbo.LocationZones AS LZ WHERE LZ.LocationId = L.Id AND LZ.ZoneId = L.ZoneId);

-- 2. Move TVs and open pairings off non-primary links onto the primary link.
DECLARE @DevicesMoved INT = 0;

UPDATE D
SET D.ZoneId = L.ZoneId,
    D.DisplayType = Z.DisplayType
FROM auth.Devices AS D
JOIN dbo.Locations AS L ON L.Id = D.LocationId
JOIN dbo.Zones AS Z ON Z.ZoneID = L.ZoneId
WHERE D.ZoneId <> L.ZoneId;
SET @DevicesMoved = @@ROWCOUNT;

UPDATE P
SET P.ZoneId = L.ZoneId,
    P.DisplayType = Z.DisplayType
FROM auth.DevicePairings AS P
JOIN dbo.Locations AS L ON L.Id = P.LocationId
JOIN dbo.Zones AS Z ON Z.ZoneID = L.ZoneId
WHERE P.ZoneId IS NOT NULL
  AND P.ZoneId <> L.ZoneId
  AND P.Status IN (N'PENDING', N'APPROVED');

-- 3. Remove the non-primary links (no device references them after step 2).
DELETE LZ
FROM dbo.LocationZones AS LZ
JOIN dbo.Locations AS L ON L.Id = LZ.LocationId
WHERE LZ.ZoneId <> L.ZoneId;

-- 4. One link per branch.
IF EXISTS (
    SELECT 1 FROM sys.key_constraints
    WHERE name = N'UQ_LocationZones_Location_DisplayType'
      AND parent_object_id = OBJECT_ID(N'dbo.LocationZones'))
    ALTER TABLE dbo.LocationZones DROP CONSTRAINT UQ_LocationZones_Location_DisplayType;

IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints
    WHERE name = N'UQ_LocationZones_Location'
      AND parent_object_id = OBJECT_ID(N'dbo.LocationZones'))
    ALTER TABLE dbo.LocationZones ADD CONSTRAINT UQ_LocationZones_Location UNIQUE (LocationId);

-- 5. Devices follow their link when it changes ZoneId, so the device FK cascades updates.
IF EXISTS (
    SELECT 1 FROM sys.foreign_keys
    WHERE name = N'FK_AuthDevices_LocationZones'
      AND update_referential_action = 0)
BEGIN
    ALTER TABLE auth.Devices DROP CONSTRAINT FK_AuthDevices_LocationZones;
    ALTER TABLE auth.Devices ADD CONSTRAINT FK_AuthDevices_LocationZones
        FOREIGN KEY (LocationId, ZoneId) REFERENCES dbo.LocationZones(LocationId, ZoneId)
        ON UPDATE CASCADE;
END

-- 6. Tell connected TVs that their feed changed.
IF @DevicesMoved > 0
    UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() WHERE Id = 1;

COMMIT TRANSACTION;
