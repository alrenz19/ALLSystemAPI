/*
  APICenter_Identity: least-privilege logins (SQL Server). TEMPLATE, placeholders only.
  NOT run by agents. A DBA runs it with sqlcmd after the EF migration bundle (the GRANTs need the tables):
    sqlcmd -S <SERVER> -E -b -i identity-logins.sql ^
      -v AppAccount="<DOMAIN>\<apicenter_app_gmsa>$" MigratorAccount="<DOMAIN>\<apicenter_migrator_account>"
  Windows authentication (gMSA): there is no password in this file or in the connection string.
  The first block (CREATE DATABASE) is optional and runs before the bundle.
*/
:on error exit
USE master;
GO
IF DB_ID(N'APICenter_Identity') IS NULL
    CREATE DATABASE [APICenter_Identity] COLLATE Latin1_General_100_CI_AS;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'$(AppAccount)')
    CREATE LOGIN [$(AppAccount)] FROM WINDOWS WITH DEFAULT_DATABASE = [APICenter_Identity];
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'$(MigratorAccount)')
    CREATE LOGIN [$(MigratorAccount)] FROM WINDOWS WITH DEFAULT_DATABASE = [APICenter_Identity];
GO

USE [APICenter_Identity];
GO
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'apicenter_app')
    CREATE USER [apicenter_app] FOR LOGIN [$(AppAccount)] WITH DEFAULT_SCHEMA = dbo;
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'apicenter_migrator')
    CREATE USER [apicenter_migrator] FOR LOGIN [$(MigratorAccount)] WITH DEFAULT_SCHEMA = dbo;
GO

-- Migrator: DDL for the EF bundle and its history table. Used by the DBA only, never in app config.
ALTER ROLE db_ddladmin    ADD MEMBER [apicenter_migrator];
ALTER ROLE db_datareader  ADD MEMBER [apicenter_migrator];
ALTER ROLE db_datawriter  ADD MEMBER [apicenter_migrator];
GO

-- Application: DML on listed tables only. No db_owner, no DDL, no db_datareader/db_datawriter.
-- Identity core
GRANT SELECT, INSERT, UPDATE         ON dbo.Users                     TO [apicenter_app];  -- no DELETE: users are disabled, never deleted
GRANT SELECT                         ON dbo.Roles                     TO [apicenter_app];  -- seeded by the migration
GRANT SELECT, INSERT, DELETE         ON dbo.UserRoles                 TO [apicenter_app];  -- role change = delete + insert
GRANT SELECT                         ON dbo.UserClaims                TO [apicenter_app];  -- unused, empty
GRANT SELECT                         ON dbo.UserLogins                TO [apicenter_app];
GRANT SELECT                         ON dbo.UserTokens                TO [apicenter_app];
GRANT SELECT                         ON dbo.RoleClaims                TO [apicenter_app];
-- Access model
GRANT SELECT, INSERT, UPDATE         ON dbo.Systems                   TO [apicenter_app];
GRANT SELECT, INSERT, UPDATE         ON dbo.UserSystemLinks           TO [apicenter_app];  -- unlink = IsActive 0
GRANT SELECT, INSERT, UPDATE         ON dbo.ApproverRights            TO [apicenter_app];  -- revoke = IsActive 0
GRANT SELECT, INSERT, UPDATE         ON dbo.UserScopeGrants           TO [apicenter_app];  -- D4 entitlements; revoke = IsActive 0
GRANT SELECT, INSERT, UPDATE         ON dbo.AdminApprovals            TO [apicenter_app];  -- two-admin requests; decided, never deleted
-- OpenIddict (clients, scopes, refresh tokens)
GRANT SELECT, INSERT, UPDATE         ON dbo.OpenIddictApplications    TO [apicenter_app];
GRANT SELECT, INSERT, UPDATE         ON dbo.OpenIddictScopes          TO [apicenter_app];
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.OpenIddictAuthorizations  TO [apicenter_app];  -- hourly prune
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.OpenIddictTokens          TO [apicenter_app];  -- hourly prune
-- Workflow tables
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.PasswordResetTokens       TO [apicenter_app];  -- purge 7 d after expiry
GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.EmailOutbox               TO [apicenter_app];  -- purge sent 7 d, failed 30 d
-- Audit: append-only
GRANT SELECT, INSERT                 ON dbo.AuditLog                  TO [apicenter_app];
DENY  UPDATE, DELETE                 ON dbo.AuditLog                  TO [apicenter_app];
-- Migration history: the app never touches it
DENY  SELECT, INSERT, UPDATE, DELETE ON dbo.__EFMigrationsHistory     TO [apicenter_app];
GO

/* Verify as the DBA (read only):
   SELECT dp.name, p.permission_name, p.state_desc, OBJECT_NAME(p.major_id) AS obj
   FROM sys.database_permissions p JOIN sys.database_principals dp ON dp.principal_id = p.grantee_principal_id
   WHERE dp.name = N'apicenter_app' ORDER BY obj;
   Rollback: REVOKE/DROP USER [apicenter_app]; DROP LOGIN [$(AppAccount)] (the database and data stay).
   AuditLog purge (retention decision Q9) is NOT granted to apicenter_app; it needs its own DBA-owned job login. */
