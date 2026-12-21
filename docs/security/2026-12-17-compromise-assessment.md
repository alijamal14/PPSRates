# Compromise assessment: WIN-KHUGUKTNISD, 17 December 2026

- **Verdict: rebuild.** The attackers' code ran as the web app pool. They stole that pool's encryption keys and tried to install a second-stage payload. I found no sign they gained higher rights. But this server can't be shown to be clean: Windows hasn't been patched since March 2019, a SQL sysadmin password was in the attackers' reach, the firewall wasn't filtering, key logs are gone, and a 2021 compromise was never cleaned up.
- **Method:** read-only checks over SSH on 17 December, 20:00 to 23:00 PKT. They changed nothing on the server. The side effects are listed at the end.
- **Times:** PKT (UTC+5) unless marked UTC. IIS logs are in UTC.
- **Sensitive:** this file contains server details and attack evidence. Keep it out of public repositories.
- **Related:** [containment record](2026-12-17-containment-record.md).

## What the attackers did (confirmed)

All on 10 December. Every step ran as `IIS APPPOOL\DefaultAppPool`.

| UTC | PKT | What happened | Evidence |
|---|---|---|---|
| 9 Dec 20:14 to 10 Dec 16:48 | 10 Dec 01:14 to 21:48 | 20 addresses get NemesIIS requests answered with HTTP 200. | IIS logs |
| 07:05 | 12:05 | First command execution: PowerShell `Get-CimInstance Win32_ComputerSystem`, from 173.249.219.22. | PowerShell event 400 |
| 08:11 to 08:29 | 13:11 to 13:29 | PowerShell tries to write `wwwroot\nm.aspx`. It fails: `/nm.aspx` stays 404. | Event 400, IIS logs |
| 10:54 | 15:54 | PowerShell writes `nm.aspx` and `file.aspx` with no content. | Event 400 |
| 11:21 to 11:23 | 16:21 to 16:23 | Shell sources are written to `C:\Windows\Temp\nmsrc.aspx` and `fsrc.aspx`. Shells go live at `/aspnet_client/nm.aspx` (first 200 at 11:21:43) and `/aspnet_client/file.aspx`. | Event 400, IIS logs, file owners |
| 11:21 to 11:44 | 16:21 to 16:44 | Through `nm.aspx`, 103.108.94.172 runs `whoami` five times, then `nslookup info-data.org`. | IIS logs |
| about 13:29 | 18:29 | POSTed NemesIIS payloads from 192.42.116.118, 192.42.116.49 and 204.8.96.186 (also 192.42.116.65 at 12:32). Their output lands in `C:\Windows\Temp\o_a5ehys.txt` and `o_bm1wjy.txt`: host name, IP setup, `systeminfo`, a search of `machine.config` for `machineKey`, `whoami /user`, and a registry dump of `HKLM\SOFTWARE\Microsoft\ASP.NET\4.0.30319.0\AutoGenKeys`. | Both files, still on disk |
| 14:35 to 15:26 | 19:35 to 20:26 | Six tries to fetch a payload from `cremdio.org` into `C:\ProgramData`: `Config.cfg`, `python310.dll` and `pythonw.exe`. The tries used `certutil`, once wrapped in `powershell -encodedcommand`. They came through `nm.aspx` and through NemesIIS, with `if exist C:\ProgramData\pythonw.exe echo PYWOK` checks in between. Defender blocked the three NemesIIS tries at 14:39, 15:04 and 15:14 UTC (`Trojan:Win32/Ceprolad.A`). | IIS logs, Defender 1116/1117 |
| 15:26:31 | 20:26 | Last use of either shell. No shell requests from 11 to 16 December. | IIS logs |
| from 18:14 | from 23:14 | Defender starts quarantining NemesIIS compile output in Temporary ASP.NET Files. | Defender |

Defender records command-line detections under SYSTEM with the process "Unknown". The matching web requests show the commands came through the app pool.

