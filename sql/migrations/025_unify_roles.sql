-- 025_unify_roles.sql
-- Unifies auth.CustomRoles into auth.Roles by adding IsSystem, Enabled, and Revision columns
-- directly on auth.Roles, repointing auth.RolePermissions FK to auth.Roles(RoleId),
-- and dropping auth.CustomRoles.
-- Idempotent: safe to re-run.

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF COL_LENGTH(N'auth.Roles', N'IsSystem') IS NULL
BEGIN
    ALTER TABLE auth.Roles
        ADD IsSystem BIT NOT NULL CONSTRAINT DF_AuthRoles_IsSystem DEFAULT (0);
END
GO

IF COL_LENGTH(N'auth.Roles', N'Enabled') IS NULL
BEGIN
    ALTER TABLE auth.Roles
        ADD Enabled BIT NOT NULL CONSTRAINT DF_AuthRoles_Enabled DEFAULT (1);
END
GO

IF COL_LENGTH(N'auth.Roles', N'Revision') IS NULL
BEGIN
    ALTER TABLE auth.Roles
        ADD Revision ROWVERSION NOT NULL;
END
GO

IF OBJECT_ID(N'auth.CustomRoles', N'U') IS NOT NULL
BEGIN
    UPDATE R
    SET R.IsSystem = 0,
        R.Enabled = C.Enabled
    FROM auth.Roles AS R
    JOIN auth.CustomRoles AS C ON C.RoleId = R.RoleId;

    UPDATE R
    SET R.IsSystem = 1,
        R.Enabled = 1
    FROM auth.Roles AS R
    WHERE NOT EXISTS (SELECT 1 FROM auth.CustomRoles AS C WHERE C.RoleId = R.RoleId);

    -- Drop any FK on auth.RolePermissions that references auth.CustomRoles
    DECLARE @DropFkSql NVARCHAR(MAX) = N'';
    SELECT @DropFkSql += N'ALTER TABLE auth.RolePermissions DROP CONSTRAINT ' + QUOTENAME(fk.name) + N';' + CHAR(10)
    FROM sys.foreign_keys AS fk
    WHERE fk.parent_object_id = OBJECT_ID(N'auth.RolePermissions')
      AND fk.referenced_object_id = OBJECT_ID(N'auth.CustomRoles');

    IF LEN(@DropFkSql) > 0
        EXEC sp_executesql @DropFkSql;

    IF NOT EXISTS (
        SELECT 1
        FROM sys.foreign_keys
        WHERE parent_object_id = OBJECT_ID(N'auth.RolePermissions')
          AND referenced_object_id = OBJECT_ID(N'auth.Roles')
    )
    BEGIN
        ALTER TABLE auth.RolePermissions
            ADD CONSTRAINT FK_AuthRolePermissions_Roles
            FOREIGN KEY (RoleId) REFERENCES auth.Roles(RoleId);
    END

    DROP TABLE auth.CustomRoles;
END
ELSE
BEGIN
    -- Fresh or already-migrated DB: ensure core built-in system roles are flagged IsSystem = 1
    UPDATE auth.Roles
    SET IsSystem = 1,
        Enabled = 1
    WHERE RoleName IN (N'SuperAdmin', N'Admin', N'Branch')
      AND NOT EXISTS (SELECT 1 FROM auth.RolePermissions AS P WHERE P.RoleId = auth.Roles.RoleId);
END
GO
