SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('auth.CustomRoles') IS NULL
BEGIN
 CREATE TABLE auth.CustomRoles(RoleId int PRIMARY KEY REFERENCES auth.Roles(RoleId), Enabled bit NOT NULL, Revision rowversion);
 CREATE TABLE auth.RolePermissions(RoleId int REFERENCES auth.CustomRoles(RoleId), PermissionKey varchar(48), PRIMARY KEY(RoleId, PermissionKey));
 CREATE TABLE auth.RoleScopes(LoginGUID uniqueidentifier, RoleId int REFERENCES auth.CustomRoles(RoleId),
 ScopeType varchar(8), ScopeId int, PRIMARY KEY(LoginGUID,RoleId,ScopeType,ScopeId),
 FOREIGN KEY(LoginGUID,RoleId) REFERENCES auth.UserRoles(LoginGUID,RoleId) ON DELETE CASCADE,
 CHECK ((ScopeType='ALL' AND ScopeId=0) OR (ScopeType IN ('ZONE','LOCATION') AND ScopeId>0)));
END;
IF COL_LENGTH('dbo.LoginUsers','PendingTotp') IS NULL
 ALTER TABLE dbo.LoginUsers ADD PendingTotp nvarchar(512) NULL, PendingUntil datetime2 NULL;
COMMIT;