From 11 to 17 December more than 170 addresses kept trying. None got a 200, and Defender caught payloads daily. Since containment (16:44 PKT on 17 December), request filtering rejects every attack-shaped request. Nothing new has been compiled in Temporary ASP.NET Files since then.

## What they got

- **Code execution as DefaultAppPool.** That pool runs the root site, LoyaltyCard, MCTestHO, ProscribedPersonsManagement, LoyaltyCustomers, PPS, SharedContent, BPCE01KHI, TestHO, BPCE02KHI, PDFFiles, RatesAPI and Customer.
- **Write access to those apps.** `Authenticated Users` has Modify on their folders. File dates show no changes since 9 December, but anyone with write access can forge dates.
- **The pool's encryption keys.** The registry dump contains the pool's auto-generated ASP.NET machine key (`AutoGenKeyV4`). It also contains an ASP.NET Core Data Protection key stored under the same identity. Both are DPAPI-protected, but code running as the pool can decrypt them. Treat both as stolen. With the machine key, an attacker can forge ViewState to run code again, even after the .NET patch, and forge sign-in cookies for apps in this pool. Other pools' keys were not exposed: the dump lists their key names but no values.
- **Readable database secrets.** The `pps` login is a SQL sysadmin, and its password is in plain text in nine `web.config` files. The `Dev` login is in two. The pool can read all of them. There is no direct evidence that the attackers read them, but assume they did.
- **Host details:** IP address, OS build, hotfix list and hardware.

## Checked and not found

- **No second-stage payload.** `Config.cfg`, `python310.dll` and `pythonw.exe` are not in `C:\ProgramData` or anywhere it was searched. No profile's certutil download cache has an entry for `cremdio.org`. The download most likely failed.
- **No other attacker files.** No other output files (`o_*`, `e_*`) exist on C: or D:. No script or binary in `C:\inetpub\wwwroot`, `D:\Virtual` or `D:\temp` was created or changed after 9 December, apart from our LiveExchangeRates deployments.
- **No PowerShell under higher-privilege accounts.** Apart from our admin accounts, only DefaultAppPool ever ran PowerShell, on 10 December from 12:05 to 16:22. No PowerShell startup cache exists for SYSTEM, Local Service, Network Service, SQL Server or SQL Agent. Every PowerShell start since April 2026 (event 400) is accounted for: the four attacker runs above, plus our deploys and checks.
- **No new accounts, services or persistence.**
  - Accounts are Administrator, ali, sshd (OpenSSH) and networkpps (disabled).
  - The only services added since 24 November are Defender's KslD, Google Updater, OpenSSH and IPBan.
  - No new scheduled tasks, WMI subscriptions or Run keys were found beyond those from 2021.
- **No live attacker activity.** `w3wp` has no child processes, and outbound connections are benign.
- **Nothing found in SQL Server.**
  - No new logins or principals besides ours.
  - No startup procedures, server triggers, linked servers, extra endpoints or new jobs.
  - No configuration changes since the 23 November restart.
  - No stored code uses `xp_cmdshell`.
  - OLE Automation is used by `Default01.dbo.API_HTTP_Request` (created 12 October 2026). That explains the `odsole70.dll` load on 24 November.
- **No sign the stolen key has been used yet.**
  - No attack address sent a POST to a real page.
  - No POST was answered with 500 after 9 December.
  - The Application log has no ViewState validation failures, but it only starts on 16 December at 17:43.
- **No overlap with remote access.** No attack address appears in the remote desktop or SSH logs.
- **Malicious Software Removal Tool:** its run at 19:27 today found nothing. It is a narrow check.

## Why the server cannot be cleared

