# Audit: `PPSEsigSevNewRatesByAtizaz` (eSignal / CachingServer / Excel)

- **Date:** 2026-12-18
- **Server:** `WIN-KHUGUKTNISD` (`115.186.173.210`)
- **Scope:** `PPSEsigSevNewRatesByAtizaz` Windows service, eSignal `winros.exe`, `EXCEL.EXE`, Windows Event Logs, and RDP logs
- **Status:** Audit only — no server changes applied

---

## 1. Service & Process Inventory

- **Windows Service:** `PPSEsigSevNewRatesByAtizaz` (`Automatic`, `Running`)
- **Executable:** `C:\Program Files (x86)\diyatech\SetupForCachingServer\CachingServer.exe` (`20,480` bytes, compiled `2013-03-12`, Copyright `diyatech 2008`)
- **Configuration:** `C:\Program Files (x86)\diyatech\SetupForCachingServer\CachingServer.exe.config`
  - Launches `C:\Program Files (x86)\eSignal\winros.exe` and `C:\Program Files\Microsoft Office\root\Office16\EXCEL.EXE` with `D:\Rates\ExcelFile\eSignal.xls`
  - Sets `ErrorFile="D:\Rates\Bugs\"` (note: unused by the compiled binary; see Section 3)
- **Managed Child Processes (all running in Windows Session 0):**
  - `winros.exe` (eSignal Data Manager) — listens on `0.0.0.0:2189` and maintains established TCP feeds to `216.221.222.43:2189` and `216.221.222.37:2190`
  - `EXCEL.EXE` (`Office 16`) — opens `D:\Rates\ExcelFile\eSignal.xls`
- **Post-Reboot Health (verified 2026-12-18 ~01:55–02:02 PKT):**
  - `CachingServer.exe` (`PID 4536`, started `2026-12-17 11:33:17 PM`): `1.45s` CPU, `22.9 MB` RAM, `3` threads
  - `winros.exe` (`PID 6348`, started `2026-12-17 11:33:20 PM`): `99.4s` CPU, `20.8 MB` RAM, active CPU delta (`0.0625s` over `2s`)
  - `EXCEL.EXE` (`PID 6696`, started `2026-12-17 11:33:49 PM`): `1,060.9s` CPU, `144.6 MB` RAM, active CPU delta (`0.3906s` over `2s`)

---

## 2. Windows Event Log & Restart History (Dec 7–17, 2026)

- **Errors, Crashes, or Timeouts:** **0** found across the entire System log (Event IDs `7000, 7001, 7009, 7011, 7022, 7023, 7024, 7031, 7034`) and Application log (`Level 1–3`, last 5,000 events) for `PPSEsigSevNewRatesByAtizaz`, `CachingServer.exe`, `winros.exe`, `eSignal`, or `EXCEL.EXE`.
- **Custom Error Folder (`D:\Rates\Bugs\`):** Empty (`0` files).
- **Scheduled Tasks:** **No Scheduled Task** exists to restart the service.
- **System Event Log (`Event ID 7036`):** Shows clean ~32-second stop/start cycles almost every morning (between `9:20 AM` and `10:25 AM`):
  - **Dec 17:** `9:34 AM` *(plus `11:32 PM` server reboot)*
  - **Dec 16:** `9:46 AM`
  - **Dec 15:** `10:02 AM`
  - **Dec 14:** `10:18 AM`, `9:24 PM`
  - **Dec 12:** **4 restarts in 6 minutes** (`7:58 AM`, `8:01 AM`, `8:02 AM`, `8:03 AM`)
  - **Dec 11:** `10:09 AM`
  - **Dec 10:** `9:38 AM`, `12:52 PM`
  - **Dec 8:** `9:23 AM`
  - **Dec 7:** `10:25 AM`
- **RDP Session Logs (`Microsoft-Windows-TerminalServices-LocalSessionManager/Operational`):** Confirm these restarts are **manual restarts by `Administrator`**:
  - **Dec 17:** RDP logon from `153.117.35.68` at `9:33:54 AM` → service restarted at `9:34:06 AM` → disconnected at `9:34:08 AM`.
  - **Dec 12:** RDP logon from `182.182.197.253` at `7:58:47 AM` → 4 restarts (`7:58–8:03 AM`) → disconnected at `8:05:25 AM`.

---

## 3. Root Causes of Silent Stalls

1. **No health check or watchdog inside `CachingServer.exe`**
   - Reflection/string inspection shows the binary only implements `OnStart`, `OnStop`, and `removeProcess`. It launches `winros.exe`, sleeps ~30 seconds, launches `EXCEL.EXE`, and then idles indefinitely. Windows continues to report the service as `Running` even when `winros.exe` or `EXCEL.EXE` stalls.
2. **Headless Session 0 desktop `EXCEL.EXE`**
   - Both `winros.exe` and `EXCEL.EXE` run in non-interactive Session 0. Any modal Excel prompt (e.g., Document Recovery, link update prompt, macro/SQL error) freezes Excel invisibly until the service is restarted.
3. **Overnight eSignal disconnect → stale Excel DDE link**
   - When `winros.exe` reconnects after an overnight eSignal reset or brief WAN blip, legacy DDE links inside `D:\Rates\ExcelFile\eSignal.xls` often fail to resume updating until Excel is restarted.
4. **Port `2189` collision (`WSAEADDRINUSE` / `10048`)**
   - `C:\Program Files (x86)\eSignal\WINROS.LOG` records repeated `CreateSocketLastError = 10048` and `OpenListen failed : -1` errors. If a prior `winros.exe` has not fully released port `2189` before the new instance starts, `winros.exe` silently fails to bind its local listener, requiring multiple restarts in a row (e.g., Dec 12).
5. **Hardcoded error file paths**
   - Despite `ErrorFile="D:\Rates\Bugs\"` in `CachingServer.exe.config`, the compiled binary hardcodes `E:\Rates\ex1.txt` and `E:\Rates\exKilling.txt` and does not write to Windows Event Viewer, so failures go unlogged.

---

## 4. Recommended Future Options (No Action Taken Now)

- **Short-term (low risk):** Add a scheduled DB-freshness watchdog that checks the latest rate timestamp in `DBRatesLiveApi` during market hours, cleanly terminates any orphaned `EXCEL.EXE` / `winros.exe`, waits for port `2189` release, restarts `PPSEsigSevNewRatesByAtizaz`, and logs stall/recovery events to Windows Event Log.
- **Long-term:** Replace the 2013 Session-0 Excel/DDE bridge (`eSignal.xls`) with a direct feed ingestion worker in `PPSRates` writing directly to SQL Server with automatic reconnection and health telemetry.
