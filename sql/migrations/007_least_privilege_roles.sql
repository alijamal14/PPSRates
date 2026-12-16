-- 007_least_privilege_roles.sql
-- Splits read and write database permissions while maintaining compatibility for DBRatesLiveApi_User.

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF DATABASE_PRINCIPAL_ID(N'pps_read_role') IS NULL
    CREATE ROLE pps_read_role;
GO

IF DATABASE_PRINCIPAL_ID(N'pps_write_role') IS NULL
    CREATE ROLE pps_write_role;
GO

-- Read role grants
GRANT EXECUTE ON OBJECT::dbo.GetLiveRates TO pps_read_role;
GRANT EXECUTE ON OBJECT::dbo.GetZones TO pps_read_role;
GRANT EXECUTE ON OBJECT::dbo.GetLiveRatesByZoneid TO pps_read_role;
GRANT EXECUTE ON OBJECT::dbo.GetZoneSettingsByZoneid TO pps_read_role;

GRANT SELECT ON OBJECT::dbo.Zones TO pps_read_role;
GRANT SELECT ON OBJECT::dbo.Locations TO pps_read_role;
GRANT SELECT ON OBJECT::dbo.LocationZones TO pps_read_role;
GRANT SELECT ON OBJECT::dbo.LoginUsers TO pps_read_role;
GRANT SELECT ON SCHEMA::auth TO pps_read_role;
GRANT SELECT ON SCHEMA::display TO pps_read_role;
GRANT SELECT ON SCHEMA::audit TO pps_read_role;
GO

-- Write role grants (audit log is append-only)
GRANT EXECUTE ON OBJECT::dbo.UpdateSettingsByZoneid TO pps_write_role;
GRANT EXECUTE ON OBJECT::admin.UpdateZonePricing TO pps_write_role;

GRANT SELECT, INSERT, UPDATE ON OBJECT::dbo.Locations TO pps_write_role;
GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::dbo.LocationZones TO pps_write_role;
GRANT SELECT, INSERT, UPDATE ON OBJECT::dbo.LoginUsers TO pps_write_role;
GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::auth TO pps_write_role;
GRANT SELECT, INSERT, UPDATE ON SCHEMA::display TO pps_write_role;
GRANT INSERT ON OBJECT::audit.ChangeLog TO pps_write_role;
DENY UPDATE, DELETE ON OBJECT::audit.ChangeLog TO pps_write_role;
GO

IF DATABASE_PRINCIPAL_ID(N'DBRatesLiveApi_User') IS NOT NULL
BEGIN
    IF IS_ROLEMEMBER(N'pps_read_role', N'DBRatesLiveApi_User') = 0
        ALTER ROLE pps_read_role ADD MEMBER DBRatesLiveApi_User;

    IF IS_ROLEMEMBER(N'pps_write_role', N'DBRatesLiveApi_User') = 0
        ALTER ROLE pps_write_role ADD MEMBER DBRatesLiveApi_User;
END
GO
