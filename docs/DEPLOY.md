# APICenter deployment (Windows Server, no IIS)

Nothing here is run by automation. A human with approval runs each step. Staging and production use separate keys, certs, DBs and gMSAs.

## 1. Prerequisites
- ASP.NET Core Runtime 10 on every server (no IIS, no Hosting Bundle); PowerShell as Administrator.
- gMSAs: `apic_gw$` (Gateway), `apic_api$` (Api), plus the `apicenter_migrator` account for the DBA. Install and test each on its host (`Install-ADServiceAccount`, `Test-ADServiceAccount`).
- TLS cert in `LocalMachine\My` (non-exportable). Grant the gMSA read on the private key. Note its subject.
- SQL Server reachable with Windows auth. MySQL users per DB (`deploy/sql/mysql-grants.template.sql`).
- Artifact from the `release-artifacts` workflow (manual run, reviewer approval). Verify `SHA256.txt`.
- Folders: `D:\APICenter\{gateway,api1,api2}\<build>`, logs `D:\Logs\APICenter\{service}\`.

## 2. Environment variables (names only; set per service, never in files)
Api: `ASPNETCORE_ENVIRONMENT`, `ConnectionStrings__Identity`, `ConnectionStrings__{ModuleKey}` (one per module; add `Minimum Pool Size=2` (2-5) and `Connection Lifetime=600` (seconds, below the MySQL `wait_timeout`) as in `.env.example`), `Modules__{ModuleKey}__ServerVersion`, `APICENTER_PII_KEY`, `APICENTER_EMAIL_HASH_KEY`, `APICENTER_VERSION_KEY` (row-version HMAC, required outside Development/Testing), `APICENTER_SIGNING_CERT`, `APICENTER_SIGNING_CERT_PASSWORD`, `APICENTER_ENCRYPTION_CERT`, `APICENTER_ENCRYPTION_CERT_PASSWORD`, `Smtp__Host`, `Smtp__Port`, `Smtp__User`, `Smtp__Password`, `Smtp__From`, `Auth__CompanyIdPattern`, `Auth__ResetLinkTemplate`, `Auth__AdminApprovalTtlHours` (optional, default 72: pending two-admin requests expire after it), `ForwardedHeaders__KnownProxies` (required outside Development), `MgmtPort`, `Logging__Directory`. Rotation only: `APICENTER_PII_KEY_PREVIOUS`, `*_NEXT`.

Gateway: `ASPNETCORE_ENVIRONMENT`, `ReverseProxy__Clusters__api__Destinations__{n}__Address`, `ReverseProxy__Clusters__api__Destinations__{n}__Health`, `Kestrel__Certificates__Default__Subject`, `Logging__Directory`.

Also copy each project's `appsettings.Production.template.json` to `appsettings.Production.json` beside the binaries and fill the placeholders (cert subject, KnownProxies, log directory). `.env.example` lists every name; values come from the secret store.

## 3. Database (before any new Api build starts)
1. Back up `APICenter_Identity`.
2. First install only: create the DB (first block of `sql\identity-logins.sql`, or the DBA creates it).
3. Run the bundle as the migrator account (Windows auth):
   `efbundle.exe --connection "Server=<HOST>;Database=APICenter_Identity;Integrated Security=true;Encrypt=true;TrustServerCertificate=false"`
4. Then create the logins and grants (they need the tables):
   `sqlcmd -S <SERVER> -E -b -i sql\identity-logins.sql -v AppAccount="<DOMAIN>\apic_api$" MigratorAccount="<DOMAIN>\<migrator>"`

Migrations follow expand/contract, so the old build keeps working on the new schema.

## 4. Publish (CI does this; manual equivalent)
```
dotnet publish src/APICenter.Gateway -c Release -r win-x64 --no-self-contained -o out/gateway
dotnet publish src/APICenter.Api     -c Release -r win-x64 --no-self-contained -o out/api
```

## 5. Create the services
Per Api instance (separate hosts, or separate ports with distinct `Kestrel__Endpoints__*` and `MgmtPort` on one host):
```
sc.exe create APICenterApi1 binPath= "D:\APICenter\api1\<build>\APICenter.Api.exe" obj= "<DOMAIN>\apic_api$" start= delayed-auto DisplayName= "APICenter Api 1"
sc.exe create APICenterGateway binPath= "D:\APICenter\gateway\<build>\APICenter.Gateway.exe" obj= "<DOMAIN>\apic_gw$" start= delayed-auto DisplayName= "APICenter Gateway"
sc.exe failure APICenterApi1 reset= 86400 actions= restart/5000/restart/5000//0
```
A gMSA has no password: omit `password=`. Grant the gMSA "Log on as a service", Modify on its log folder, Read on its install folder. Shutdown timeout is 30 s (graceful stop). Set environment variables per service under `HKLM\SYSTEM\CurrentControlSet\Services\<name>\Environment` (REG_MULTI_SZ) or machine scope.

## 6. Firewall
- Gateway: inbound TCP 443 from users. Nothing else public.
- Api: TCP 7443 from Gateway IPs only. TCP 7444 (management, health) from Gateway and monitoring hosts only, internal. Never publish 7444.
- SQL 1433 and MySQL 3306: from Api hosts only.
```
New-NetFirewallRule -DisplayName "APIC mgmt 7444" -Direction Inbound -Protocol TCP -LocalPort 7444 -RemoteAddress <GW_IP>,<MON_IP> -Action Allow
```

## 7. Rolling swap (2+ Api instances behind YARP)
One instance at a time:
1. `sc.exe stop APICenterApi1`. The gateway health check on :7444 drains it and the other instance serves.
2. Put the new build in a new folder `<build>`, copy `appsettings.Production.json`, then `sc.exe config APICenterApi1 binPath= "...\<build>\APICenter.Api.exe"`.
3. `sc.exe start APICenterApi1`, run the smoke checks (section 8). Only then do the next instance.
4. Gateway last (brief outage; one VM in v1).

Keep the previous two build folders.

## 8. Smoke checks
- `curl https://<api-host>:7444/health/ready` returns 200 (identity DB only). `/health/live` returns 200.
- `https://<api-host>:7443/health/ready` returns 404 (health is served on the management port only).
- Through the gateway, an unauthenticated `/api/v1/...` call returns 401. OpenAPI and Swagger return 404 in production.
- `D:\Logs\APICenter\<service>\` has no Critical entry. A Critical "MgmtPort not bound" stops the host with exit code 1.

## 9. Bootstrap the first two admins (two-admin approval rule)
Run on the server, in the Api service's environment, console only. Tokens are never logged.
```
APICenter.Api.exe --seed-admin <companyId1> --email <email1> --name "<name1>"
APICenter.Api.exe --seed-admin <companyId2> --email <email2> --name "<name2>"
```
Each prints a one-time set-password token. Hand it privately to that person, who confirms it at `POST /api/v1/auth/password-reset/confirm` and sets a 12+ character password. Seed both before anything else: the CLI creates admins directly, while later SystemAdmin creation and approver rights return 202 and need a different admin to approve at `/admin/pending-actions` (self-approval is refused). Optional: `--seed-client <clientId> --scopes apicenter:admin` (secret shown once; store it in the secret manager).

## 10. Rollback
- Code: `sc.exe stop`, `sc.exe config ... binPath=` back to the previous build folder, `start`, smoke check. One instance at a time.
- Schema: prefer leaving it (expand/contract keeps the previous build compatible). If a revert is required, the DBA runs the bundle to the earlier migration: `efbundle.exe --connection "<same>" <PreviousMigrationName>` (`0` reverts all). `Initial`, `AdminApprovals`, `UserScopeGrants` and `AdminApprovalPayload` are reversible, but Down drops the data in the removed columns and tables, so restore the step 3.1 backup if that data matters. Never edit a migration that has run in production.
- `AdminApprovalPayload` Down closes (status `rejected`) pending `change_email` and `disable_admin` requests, which the previous build cannot apply, and drops the encrypted new-email column.
- `20261214053854_UserScopeGrants` Down: roll back code and DB together, never the DB alone. The build before it has no per-user scope check (decision D4), so after this rollback any user of a client that holds `{system}:read`, `:write` or `:sensitive` gets that scope again: the per-user scope gap is reopened until the newer build is back. Down also deletes the scope-grant and client-scope approval rows (approval evidence). Before running it, export both tables and keep the export with the change record:
  `sqlcmd -S <SERVER> -E -d APICenter_Identity -Q "SELECT * FROM dbo.AdminApprovals" -s "," -W -o AdminApprovals_<date>.csv` and the same for `dbo.UserScopeGrants`. Store the files as restricted (they hold user ids and approval history). Prefer a forward fix over this rollback.
- Do not rotate keys or certs in the same release.
- Record the cause and the build in the change log.
