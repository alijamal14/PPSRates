# Containment record: NemesIIS webshell incident, 17 December 2026

- **Server:** WIN-KHUGUKTNISD, Default Web Site only. The LiveExchangeRates site and the Cloudflare tunnel were not touched.
- **Approved in chat:** a URL filter on the Default Web Site, moving the two shells into an evidence folder, and turning off script execution in `/aspnet_client`.
- **Applied:** 2026-12-17, 11:44:13 to about 11:54 UTC (16:44 to 16:54 PKT).
- **Disruption:** none. No app pool recycle (the DefaultAppPool worker stayed PID 13208) and no restart, so nobody was signed out.

## Before the change

- IIS config backup: `%windir%\System32\inetsrv\backup\pre-containment-20261217-164413`.
- Baseline probes of every app, kept for comparison.

## What changed

All settings sit in `applicationHost.config` location tags. No app's `web.config` changed, so no app restarted.

| Location | Setting | New value |
|---|---|---|
| Default Web Site | `requestFiltering/denyUrlSequences` | `..` `:` `\` `WinSxS` `aspnet_webadmin` `"` |
| Default Web Site | `requestFiltering/@allowHighBitCharacters` | `false` (rejects URLs with non-ASCII characters) |
| Default Web Site/aspnet_client | `handlers/@accessPolicy` | `Read` (no script or execute) |
| Default Web Site/aspnet_client | `requestFiltering/fileExtensions` | `allowUnlisted=false`; allowed: `.js .css .gif .png .html .cab .cur .txt` |

None of these rules matches any of the roughly 58,000 genuine successful requests of the last 30 days.

Two rules were tried and removed again, because they blocked nothing the rules above miss: deny sequences for U+201C, U+201D, U+2028 and U+2029, and a filtering rule denying `...`.

The shells moved to `C:\Evidence\2026-12-10-webshell\`. Inheritance is off there, and only Administrators and SYSTEM have access.

| Original path | Evidence file | Bytes | Created (UTC) | Owner |
|---|---|---|---|---|
| `C:\inetpub\wwwroot\aspnet_client\file.aspx` | `file.aspx.evidence` | 9,372 | 2026-12-10 11:22:21 | `IIS APPPOOL\DefaultAppPool` |
| `C:\inetpub\wwwroot\aspnet_client\nm.aspx` | `nm.aspx.evidence` | 0 | 2026-12-10 11:21:35 | `IIS APPPOOL\DefaultAppPool` |

SHA-256 values, checked again after the move:

- `file.aspx`: `61ED7E5892DCAD92F5E18B424D24E98EEAC906C2C5B256C257AD1CD4218A98D1`
- `nm.aspx`: `E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855` (the hash of an empty file)

`manifest.json` in the same folder records each file's original path, times, owner, ACL, hash and move time.

## Verification

- **Apps:** every app answers exactly as before. That covers BPCE01KHI, SharedContent, TestHO including SignalR, RatesAPI, `/`, and the Crystal Reports files in `aspnet_client`. A colon in a query string still works.
- **Shells:** `/aspnet_client/file.aspx` and `/aspnet_client/nm.aspx` now return 404.7.
- **Attack shape:** inert copies of the attack URL return 404.5, 404.11 or 404.12.
- **Live traffic after the change:** 34×200, 9×302, 1×101 and one 404.0 for a missing `.map` file. None was blocked by the new rules.
- **Defender:** no detection since the change.
- **Production:** `scripts/verify-prod.ps1` passed at 12:00 UTC (health, `/rates`, `/rates/tv`, `/rates/admin`, and the API proxy).
- **Not yet seen:** the last attack request arrived at 10:36:53 UTC, before the change, so no real attack has hit the filter yet.

## Known gap

The filter does not see everything in a URL that contains a `/.../` segment. Tests with inert paths showed two misses:

- a colon, a quote or `WinSxS` placed after such a segment;
- non-ASCII characters before such a segment, when no colon comes first.

Those requests reached ASP.NET, which returned 404.

All 10,085 attack requests logged from 9 to 17 December had a colon before the first dot segment, so the filter blocks every form seen so far. It is a stopgap. The .NET Framework security update is the fix.

## Found during the checks

- **Write access:** `NT AUTHORITY\Authenticated Users` has Modify on these folders:
  - `aspnet_client`;
  - every app folder under `D:\Virtual`;
  - `D:\temp\BGR`, `D:\temp\site1` and `D:\temp\site2`.

  The DefaultAppPool identity counts as an authenticated user, so code running in that pool can change those apps' files. That is how the shells were written.
- **Explicit write grants:** `IIS APPPOOL\DefaultAppPool` also has explicit Write on `LoyaltyCard\App_Data` and `TestHO\App_Data`.
- **Changed files:** no file under the Default Web Site's folders was created or changed after 9 December, apart from our own LiveExchangeRates deployments. Anyone who can write a file can also forge its timestamps, so this does not prove the apps are intact.

## Rollback

All at once, by restoring the backup. This also undoes any other IIS change made after 16:44 PKT:

```powershell
& "$env:windir\System32\inetsrv\appcmd.exe" restore backup "pre-containment-20261217-164413"
```

One setting at a time:

```powershell
Import-Module WebAdministration
$ah = 'MACHINE/WEBROOT/APPHOST'; $rf = 'system.webServer/security/requestFiltering'
foreach ($s in '..', ':', '\', 'WinSxS', 'aspnet_webadmin', '"') { Remove-WebConfigurationProperty -PSPath $ah -Location 'Default Web Site' -Filter "$rf/denyUrlSequences" -Name '.' -AtElement @{ sequence = $s } }
Set-WebConfigurationProperty -PSPath $ah -Location 'Default Web Site' -Filter $rf -Name allowHighBitCharacters -Value $true
Set-WebConfigurationProperty -PSPath $ah -Location 'Default Web Site/aspnet_client' -Filter 'system.webServer/handlers' -Name accessPolicy -Value 'Read, Script'
Set-WebConfigurationProperty -PSPath $ah -Location 'Default Web Site/aspnet_client' -Filter "$rf/fileExtensions" -Name allowUnlisted -Value $true
foreach ($e in '.js', '.css', '.gif', '.png', '.html', '.cab', '.cur', '.txt') { Remove-WebConfigurationProperty -PSPath $ah -Location 'Default Web Site/aspnet_client' -Filter "$rf/fileExtensions" -Name '.' -AtElement @{ fileExtension = $e } }
```

Leave the shells in the evidence folder.

## Not done yet (each needs the owner's go)

- **Fix:** install the .NET Framework December 2026 security update, with the servicing stack and cumulative updates it needs, or rebuild the server.
- **Secrets:** rotate the ASP.NET machine keys, the database passwords in the apps' `web.config` files, and the Administrator password.
- **Cached payloads:** copy the Temporary ASP.NET Files as evidence, then purge them and recycle DefaultAppPool. The recycle signs users out once.
- **Permissions:** remove write access for `Authenticated Users` from the app folders.
- **Exposure:** close public WinRM on port 5985, and decide on IP blocks.
- **Compromise assessment:** look for privilege escalation and persistence, check the At1/At2 scheduled tasks named in the incident plan, check outbound connections, and check database access.
