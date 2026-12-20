-- 015_companies.sql
-- Company -> Zones -> Branches -> TVs. The company name moves out of every branch row into one table.
--   1. dbo.Companies is created and seeded with the company name the branches carry today
--      (Pakistan Currency Exchange Pvt Ltd. if none), as Id 1.
--   2. dbo.Zones gets CompanyId (NOT NULL, default 1, FK to dbo.Companies). A branch's company
--      is its zone's company.
--   3. dbo.Locations.Company is dropped. The migration stops first if branches carry more than one
--      company name, or if any SQL module still reads Locations.Company.
--   4. One COMPANY_CREATED audit row.
-- Safe to re-run. Deploy together with the API that no longer writes Locations.Company.

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF COL_LENGTH(N'dbo.Locations', N'Company') IS NOT NULL
BEGIN
    DECLARE @Names INT;
    EXEC sp_executesql
        N'SELECT @n = COUNT(DISTINCT LTRIM(RTRIM(Company))) FROM dbo.Locations WHERE NULLIF(LTRIM(RTRIM(Company)), N'''') IS NOT NULL;',
        N'@n INT OUTPUT', @n = @Names OUTPUT;
    IF @Names > 1
        THROW 51500, N'015: branches carry more than one company name. Make them match before running this migration.', 1;

    IF EXISTS (
        SELECT 1 FROM sys.sql_modules AS M
        WHERE M.definition LIKE N'%Locations%' AND M.definition LIKE N'%.Company%')
        THROW 51501, N'015: a SQL module still reads dbo.Locations.Company. Update it before running this migration.', 1;
END
GO

IF OBJECT_ID(N'dbo.Companies', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Companies
    (
        CompanyId INT NOT NULL CONSTRAINT PK_Companies PRIMARY KEY,
        Name      NVARCHAR(200) NOT NULL CONSTRAINT UQ_Companies_Name UNIQUE,
        Status    INT NOT NULL CONSTRAINT DF_Companies_Status DEFAULT 1,
        CreatedOn DATETIME2(3) NOT NULL CONSTRAINT DF_Companies_CreatedOn DEFAULT SYSUTCDATETIME(),
        UpdatedOn DATETIME2(3) NULL,
        RowVersion ROWVERSION NOT NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM dbo.Companies WHERE CompanyId = 1)
BEGIN
    DECLARE @Name NVARCHAR(200) = NULL;
    IF COL_LENGTH(N'dbo.Locations', N'Company') IS NOT NULL
        EXEC sp_executesql
            N'SELECT TOP (1) @n = LTRIM(RTRIM(Company)) FROM dbo.Locations WHERE NULLIF(LTRIM(RTRIM(Company)), N'''') IS NOT NULL ORDER BY Id;',
            N'@n NVARCHAR(200) OUTPUT', @n = @Name OUTPUT;
    SET @Name = ISNULL(@Name, N'Pakistan Currency Exchange Pvt Ltd.');

    INSERT INTO dbo.Companies (CompanyId, Name) VALUES (1, @Name);

    INSERT INTO audit.ChangeLog (ActorLoginGUID, ActorUsername, Action, EntityType, EntityId, BeforeJson, AfterJson, IpAddress, CorrelationId)
    VALUES (NULL, N'migration:015', N'COMPANY_CREATED', N'COMPANY', N'1', NULL,
            (SELECT 1 AS companyId, @Name AS name FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
            NULL, N'015_companies');
END
GO

IF COL_LENGTH(N'dbo.Zones', N'CompanyId') IS NULL
    ALTER TABLE dbo.Zones ADD CompanyId INT NOT NULL CONSTRAINT DF_Zones_CompanyId DEFAULT 1;
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_Zones_Companies')
    ALTER TABLE dbo.Zones ADD CONSTRAINT FK_Zones_Companies FOREIGN KEY (CompanyId) REFERENCES dbo.Companies(CompanyId);
GO

IF COL_LENGTH(N'dbo.Locations', N'Company') IS NOT NULL
    ALTER TABLE dbo.Locations DROP COLUMN Company;
GO

IF DATABASE_PRINCIPAL_ID(N'pps_read_role') IS NOT NULL
    GRANT SELECT ON OBJECT::dbo.Companies TO pps_read_role;
IF DATABASE_PRINCIPAL_ID(N'pps_write_role') IS NOT NULL
    GRANT SELECT, UPDATE ON OBJECT::dbo.Companies TO pps_write_role;
GO
