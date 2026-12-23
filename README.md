# PPSRates (`LiveExchangeRates`)

ASP.NET Core (`.NET 11.0`) Web API serving multi-zone FX rates, RBAC authentication, TV device pairing, SQL-backed display layout settings, and immutable audit logging from SQL Server (`DBRatesLiveApi`) to `https://pakistancurrency.com/PPS/EZForex/rates` (with seamless `301` redirects from `/rates*` and dual-prefix API proxy) via Cloudflare Tunnel (`https://live-rates.mk313.com`).

## Endpoints (`/api/v1/...`)

| Area | Endpoints | Notes |
|---|---|---|
| **Live Display** | `GET /api/v1/LiveRates/display`, `/display/zones`, `/display/zones/{zoneId}`, `/display/history`, `/display/zones/{zoneId}/history`, `/display/stream`, `/display/zones/{zoneId}/stream` | RAM-cached 2s SQL snapshot + 120-point intraday ring buffer + SSE hub (max 600 subscribers). Returns `404` for out-of-scope zones, `401` when `IsAuthRequired` is active, `Cache-Control: private, no-store` under auth, and fails closed (`503`) if snapshot age exceeds 15s. |
| **Zone Pricing** | `GET/PUT /api/v1/LiveRates/zones/{zoneId}/settings` | Accepts flat & nested `RateSettings` JSON with per-currency `IsActive` flag (default `true`), enforces Base > 0, `Commission`/`TTCommission` in `[-20, 20]`, max 6 decimals, `If-Match`/`RowVersion` (`412` on conflict), `admin.UpdateZonePricing`, and immediate snapshot refresh. |
| **Auth** | `POST /api/v1/auth/login`, `/logout`, `/totp/setup`, `/totp/confirm`, `/totp/disable`, `/password`, `GET /me`, `GET /sessions`, `DELETE /sessions/{id}`, `POST /sessions/revoke-others` | `__Host-pps.sid` HttpOnly/Secure/SameSite=Strict cookie (8h idle, 12h max), `X-CSRF-Token`, PBKDF2-SHA256 (`210k` iterations), RFC 6238 TOTP (`PCE Live Rates` issuer) + AES-GCM, 5-attempt lockout, per-user concurrent session limits (`evict_oldest`/`block_new`), Cloudflare geo/device session tracking, `SecurityStamp` rotation. |
| **TV Devices** | `POST /api/v1/devices/pair/start`, `/pair/poll`, `/pair/{id}/approve`, `/pair/{id}/reject`, `/{id}/revoke`, `GET /pair/pending`, `GET /` | 6-char pairing codes bound to a branch (`dbo.Locations`), 256-bit `__Host-pps.dev` cookie (SHA-256 hashed in SQL), offline alert (>10m), `auth.RevocationEpoch` SSE termination within 5s. |
| **Display Settings** | `GET /api/v1/display-settings`, `GET /all`, `GET /history`, `POST /restore`, `PUT /` | SQL-backed layout & announcement settings (`LOCATION` → `ZONE` → `GLOBAL` inheritance in `display.Settings`), `GLOBAL:999` excluded from display reads/history/restore, `If-Match`/`RowVersion` `412`, instant SSE `event: config` broadcast. |
| **Admin Directory, RBAC & Audit** | `GET /api/v1/admin/permissions`, `GET/PUT/DELETE /roles`, `GET/PUT /users/{id}/access`, `PUT /users/{id}/status`, `GET/PUT /locations`, `/locations/{id}/zones`, `GET/POST /users`, `PUT/DELETE /users/{id}`, `PUT /users/{id}/session-limit`, `POST /users/{id}/revoke`, `/users/{id}/totp/reset`, `GET /security-overview`, `GET /audit`, `GET /events` | Server-owned permission catalogue (`SuperAdmin`, `Auditor`), strong `If-Match` preconditions (`acc-`, `prof-`, `acct-`, `role-`; `428 CLIENT_RELOAD_REQUIRED` on unversioned legacy writes), safe branch link replacement/unlink with primary & TV device locks, least-privilege `admin.DeleteUser` SP, `AdminAccessReadOnly` rollback switch, append-only `audit.ChangeLog`. Requires `LiveExchangeRates/web.config` (`WebDAVModule` / `WebDAV` removed) so `PUT` and `DELETE` reach ASP.NET Core. |
| **Health** | `GET /health` | Snapshot freshness & per-zone health probe (`200` healthy, `503` degraded/initializing). |