1. **Windows is unpatched since March 2019** (build 17763.348). Public privilege-escalation exploits work against it. The Print Spooler is running, and the app pool holds the impersonation right that "potato" tools use.
2. **SQL sysadmin was within reach.**
   - The pool could read the `pps` password.
   - `xp_cmdshell`, OLE Automation and ad hoc distributed queries are all on.
   - SQL Server 2017 is at RTM and has never been patched.
   - SQL logs only failed logins, the default trace keeps about three days, and `xp_cmdshell` use leaves no log line.
3. **The server was open to the internet.**
   - Until 19:30 today the firewall was not filtering, so IPBan's bans had no effect.
   - `sa` shows 98,097 failed logins.
   - Windows logged 16,380 failed network logons between 15:43 and 19:30 today alone.
   - Both brute-force streams stopped when the firewall was reset at 19:30.
4. **Remote desktop access is wide open.**
   - One shared Administrator session (logged on since 27 November) has been reconnected from about 25 addresses since 23 October, several of them outside Pakistan (see the questions below).
   - `Remote Desktop Users` contains Everyone.
5. **Key logs are gone.**
   - The Security log starts at 15:41 today and the Application log on 16 December at 17:43.
   - The PowerShell Operational log now starts at 20:13 today, because our checks filled it.
   - There is no process-creation auditing, no Sysmon, no Prefetch and no Task Scheduler history.
   - An intruder who escalated on 10 December would have left little that can still be seen.
6. **The 2021 compromise was never cleaned up.** Still present:
   - the deleted `aima` account, whose profile remains;
   - the At1 and At2 tasks;
   - the EternalBlue/DoublePulsar kit in `C:\Windows\Fonts\Mysql`, plus `dl1host.exe` and `WinRing0x64.sys`;
   - hosts-file entries for crypto-mining pools.
7. **The hardware** is a Dell OptiPlex 7010 desktop (BIOS from 2013) with 8 GB of RAM.

## Other activity on 17 December

These need the owner to confirm them:

- **16:57 to 17:01:** full backups of every database were taken through SSMS as Administrator, over remote desktop from 182.184.160.183.
- **17:37 to 18:56:** Administrator remote desktop logons from 149.40.242.143.
- **19:26 to 19:32**, over remote desktop from 182.180.62.223:
  - Windows Update ran: the September 2026 Windows update and the December .NET update (the NemesIIS fix) are installed but wait for a restart.
  - Controlled Folder Access was turned on, with the VisualSVN programs allowed (19:27).
  - A Defender full scan started at 19:29:59 and is still running. It uses about 7 of 8 cores.
  - At 19:30:11, Windows Security's "Restore defaults" reset the firewall. That removed IPBan's block rules and whatever let the branches reach SQL Server. IPBan re-added only its allow-list rule (19:32). No branch has logged in to SQL Server since.

## Rebuild outline

1. **New server.** Build a new VM or server on current Windows Server and patch it fully before it goes online, including the December 2026 .NET update.
   - Block all inbound traffic by default.
   - Serve the web only through the Cloudflare tunnel or a reverse proxy.
   - Allow remote desktop, SQL and WinRM only over a VPN or an allow-list.
2. **Apps from source control**, not copied from this server.
   - Give each app its own pool, and don't let pools write to app folders.
   - Give each app a new explicit `machineKey` and new Data Protection keys.
   - Copy nothing from this server's registry `AutoGenKeys`, `C:\Windows\Temp` or Temporary ASP.NET Files.
3. **SQL Server.**
   - Install a supported version with its latest update.
   - Give each app its own least-privilege login, with no sysadmin.
   - Disable `sa`, and turn off `xp_cmdshell` and ad hoc distributed queries.
   - Keep OLE Automation only while `API_HTTP_Request` needs it; better to move that HTTP call into app code.
   - Restore the databases, then compare procedures, triggers and jobs against source control.
   - Create new logins with new passwords instead of restoring the old ones.
