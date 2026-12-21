-- 021_company_password_policy.sql
-- Consolidates password expiry policy (PasswordMaxAgeDays) into dbo.Companies and drops auth.PasswordPolicy.
--   1. dbo.Companies gets PasswordMaxAgeDays INT NOT NULL DEFAULT 90 CHECK (0..3650).
--   2. Copies existing MaxAgeDays from auth.PasswordPolicy (Id = 1) to dbo.Companies (CompanyId = 1) if present.
--   3. Drops auth.PasswordPolicy so all company settings live in dbo.Companies.
-- Safe to re-run. Existing pps_read_role / pps_write_role grants from 015_companies.sql cover dbo.Companies.

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF COL_LENGTH(N'dbo.Companies', N'PasswordMaxAgeDays') IS NULL
BEGIN
    ALTER TABLE dbo.Companies
        ADD PasswordMaxAgeDays INT NOT NULL
        CONSTRAINT DF_Companies_PasswordMaxAgeDays DEFAULT (90)
        CONSTRAINT CK_Companies_PasswordMaxAgeDays CHECK (PasswordMaxAgeDays BETWEEN 0 AND 3650);
END
GO

IF OBJECT_ID(N'auth.PasswordPolicy', N'U') IS NOT NULL
BEGIN
    DECLARE @ExistingMaxAge INT = NULL;
    EXEC sp_executesql
        N'SELECT @v = MaxAgeDays FROM auth.PasswordPolicy WHERE Id = 1;',
        N'@v INT OUTPUT', @v = @ExistingMaxAge OUTPUT;

    IF @ExistingMaxAge IS NOT NULL
    BEGIN
        UPDATE dbo.Companies
        SET PasswordMaxAgeDays = @ExistingMaxAge,
            UpdatedOn = SYSUTCDATETIME()
        WHERE CompanyId = 1;
    END

    DROP TABLE auth.PasswordPolicy;
END
GO
