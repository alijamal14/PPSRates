# Web shell incident response plan (WIN-KHUGUKTNISD)

Status: draft, revised 17 December 2026 — not started. Nothing below has been executed.

## Findings (17 December 2026, read-only investigation)

- **Root cause (`CVE-2026-142748` / "NemesIIS"):** Windows Server 2019 (`10.0.17763.0`) on `WIN-KHUGUKTNISD` (`115.186.173.210`) was last patched on 5 March 2019 (`KB4487038`), leaving IIS `Default Web Site` (port `80`, classic ASP.NET 4.0 under `DefaultAppPool`) exposed to **`CVE-2026-142748` ("NemesIIS", CVSS 9.8 Critical)** — an unauthenticated URL-compilation RCE in classic ASP.NET on `.NET Framework 3.5 / 4.x` (`Windows/WinSxS/.../netfx-aspnet_webadmin.../default.aspx`), publicly disclosed and patched by Microsoft on **8 December 2026**.
- **Why webshell writing succeeded (`aspnet_client` ACL):** `C:\inetpub\wwwroot\aspnet_client` (created `2020-12-22 16:41:11 PKT`) grants **`NT AUTHORITY\Authenticated Users:(M)` (Modify/Write)**, which allowed `IIS APPPOOL\DefaultAppPool` to save `.aspx` shells once RCE executed.
- **Initial webshell drop & activity:** On 10 December 2026, `103.108.94.172` (R5G Network Operations, AU) caused `Default Web Site` to write `C:\inetpub\wwwroot\aspnet_client\nm.aspx` (`16:21:35 PKT`, currently `0` bytes) and `C:\inetpub\wwwroot\aspnet_client\file.aspx` (`16:22:21 PKT`, 9,372 bytes, SHA-256 `61ED7E5892DCAD92F5E18B424D24E98EEAC906C2C5B256C257AD1CD4218A98D1`, a C# file manager), both owned by `IIS APPPOOL\DefaultAppPool`. `file.aspx` received 18 successful requests until `20:26 PKT`, and none since.
- **Scale & payloads:** Between 9 December (`17:23:34 UTC` / `22:23:34 PKT`) and 17 December, IIS logs recorded **9,600+ NemesIIS hits from 100+ distinct IPs** (zero hits in Oct, Nov, or Dec 1–8), and Windows Defender logged `Trojan:MSIL/Webshell.DAA!MTB` / `DAB!MTB` and `Exploit:Script/IISNemes.*` detections, quarantining dynamically compiled `App_Web_default.aspx.*.dll` assemblies. Observed payloads included `nm.aspx` Base64 PowerShell/`certutil` C2 staging attempts (`https://cremdio.org/download/15211/` targeting `Config.cfg`, `python310.dll`, and `pythonw.exe` under `C:\ProgramData\`; none are present on disk) and 16 December `ProcessStartInfo("cmd", X-C)` executions.
- **Not compromised / not caused by recent server changes:** `LiveExchangeRates` (`127.0.0.1:8085` behind `cloudflared`, dedicated `LiveExchangeRates` app pool, modern `.NET 11` — not affected by `CVE-2026-142748`) was not created until **11 December 2026 (`14:53–16:13 PKT`, `CFGHISTORY_0000000073`)**, one day *after* the webshells were dropped. NTFS permissions on `LiveExchangeRates\appsettings.Production.json` allow only `IIS APPPOOL\LiveExchangeRates`, `Administrators`, and `SYSTEM` (excluding `DefaultAppPool` and `IIS_IUSRS`). `Default Web Site` (`*:80:`) has been publicly reachable since December 2020 (`u_ex201230.log`).
- **Entry vector confirmed NOT SSH:** `sshd_config` enforces `PasswordAuthentication no` and `PubkeyAuthentication yes`, with zero unauthorized logins in `OpenSSH/Operational`. Admin SSH logins come from `182.180.62.223` and `182.184.160.183`.
- **Persistence & exposure check:** No new administrators or scheduled tasks since 9 December, and no modified scripts under `D:\Virtual` or `D:\temp`. However, two pre-existing **Disabled** scheduled tasks exist (`At1` and `At2` under `WIN-KHUGUKTNISD\aima` → `C:\Windows\Fonts\Mysql\nei.bat` and `wai.bat`), whose folder dates to **15 July 2021 (`16:19 PKT`)** and contains unrelated historical `Eternalblue.dll` / `Doublepulsar.dll` worm artifacts from a separate 2021 compromise. Network checks also show `WINRM-HTTP-In-TCP-PUBLIC` (port `5985`) enabled on Public, OpenSSH (`22`) firewall rule set to `RemoteIP=Any`, active RDP (`3389`) sessions from `182.180.62.223`, `202.165.14.28`, and `223.123.65.2`, remote branch WAN IPs connecting directly to SQL Server (`1433`), and active `/BPCE01KHI` branch traffic on IIS port `80`.

## Incident & Disclosure Timeline

| Date & Time (UTC) | Date & Time (PKT, UTC+5) | Event |
|---|---|---|
| `2019-03-05` | `2019-03-05` | Last Windows Server 2019 security update installed on `WIN-KHUGUKTNISD` (`KB4487038`). |
| `2020-12-22 11:41` | `2020-12-22 16:41` | `C:\inetpub\wwwroot\aspnet_client` created (`Authenticated Users:(M)`); IIS port `80` W3SVC1 logs start `2020-12-30`. |
| `2021-07-15 11:19` | `2021-07-15 16:19` | Unrelated historical `C:\Windows\Fonts\Mysql` (`Eternalblue.dll` / `Doublepulsar.dll`) artifacts dropped; tasks `At1`/`At2` currently disabled. |
| `2026-12-03 00:06:56` | `2026-12-03 05:06:56` | `CVE-2026-142748` reserved on CVE.org. |
| `2026-12-08 17:59:34` | `2026-12-08 22:59:34` | Microsoft publishes `CVE-2026-142748` ("NemesIIS") and `.NET Framework` security updates; `nemesiis.org` publishes disclosure. |
| `2026-12-09 12:04:16` | `2026-12-09 17:04:16` | Tenable publishes `CVE-2026-142748` NemesIIS FAQ (`07:04:16 EST`). |
| `2026-12-09 16:00:00` | `2026-12-09 21:00:00` | Huntress publishes active in-the-wild NemesIIS exploitation report. |
| `2026-12-09 17:23:34` | `2026-12-09 22:23:34` | **First NemesIIS exploit hits `WIN-KHUGUKTNISD:80`** (`u_ex261209.log`; zero hits prior to this timestamp). |
| `2026-12-10` *(date only)* | `2026-12-10` | CISA publishes emergency patching alert (last revised `2026-12-14 12:00:00 UTC` / `17:00:00 PKT`). |
| `2026-12-10 11:21:35–15:26` | `2026-12-10 16:21:35–20:26` | `103.108.94.172` drops `nm.aspx` (`16:21:35 PKT`) and `file.aspx` (`16:22:21 PKT`) in `aspnet_client`; 18 requests to `file.aspx` until `20:26 PKT`. |
| `2026-12-11` *(date only)* | `2026-12-11` | Microsoft Security Blog publishes ASP.NET/IIS exploitation & Defender mitigation guidance (`CVE-2026-142748`, `CVE-2026-105519`, `CVE-2026-145705`). |
| `2026-12-11 09:53–11:13` | `2026-12-11 14:53–16:13` | Separate `LiveExchangeRates` IIS site & AppPool created (`CFGHISTORY_0000000073`), one day after the webshell drop. |
| `2026-12-11 18:38:29` | `2026-12-11 23:38:29` | Palo Alto Unit 42 publishes NemesIIS threat brief (updated `2026-12-14 22:01:46 UTC` / `2026-12-15 03:01:46 PKT`). |
| `2026-12-11` – `2026-12-17` | `2026-12-11` – `2026-12-17` | Ongoing mass scanning (`9,600+` hits from `100+` IPs; Defender quarantining compiled `App_Web_default.aspx.*.dll` files). |

## Operational Impact Summary (What Keeps Working vs. What Stops)

| Service / User | Step 1 (Containment — Safe Now) | Step 2 (Secret Rotation) | Step 4 (Hardening & OS Updates) |
|---|---|---|---|
| **Live Rates API & TVs** (`pakistancurrency.com/rates*`, `live-rates.mk313.com`) | Keeps working (zero downtime) | Keeps working (isolated SQL user) | Pauses 15–45 min across OS reboots (TVs show safety shield and auto-reconnect) |
| **`winros` FX feeder** | Keeps working | Keeps working | Pauses across OS reboots (verify auto-start after reboot) |
| **SQL Server (`1433` + branches)** | Keeps working | Keeps working (only rotated logins change) | Pauses across OS reboots *(do NOT block `1433` until branches move to VPN/allowlist)* |
| **Active legacy IIS apps** (`/BPCE01KHI`, `/Customer`, `/PPS`, etc.) | Keeps working (~2–5s `DefaultAppPool` recycle blip resets in-memory sessions once) | Brief blip while each `web.config` updates atomically with its SQL login | **Watch-out** if `D:\Virtual` write ACLs are stripped without auditing upload/PDF folders first; also pauses on reboots |
| **Crystal Reports static assets** (`/aspnet_client/.../crystalreportviewers13/`) | Keeps working (static JS/CSS/images still serve) | Keeps working | Keeps working |
| **`ClubSoftware` (port `65`)** | Keeps working | Keeps working *(unless sharing a rotated SQL login)* | Pauses across OS reboots |
| **Stale test apps** (`/Web1`, `/web2`, `/BGR`, `/TestHO`, `/MCTestHO`) | Keeps working | Keeps working | Stops permanently once disabled/removed |
| **Admin access (`RDP` / `SSH` / `WinRM`)** | Public `5985` WinRM stops; local/SSH-tunneled WinRM, SSH, and RDP keep working | Old `Administrator` password stops once rotated; update saved profiles/scripts | Restricting SSH/RDP IPs without allowlisting dynamic/operator IPs can cause lockouts |
| **Webshells & NemesIIS attacks** (`file.aspx`, `nm.aspx`, Defender Trojan alerts) | Stops immediately (`404` before ASP.NET compiles) | — | Permanently patched at OS/.NET level |

## Step 1. Contain the intrusion (Execute First — Zero Downtime for Live Rates)

Complete all of Step 1 before touching secrets in Step 2:

1. **Preserve & remove webshells:** Move `C:\inetpub\wwwroot\aspnet_client\file.aspx` and `nm.aspx` into a locked evidence folder (keep them; do not delete).
2. **Disable script execution on `/aspnet_client`:** Set `accessPolicy="Read"` on `/aspnet_client` so `.aspx`/script handlers cannot execute there while Crystal Reports static JS/CSS/images continue serving.
3. **Apply IIS Request Filtering virtual patch on `Default Web Site`:**
   - Reject `<denyUrlSequences>`: `...`, `:`, `\`, `'`, `"`, `WinSxS`, `aspnet_webadmin`, `#If`, `End Sub`, `Shared Sub`, `WScript`, and `ProcessStartInfo`.
   - Set `allowDoubleEscaping="false"` and `allowHighBitCharacters="false"`.
4. **Recycle & purge ASP.NET temp cache:** Recycle `DefaultAppPool` (one-time ~2–5 second session reset for active legacy app users) and clear `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\Temporary ASP.NET Files\root\e22c2559\92c7e946`.
5. **Close exposed public WinRM:** Disable `WINRM-HTTP-In-TCP-PUBLIC` (port `5985`); local loopback/SSH-tunneled WinRM continues working.
6. **Optional minor IP cleanup:** Block `103.108.94.172` and `130.94.67.183` in Windows Firewall (recognizing IP blocks alone do not stop the 100+ rotating scanning IPs).
7. **Mandatory verification gate before Step 2:** Verify a NemesIIS test request returns `404` before ASP.NET compiles, and smoke-test `/BPCE01KHI`, `/Customer`, and `https://pakistancurrency.com/rates`.

## Step 2. Rotate exposed secrets (ONLY AFTER Step 1 Containment is Verified)

Do **not** rotate `web.config` secrets while NemesIIS RCE is still reachable on port `80`, or attackers can immediately read the new passwords.

- **Rotate server `Administrator` password:** Change it immediately (previously exposed in plaintext in chat), **never** paste the new password into any chat or log, and update authorized operator/RDP profiles.
- **Atomically rotate legacy `D:\Virtual\*\web.config` secrets & `machineKey`s:** Because `file.aspx` and NemesIIS ran under `DefaultAppPool`, treat every SQL password, app secret, and ASP.NET `machineKey` in `D:\Virtual\*` (`Customer`, `PPS`, `RatesAPI`, `LoyaltyCustomers`, etc.) as exposed (per Microsoft's Dec 11 guidance). Inventory shared SQL logins and update each SQL login password together with every dependent `web.config`/tool at the same time to avoid breakage, and rotate any static ASP.NET `machineKey` values to invalidate forged tokens/viewstate.
- **Isolated API note:** `LiveExchangeRates` (`DBRatesLiveApi_User` in `appsettings.Production.json`) is ACL-isolated from `DefaultAppPool` and unaffected.
- **Post-patch re-check:** Re-confirm or re-rotate affected legacy credentials after Step 4 OS patching if any compromise uncertainty remains.

## Step 3. Audit for a deeper foothold & legacy cleanup

- Run a Windows Defender full scan (schedule off-peak due to disk/CPU load).
- Review Windows Security, System, PowerShell, and IIS logs from 10 December onward for new services, Run keys, WMI subscriptions, unexpected child processes of `w3wp.exe`, and outbound connections to confirm the attacker gained nothing beyond `DefaultAppPool`.
- Inspect and clean up the two pre-existing **Disabled** scheduled tasks `At1` and `At2` (`C:\Windows\Fonts\Mysql\nei.bat`, `wai.bat`).
- Clear the `certutil` URL cache (`certutil -urlcache * delete`) and inspect `C:\Windows\Temp` for any 16 December `o*` / `e*` command-output artifacts.

## Step 4. Patch OS/.NET and harden IIS & Network (Scheduled Maintenance Window)

- **OS & .NET Framework patching (7-year jump from March 2019 `KB4487038`):**
  - Take a full server/VM snapshot, SQL Server database backups, and an IIS `applicationHost.config` backup first.
  - Schedule an off-hours maintenance window and expect **15–45 minutes of full server downtime** across multiple reboots (affecting `LiveExchangeRates`, `winros`, SQL Server, `/BPCE01KHI`, and `ClubSoftware`; branch TVs will display the frosted safety shield and auto-reconnect).
  - Install the latest Servicing Stack Update (SSU) prerequisite, then apply **both** the December 2026 `.NET Framework` security update (patches `CVE-2026-142748`) and the Windows Server 2019 / IIS cumulative security update (patches `CVE-2026-105519` and `CVE-2026-145705`). After reboots, verify SQL Server, IIS sites, `LiveExchangeRates`, and `winros` are all running.
- **NTFS permissions:** Remove `NT AUTHORITY\Authenticated Users:(M)` write permission on `C:\inetpub\wwwroot\aspnet_client` and ensure no app pool identity can write to `C:\inetpub\wwwroot`. Before removing write access across `D:\Virtual`, **audit which legacy apps legitimately write uploads, generated PDFs (e.g., `/PDFFiles`), or local logs**, and preserve non-executable write permissions only on those specific output subfolders.
- **Stale test applications (`/Web1`, `/web2`, `/BGR` under `D:\temp`, `/TestHO`, `/MCTestHO`):** Stop/disable them first for a soak period to confirm zero silent usage before deleting.
- **AppPool isolation:** Move active legacy apps off shared `DefaultAppPool` into dedicated least-privilege app pools (verifying first that none rely on shared in-memory `Session` or `Application` state).
- **Firewall & network exposure (with lockout safeguards):**
  - Restrict OpenSSH (`22`) from `Any` to admin IPs (`182.180.62.223`, `182.184.160.183`) only if those WAN IPs are static or console/RDP/VPN fallback is ready.
  - Long-term: restrict RDP (`3389`) only after confirming and allowlisting all active operator IPs (`182.180.62.223`, `202.165.14.28`, `223.123.65.2`, etc.); move active port-`80` apps (`/BPCE01KHI`) behind Cloudflare Tunnel/WAF or IP allowlist; migrate branches off direct WAN SQL (`1433`) to VPN/allowlist before blocking `1433` on the public interface.

## Step 5. Add an automated security check to the repo

- Add a standalone, read-only `scripts/verify-security.ps1` in `PPSRates`.
- **Do not couple SSH host checks into `scripts/verify-prod.ps1` by default** — keep `verify-prod.ps1` as a zero-privilege public HTTPS check runnable from any workstation or CI runner (optionally add an opt-in `-IncludeHostAudit` switch if desired).
- Report over SSH: script files in `aspnet_client`, recent Defender detections, `Default Web Site` IIS Request Filtering rules, web-root write ACLs, `LiveExchangeRates\appsettings.Production.json` ACLs (confirming no `IIS_IUSRS` or `DefaultAppPool` access), and `WINRM-HTTP-In-TCP-PUBLIC` disabled. Fail when any check regresses.

## Step 6. Record the incident and runbook

Write up the final timeline, verified impact, executed remediation actions, and hardening baseline as a runbook in `docs/security/`.

## References (Official Advisories & Technical Write-Ups)

All timestamps below were verified from each source's metadata/API on 17 December 2026 (`UTC` and `PKT = UTC+5`):

1. **Official CVE Record (`CVE-2026-142748`)**
   - Reserved: `2026-12-03 00:06:56 UTC` (`2026-12-03 05:06:56 PKT`)
   - Published: `2026-12-08 17:59:34 UTC` (`2026-12-08 22:59:34 PKT`)
   - Last updated: `2026-12-17 10:28:31 UTC` (`2026-12-17 15:28:31 PKT`)
   - URL: https://www.cve.org/CVERecord?id=CVE-2026-142748
2. **NemesIIS Disclosure Page**
   - Published: `2026-12-08` *(date only — no clock time published)*
   - URL: https://nemesiis.org/
3. **Tenable FAQ (`CVE-2026-142748` / NemesIIS)**
   - Published: `2026-12-09 12:04:16 UTC` (`2026-12-09 17:04:16 PKT` / `07:04:16 EST`)
   - Last updated: `2026-12-16 03:26:43 UTC` (`2026-12-16 08:26:43 PKT` / `2026-12-15 22:26:43 EST`)
   - URL: https://www.tenable.com/blog/cve-2026-142748-nemesiis-faq-remote-code-execution-in-microsoft-iis-asp-net-framework
4. **Huntress Active Exploitation Report**
   - Published: `2026-12-09 16:00:00 UTC` (`2026-12-09 21:00:00 PKT`)
   - URL: https://www.huntress.com/blog/nemesiis-exploitation-iis-aspnet
5. **CISA Alert (Critical ASP.NET & .NET Framework Patching Advisory)**
   - Original release: `2026-12-10` *(date only per alert URL)*
   - Last revised: `2026-12-14 12:00:00 UTC` (`2026-12-14 17:00:00 PKT`)
   - URL: https://www.cisa.gov/news-events/alerts/2026/12/10/critical-vulnerabilities-impacting-aspnet-and-net-framework-require-immediate-patching
6. **Microsoft Security Blog (Exploitation, Mitigation & Microsoft Defender Guidance)**
   - Published: `2026-12-11` *(date only per blog URL; exact clock time not exposed programmatically)*
   - URL: https://www.microsoft.com/en-us/security/blog/2026/12/11/critical-asp-net-iis-vulnerabilities-exploitation-mitigation-microsoft-defender-guidance/
7. **Palo Alto Unit 42 Threat Brief (`CVE-2026-142748`)**
   - Published: `2026-12-11 18:38:29 UTC` (`2026-12-11 23:38:29 PKT`)
   - Last updated: `2026-12-14 22:01:46 UTC` (`2026-12-15 03:01:46 PKT`)
   - URL: https://unit42.paloaltonetworks.com/nemesiis-cve-2026-142748/
