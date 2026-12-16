-- Apply before deploying the device diagnostics API. Existing authorizations are unchanged.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('auth.Devices', 'AppliedRevision') IS NULL
    ALTER TABLE auth.Devices ADD AppliedRevision nvarchar(48) NULL;
IF COL_LENGTH('auth.Devices', 'AppVersion') IS NULL
    ALTER TABLE auth.Devices ADD AppVersion nvarchar(80) NULL;
IF COL_LENGTH('auth.Devices', 'HeartbeatAtUtc') IS NULL
    ALTER TABLE auth.Devices ADD HeartbeatAtUtc datetime2(3) NULL;
COMMIT;
