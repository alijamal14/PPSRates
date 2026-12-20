# PPSRates (`LiveExchangeRates`)

ASP.NET Core (`.NET 11.0`) Web API serving multi-zone FX rates, RBAC authentication, TV device pairing, SQL-backed display layout settings, and immutable audit logging from SQL Server (`DBRatesLiveApi`) to `https://pakistancurrency.com/rates` via Cloudflare Tunnel (`https://live-rates.mk313.com`).

## Endpoints (`/api/v1/...`)

| Area | Endpoints | Notes |
|---|---|---|
| **Live Display** | `GET /api/v1/LiveRates/display`, `/display/zones`, `/display/zones/{zoneId}`, `/display/history`, `/display/zones/{zoneId}/history`, `/display/stream`, `/display/zones/{zoneId}/stream` | RAM-cached 2s SQL snapshot + 120-point intraday ring buffer + SSE hub (max 600 subscribers). Returns `404` for out-of-scope zones, `401` when `IsAuthRequired` is active, `Cache-Control: private, no-store` under auth, and fails closed (`503`) if snapshot age exceeds 15s. |
| **Zone Pricing** | `GET/PUT /api/v1/LiveRates/zones/{zoneId}/settings` | Accepts flat & nested `RateSettings` JSON with per-currency `IsActive` flag (default `true`), enforces Base > 0, `Commission`/`TTCommission` in `[-20, 20]`, max 6 decimals, `If-Match`/`RowVersion` (`412` on conflict), `admin.UpdateZonePricing`, and immediate snapshot refresh. |
| **Auth** | `POST /api/v1/auth/login`, `/logout`, `/totp/setup`, `/totp/confirm`, `/totp/disable`, `/password`, `GET /me`, `GET /sessions`, `DELETE /sessions/{id}`, `POST /sessions/revoke-others` | `__Host-pps.sid` HttpOnly/Secure/SameSite=Strict cookie (8h idle, 12h max), `X-CSRF-Token`, PBKDF2-SHA256 (`210k` iterations), RFC 6238 TOTP (`PCE Live Rates` issuer) + AES-GCM, 5-attempt lockout, per-user concurrent session limits (`evict_oldest`/`block_new`), Cloudflare geo/device session tracking, `SecurityStamp` rotation. |
| **TV Devices** | `POST /api/v1/devices/pair/start`, `/pair/poll`, `/pair/{id}/approve`, `/pair/{id}/reject`, `/{id}/revoke`, `GET /pair/pending`, `GET /` | 6-char pairing codes bound to `dbo.LocationZones`, 256-bit `__Host-pps.dev` cookie (SHA-256 hashed in SQL), offline alert (>10m), `auth.RevocationEpoch` SSE termination within 5s. |
| **Display Settings** | `GET /api/v1/display-settings`, `GET /all`, `GET /history`, `POST /restore`, `PUT /` | SQL-backed layout & announcement settings (`LOCATION` → `ZONE` → `GLOBAL` inheritance in `display.Settings`), `GLOBAL:999` excluded from display reads/history/restore, `If-Match`/`RowVersion` `412`, instant SSE `event: config` broadcast. |
| **Admin Directory, RBAC & Audit** | `GET /api/v1/admin/permissions`, `GET/PUT/DELETE /roles`, `GET/PUT /users/{id}/access`, `PUT /users/{id}/status`, `GET/PUT /locations`, `/locations/{id}/zones`, `GET/POST /users`, `PUT/DELETE /users/{id}`, `PUT /users/{id}/session-limit`, `POST /users/{id}/revoke`, `/users/{id}/totp/reset`, `GET /security-overview`, `GET /audit`, `GET /events` | Server-owned permission catalogue (`SuperAdmin`, `Auditor`), strong `If-Match` preconditions (`acc-`, `prof-`, `acct-`, `role-`; `428 CLIENT_RELOAD_REQUIRED` on unversioned legacy writes), safe branch link replacement/unlink with primary & TV device locks, least-privilege `admin.DeleteUser` SP, `AdminAccessReadOnly` rollback switch, append-only `audit.ChangeLog`. Requires `LiveExchangeRates/web.config` (`WebDAVModule` / `WebDAV` removed) so `PUT` and `DELETE` reach ASP.NET Core. |
| **Health** | `GET /health` | Snapshot freshness & per-zone health probe (`200` healthy, `503` degraded/initializing). |

## RBAC Roles (`auth.Roles`)

1. `SuperAdmin` — Full system access across users, locations, zones, pricing, display settings, TV devices, and audit logs.
2. `TreasuryAdmin` — Manage pricing across all zones, approve/revoke TV devices, view audit logs.
3. `ZoneManager` — Scoped pricing, device approval/revocation, and zone/location display settings.
4. `DisplayEditor` — Edit global, zone, or location TV layout/ticker settings in `display.Settings`.
5. `BranchStaff` — View authorized live market rates within assigned scope.
6. `DisplayDevice` — Paired TV cookie bound to a single `LocationZones` feed.
7. `Auditor` — Read-only access to pricing, locations, users, TV devices, and `audit.ChangeLog`.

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

## Local Development, Deploy & Verification Tools

```powershell
dotnet test LiveExchangeRates.Tests\LiveExchangeRates.Tests.csproj   # Unit, RBAC parity, and (localdb)\MSSQLLocalDB SQL integration tests
.\scripts\deploy-iis.ps1 -RemoteHost Administrator@115.186.173.210   # Test -> self-contained win-x64 publish -> IIS swap (preserves appsettings.Production.json) -> verify
.\scripts\verify-prod.ps1                                            # Read-only health, /rates portal, auth/me, permissions, security-overview, display-settings & zone checks
```

### Rollout Cutover & Safety Flags
- `LiveDisplay:RequireAuth` starts `false` in `appsettings.Production.json` with automatic fallback deadline `RequireAuthEnforceAfterUtc = 2027-01-15T00:00:00Z`. Once all branch TVs have paired on `https://pakistancurrency.com/rates/tv`, set `"RequireAuth": true` under `LiveDisplay` in `C:\inetpub\wwwroot\LiveExchangeRates\appsettings.Production.json`.
- `LiveDisplay:AdminAccessReadOnly` (`false` default) pauses user/role/branch admin mutations (`HTTP 503 ADMIN_WRITE_PAUSED`) across all instances while keeping authorized reads and operational workflows running.
- `LiveDisplay:AllowPermanentUserDeletion` (`false` default) gates `DELETE /api/v1/admin/users/{id}` and UI delete advertisement until least-privilege SQL verification is complete.
- `LiveDisplay:RejectLegacyUnversionedAdminWrites` (`true` default) rejects unversioned legacy `/admin/users/{id}/roles` and `/admin/assignments` writes with `428 CLIENT_RELOAD_REQUIRED`.
