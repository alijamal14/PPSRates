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

-- Changes made below are captured here and written to audit.ChangeLog at the end.
DECLARE @Repaired TABLE (LocationId INT, OldZoneId INT NULL, NewZoneId INT);
DECLARE @MovedDevices TABLE (DeviceId UNIQUEIDENTIFIER, LocationId INT, OldZoneId INT, OldDisplayType NVARCHAR(100), NewZoneId INT, NewDisplayType NVARCHAR(100));
DECLARE @MovedPairings TABLE (PairingId UNIQUEIDENTIFIER, LocationId INT, OldZoneId INT, OldDisplayType NVARCHAR(100), NewZoneId INT, NewDisplayType NVARCHAR(100));
DECLARE @RemovedLinks TABLE (LocationId INT, ZoneId INT, DisplayType NVARCHAR(100));

-- 1. The primary zone must be one of the branch's links (earliest link when missing or broken).
UPDATE L
SET L.ZoneId = X.ZoneId
OUTPUT deleted.Id, deleted.ZoneId, inserted.ZoneId INTO @Repaired (LocationId, OldZoneId, NewZoneId)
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
UPDATE D
SET D.ZoneId = L.ZoneId,
    D.DisplayType = Z.DisplayType
OUTPUT deleted.DeviceId, deleted.LocationId, deleted.ZoneId, deleted.DisplayType, inserted.ZoneId, inserted.DisplayType
    INTO @MovedDevices (DeviceId, LocationId, OldZoneId, OldDisplayType, NewZoneId, NewDisplayType)
FROM auth.Devices AS D
JOIN dbo.Locations AS L ON L.Id = D.LocationId
JOIN dbo.Zones AS Z ON Z.ZoneID = L.ZoneId
WHERE D.ZoneId <> L.ZoneId;

UPDATE P
SET P.ZoneId = L.ZoneId,
    P.DisplayType = Z.DisplayType
OUTPUT deleted.PairingId, deleted.LocationId, deleted.ZoneId, deleted.DisplayType, inserted.ZoneId, inserted.DisplayType
    INTO @MovedPairings (PairingId, LocationId, OldZoneId, OldDisplayType, NewZoneId, NewDisplayType)
FROM auth.DevicePairings AS P
JOIN dbo.Locations AS L ON L.Id = P.LocationId
JOIN dbo.Zones AS Z ON Z.ZoneID = L.ZoneId
WHERE P.ZoneId IS NOT NULL
  AND P.ZoneId <> L.ZoneId
  AND P.Status IN (N'PENDING', N'APPROVED');

-- 3. Remove the non-primary links (no device references them after step 2).
DELETE LZ
OUTPUT deleted.LocationId, deleted.ZoneId, deleted.DisplayType INTO @RemovedLinks (LocationId, ZoneId, DisplayType)
FROM dbo.LocationZones AS LZ
JOIN dbo.Locations AS L ON L.Id = LZ.LocationId
WHERE LZ.ZoneId <> L.ZoneId;

-- Audit every change above. A re-run changes nothing, so it writes no rows.
INSERT INTO audit.ChangeLog (ActorLoginGUID, ActorUsername, Action, EntityType, EntityId, BeforeJson, AfterJson, IpAddress, CorrelationId)
SELECT NULL, N'migration', N'LOCATION_PRIMARY_REPAIRED', N'LOCATION', CAST(R.LocationId AS NVARCHAR(64)),
       (SELECT R.OldZoneId AS zoneId FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES),
       (SELECT R.NewZoneId AS zoneId FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
       NULL, N'013_one_zone_per_branch'
FROM @Repaired AS R
UNION ALL
SELECT NULL, N'migration', N'DEVICE_ZONE_MOVED', N'DEVICE', CAST(M.DeviceId AS NVARCHAR(64)),
       (SELECT M.LocationId AS locationId, M.OldZoneId AS zoneId, M.OldDisplayType AS displayType FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
       (SELECT M.LocationId AS locationId, M.NewZoneId AS zoneId, M.NewDisplayType AS displayType FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
       NULL, N'013_one_zone_per_branch'
FROM @MovedDevices AS M
UNION ALL
SELECT NULL, N'migration', N'PAIRING_ZONE_MOVED', N'PAIRING', CAST(M.PairingId AS NVARCHAR(64)),
       (SELECT M.LocationId AS locationId, M.OldZoneId AS zoneId, M.OldDisplayType AS displayType FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
       (SELECT M.LocationId AS locationId, M.NewZoneId AS zoneId, M.NewDisplayType AS displayType FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
       NULL, N'013_one_zone_per_branch'
FROM @MovedPairings AS M
UNION ALL
SELECT NULL, N'migration', N'LOCATION_ZONE_REMOVED', N'LOCATION', CAST(X.LocationId AS NVARCHAR(64)),
       (SELECT X.ZoneId AS zoneId, X.DisplayType AS displayType FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
       NULL, NULL, N'013_one_zone_per_branch'
FROM @RemovedLinks AS X;

DECLARE @DevicesMoved INT = (SELECT COUNT(1) FROM @MovedDevices);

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
