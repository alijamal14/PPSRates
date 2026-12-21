-- 022_company_logo.sql
-- Adds company logo storage (URL or base64 image data URI) to dbo.Companies.
--   1. dbo.Companies gets LogoUrl NVARCHAR(MAX) NULL.
--   2. Safe to re-run. Existing pps_read_role / pps_write_role grants from 015_companies.sql cover dbo.Companies.

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF COL_LENGTH(N'dbo.Companies', N'LogoUrl') IS NULL
BEGIN
    ALTER TABLE dbo.Companies
        ADD LogoUrl NVARCHAR(MAX) NULL;
END
GO
