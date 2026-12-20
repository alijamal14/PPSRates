-- 017_scope_from_role.sql
-- Scope is no longer chosen per user: the role decides it.
--   SuperAdmin / Admin  -> ALL (system-wide)
--   Individual          -> LOCATION = the user's own branch (dbo.LoginUsers.LocationsId)
--   Custom role grants  -> ALL
-- Rewrites existing auth.UserScopes and auth.RoleScopes rows to match. Safe to re-run.

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

-- Users with no home branch keep the branch they were scoped to (lowest id if several).
UPDATE U SET LocationsId = S.LocationId
FROM dbo.LoginUsers AS U
CROSS APPLY (SELECT MIN(US.LocationId) AS LocationId FROM auth.UserScopes AS US
             WHERE US.LoginGUID = U.LoginGUID AND US.ScopeType = N'LOCATION') AS S
WHERE U.LocationsId IS NULL AND S.LocationId IS NOT NULL;

DECLARE @Derived TABLE (LoginGUID UNIQUEIDENTIFIER NOT NULL, ScopeType NVARCHAR(20) NOT NULL, LocationId INT NULL);

INSERT INTO @Derived (LoginGUID, ScopeType, LocationId)
SELECT U.LoginGUID,
       CASE WHEN EXISTS (SELECT 1 FROM auth.UserRoles AS UR JOIN auth.Roles AS R ON R.RoleId = UR.RoleId
                         WHERE UR.LoginGUID = U.LoginGUID AND R.RoleName IN (N'SuperAdmin', N'Admin'))
            THEN N'ALL' ELSE N'LOCATION' END,
       U.LocationsId
FROM dbo.LoginUsers AS U
WHERE EXISTS (SELECT 1 FROM auth.UserRoles AS UR JOIN auth.Roles AS R ON R.RoleId = UR.RoleId
              WHERE UR.LoginGUID = U.LoginGUID AND R.RoleName IN (N'SuperAdmin', N'Admin', N'Individual'));

UPDATE @Derived SET LocationId = NULL WHERE ScopeType = N'ALL';

-- An Individual with no branch gets no scope until an admin picks one.
DELETE FROM auth.UserScopes WHERE LoginGUID IN (SELECT LoginGUID FROM @Derived);
INSERT INTO auth.UserScopes (LoginGUID, ScopeType, ZoneId, LocationId)
SELECT LoginGUID, ScopeType, NULL, LocationId FROM @Derived
WHERE ScopeType = N'ALL' OR LocationId IS NOT NULL;

-- Custom role grants become system-wide.
DECLARE @Grants TABLE (LoginGUID UNIQUEIDENTIFIER NOT NULL, RoleId INT NOT NULL);
INSERT INTO @Grants SELECT DISTINCT LoginGUID, RoleId FROM auth.RoleScopes WHERE NOT (ScopeType = 'ALL' AND ScopeId = 0);
DELETE FROM auth.RoleScopes WHERE NOT (ScopeType = 'ALL' AND ScopeId = 0);
INSERT INTO auth.RoleScopes (LoginGUID, RoleId, ScopeType, ScopeId)
SELECT G.LoginGUID, G.RoleId, 'ALL', 0 FROM @Grants AS G
WHERE NOT EXISTS (SELECT 1 FROM auth.RoleScopes AS RS WHERE RS.LoginGUID = G.LoginGUID AND RS.RoleId = G.RoleId);

-- Bump the access epoch so servers reload cached access.
UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() WHERE Id = 1;

COMMIT;
GO