4. **Rotate every secret this server held:**
   - the Administrator and ali passwords;
   - the `sa`, `pps`, `Dev` and `Developers` logins;
   - the CachingServer service account;
   - API keys and mail passwords in config files;
   - the Cloudflare tunnel token;
   - anything else that shares a password with these.
5. **Accounts:** use named accounts with MFA instead of a shared Administrator. Don't grant remote desktop to Everyone.
6. **Logging:** set a larger Security log, process-creation auditing with command lines, PowerShell script-block logging and Sysmon, and send logs off the server.
7. **Evidence:** keep the old disk as evidence, and disconnect the old server once the new one is live.

## Until the rebuild (each needs the owner's go)

- **Restart** to finish the December .NET update and the September Windows update. Windows will still need the October to December updates afterwards.
  - The restart stops the Defender full scan, so start it again afterwards.
  - Check afterwards that the rates feed (CachingServer opening `D:\Rates\ExcelFile\eSignal.xls` in Excel) is back.
- **Replace DefaultAppPool's machine key and Data Protection key.** Users are signed out once.
- **Keep SQL, remote desktop and WinRM closed to the internet.** Give branches SQL access over a VPN or a short allow-list.
- **Clear the attacker files:** copy the two output files and `fsrc.aspx` to the evidence folder, then delete them from `C:\Windows\Temp`.

## Questions for the owner

1. Were the changes from 19:26 to 19:32 yours: updates, Controlled Folder Access, the full scan and the firewall reset?
2. Do you know these remote desktop sources for the Administrator account?

   | Address | Reconnects | Seen |
   |---|---|---|
   | 153.117.35.68 | 27 | 28 Oct to 17 Dec, mostly about 09:30 |
   | 149.40.210.108 | 1 | 29 Oct |
   | 149.40.242.143 | 6 | 3 Dec to 17 Dec, including today 17:37 to 18:56 |
   | 187.53.170.85, 187.52.224.219, 187.53.162.248, 187.52.231.212 | 1 each | 18 Nov, 3, 8 and 15 Dec, each between 09:20 and 10:10 |
   | 154.198.93.245 | 1 | 26 Oct |
   | 192.168.1.147, 192.168.1.148 | 41, 9 | 28 Oct to 19 Nov, 7 to 11 Dec (local network) |

   153.117.x looks Japanese and 187.52/53.x Brazilian; no lookup was run. The rest are Pakistani ISP addresses: 39.x, 182.x, 119.159.x, 175.107.x and 72.255.x.
3. Were the database backups at 16:57 yours, from 182.184.160.183?
4. Who uses the IPBan allow-list addresses 101.33.81.61, 109.204.52.67 and 167.179.44.156?
5. Is the Administrator password the same as, or similar to, the `sa`, `pps` or `Dev` passwords?

## Effects of this assessment

- It wrote no files, changed no settings and stopped no processes.
- **Log side effects:**
  - The PowerShell Operational log was overwritten by our checks' logged script blocks.
  - The Security log gained our SSH logons.
  - SQL's default trace shows sessions named `ir-readonly-check`.
- **Leftover processes:** five of our read-only PowerShell processes are still open on the server: PIDs 16028, 5148, 320, 15264 and 5184. They end at the restart.

## Evidence on the server (left in place)

- `C:\Windows\Temp\o_a5ehys.txt` and `o_bm1wjy.txt`: attacker command output from 10 December, 18:29, owned by DefaultAppPool. The second file holds the pool's encrypted machine key, so treat it as a secret.
- `C:\Windows\Temp\fsrc.aspx` (9,372 bytes, a C# file-manager shell) and `nmsrc.aspx` (empty).
- `C:\Microsoft\Windows\PowerShell\StartupProfileData-NonInteractive`: DefaultAppPool's PowerShell cache.
- `C:\Evidence\2026-12-10-webshell`: the shells moved there during containment.
- IIS logs from `u_ex261209.log` on, Defender history, and the Windows PowerShell log (event 400 back to April 2026).
