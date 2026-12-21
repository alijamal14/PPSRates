-- 019_company_device_pairing.sql
-- Adds company-level AllowDevicePairing policy toggle to dbo.Companies.
--   1. dbo.Companies gets AllowDevicePairing BIT NOT NULL DEFAULT 1 (enabled by default for zero-surprise rollout).
--   2. Safe to re-run. Existing pps_read_role / pps_write_role grants from 015_companies.sql cover dbo.Companies.

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF COL_LENGTH(N'dbo.Companies', N'AllowDevicePairing') IS NULL
BEGIN
    ALTER TABLE dbo.Companies
        ADD AllowDevicePairing BIT NOT NULL
        CONSTRAINT DF_Companies_AllowDevicePairing DEFAULT (1);
END
GO