## RBAC Roles (`auth.Roles`)

Built-in roles for people. The role decides the scope; it is not chosen per user.

1. `SuperAdmin`: full system-wide access. May have an optional assigned location, which only labels the TV display and never narrows access.
2. `Admin`: system-wide. Changes rates for all zones. Has no Display Studio access.
3. `Branch`: limited to the user's own branch, which is required (`dbo.LoginUsers.LocationsId`).

Custom roles live in the same `auth.Roles` table (`IsSystem = 0`) and their grants apply system-wide. `DisplayDevice` is the in-memory identity of a paired TV, not a database role. A TV takes its zone from its branch (`dbo.Locations.ZoneId`).

`GET /api/v1/auth/me` returns `principal.assignedLocationName` for people and paired TVs, or `null` when no location is assigned. It is a display label only. Never use it for authorization.

## SQL Migrations (`sql/migrations/`)

Run idempotently in order against `DBRatesLiveApi`:
- `000_baseline_check.sql` — Inspects `Zones` JSON shapes & SP metadata.
- `001_hotfix_sps.sql` — Fixes `GetLiveRatesByZoneid` (`Z.DisplayType`, `'PKR','USD'`, loop reset), `GetZoneSettingsByZoneid` (`@ASKAED`, trimmed join), `UpdateSettingsByZoneid` errors.
- `002_topology_and_concurrency.sql` — `Zones.RowVersion`, `UQ_Zones_ZoneID_DisplayType`, `dbo.LocationZones`.
- `003_rbac_auth_devices.sql` — `dbo.LoginUsers` security columns + `auth.Roles`, `UserRoles`, `UserScopes`, `Sessions`, `Devices`, `DevicePairings`, `RevocationEpoch`.
- `004_display_settings.sql` — `display.Settings` seeded with global config.
- `005_audit_changelog.sql` — Append-only `audit.ChangeLog`.
- `006_admin_update_zone_pricing.sql` — Transactional validated pricing SP with `UPDLOCK`/`RowVersion` + audit insert.
- `007_least_privilege_roles.sql` — Splits `pps_read_role` and `pps_write_role` (denies `UPDATE`/`DELETE` on `audit.ChangeLog`).
- `008_tv_health.sql` — Adds `AppliedRevision`, `AppVersion`, and `HeartbeatAtUtc` on `auth.Devices`.
- `009_access.sql` — Adds `auth.CustomRoles`, `auth.RolePermissions`, `auth.RoleScopes`, and pending TOTP columns.
- `010_admin_restructure.sql` — Adds `ProfileVersion` / `AccessVersion` on `dbo.LoginUsers` and creates least-privilege `admin.DeleteUser` SP (`EXECUTE` granted to `pps_write_role`).
- `011_admin_zones_crud.sql` .. `017_scope_from_role.sql` — Zones CRUD, IP ban, one-zone-per-branch, display-type removal, companies, account password options (`auth.PasswordPolicy`), and role-derived scope.
- `018_currency_active_status.sql` — Adds per-zone `IsActive` currency status to `RateSettings` JSON (`GetZoneSettingsByZoneid`, `admin.UpdateZonePricing`) and excludes inactive currencies from `GetLiveRatesByZoneid`.
- `019_company_device_pairing.sql`: company-level `AllowDevicePairing` switch.
- `020_replace_individual_with_branch_role.sql`: replaces the `Individual` role with `Branch`.
- `021_company_password_policy.sql`: moves `PasswordMaxAgeDays` to `dbo.Companies` and drops `auth.PasswordPolicy`.
- `022_company_logo.sql`: company logo storage.
- `023_normalize_location_zone.sql`: each location has one zone (`dbo.Locations.ZoneId`). Drops `dbo.LocationZones` and `auth.UserScopes`.
- `024_drop_role_scopes.sql`: drops `auth.RoleScopes`.
- `025_unify_roles.sql`: merges `auth.CustomRoles` into `auth.Roles`.

