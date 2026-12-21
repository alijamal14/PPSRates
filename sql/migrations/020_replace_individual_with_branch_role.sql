-- 020_replace_individual_with_branch_role.sql
-- Replaces the built-in Individual system role with Branch.
-- Idempotent: safe to re-run when Branch already exists or Individual is already removed.

SET NOCOUNT ON;
GO

IF NOT EXISTS (SELECT 1 FROM auth.Roles WHERE RoleName = N'Branch')
BEGIN
    INSERT INTO auth.Roles (RoleName, Description)
    VALUES (N'Branch', N'Branch Level User for Display TV');
END
GO

DECLARE @BranchId INT = (SELECT RoleId FROM auth.Roles WHERE RoleName = N'Branch');
DECLARE @IndividualId INT = (SELECT RoleId FROM auth.Roles WHERE RoleName = N'Individual');

IF @IndividualId IS NOT NULL AND @BranchId IS NOT NULL
BEGIN
    INSERT INTO auth.UserRoles (LoginGUID, RoleId)
    SELECT UR.LoginGUID, @BranchId
    FROM auth.UserRoles AS UR
    WHERE UR.RoleId = @IndividualId
      AND NOT EXISTS (
          SELECT 1
          FROM auth.UserRoles AS Existing
          WHERE Existing.LoginGUID = UR.LoginGUID
            AND Existing.RoleId = @BranchId
      );

    DELETE FROM auth.UserRoles
    WHERE RoleId = @IndividualId;

    DELETE FROM auth.Roles
    WHERE RoleId = @IndividualId;
END
GO