Run migrations with `sqlcmd -I`. Without it, procedures are created with `QUOTED_IDENTIFIER OFF` and fail at runtime on tables with filtered indexes.

## Local Development, Deploy & Verification Tools

```powershell
dotnet test LiveExchangeRates.Tests\LiveExchangeRates.Tests.csproj   # Unit, RBAC parity, and (localdb)\MSSQLLocalDB SQL integration tests
.\scripts\deploy-iis.ps1                                              # Test -> self-contained win-x64 publish -> back up live binaries -> IIS swap (preserves appsettings.Production.json) -> verify
.\scripts\verify-prod.ps1                                            # Read-only health, /PPS/EZForex/rates portal & /rates redirects, auth/me, permissions, security-overview, display-settings & zone checks
```

Deploy the API before the `pakistancurrency` portal when the portal needs a new API field. New Display Studio choices need a rule in `LiveExchangeRates/Models/Display/DisplayConfiguration.cs`; unknown fields or values reject the whole save. Background styles there (`BackgroundStyles`) must match `BACKDROP_STYLES` in the portal's `src/lib/live-display-config.ts`.

**Rollback:** each deploy first copies the live binaries to `C:\Users\Administrator\api-backups\<timestamp>` on the server and prints the path. To roll back, stop the `LiveExchangeRates` app pool, copy that folder's files over `C:\inetpub\wwwroot\LiveExchangeRates`, start the pool and run `verify-prod.ps1`. This does not undo SQL migrations.

**Health warnings:** `/health` can report `healthy` while `lastError` is set. The zone feeds use `GetLiveRatesByZoneid`; the unzoned `/display` feed uses `GetLiveRates` and returns `503` if that procedure is missing or renamed. Paired TVs (`/PPS/EZForex/rates/tv`) keep working. Legacy `/live-display`, `/display`, `/CRM/tv-display`, and `/CRM/live-display` routes on `pakistancurrency.com` are retired (`410 Gone`). `verify-prod.ps1` prints a warning on `lastError` and asserts `410` on retired display URLs.

### Rollout Cutover & Safety Flags
- `LiveDisplay:RequireAuth` starts `false` in `appsettings.Production.json` with automatic fallback deadline `RequireAuthEnforceAfterUtc = 2027-01-15T00:00:00Z`. Once all branch TVs have paired on `https://pakistancurrency.com/PPS/EZForex/rates/tv`, set `"RequireAuth": true` under `LiveDisplay` in `C:\inetpub\wwwroot\LiveExchangeRates\appsettings.Production.json`.
- `LiveDisplay:AdminAccessReadOnly` (`false` default) pauses user/role/branch admin mutations (`HTTP 503 ADMIN_WRITE_PAUSED`) across all instances while keeping authorized reads and operational workflows running.
- `LiveDisplay:AllowPermanentUserDeletion` (`false` default) gates `DELETE /api/v1/admin/users/{id}` and UI delete advertisement until least-privilege SQL verification is complete.
- `LiveDisplay:RejectLegacyUnversionedAdminWrites` (`true` default) rejects unversioned legacy `/admin/users/{id}/roles` and `/admin/assignments` writes with `428 CLIENT_RELOAD_REQUIRED`.
