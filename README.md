# PPSRates (`LiveExchangeRates`)

Read-only ASP.NET Core (`.NET 11.0`) Web API serving real-time FX exchange rates from SQL Server (`DBRatesLiveApi.dbo.GetLiveRates`) to the `https://pakistancurrency.com/live-display` desktop PWA via Cloudflare Tunnel (`https://live-rates.mk313.com`).

## Endpoints

| Endpoint | Purpose | Caching / Fail-Closed Behavior |
|---|---|---|
| `GET /api/v1/LiveRates/display` | Public live display feed projecting `bid`, `ask`, `bidPkr`, `askPkr`, `ttRate`, `high`, `low`, `open`, `change`, `changePct`, `fetchedAtUtc`, and `dataChangedAtUtc` (ignores query strings; excludes internal `COMMISSION`; trims symbol names) | Served from singleton 2s RAM snapshot; `fetchedAtUtc`-aware `ETag` `304` (never pins stale timestamps on flat markets); `Cache-Control: public, max-age=0, s-maxage=2, must-revalidate`; static `Access-Control-Allow-Origin: https://pakistancurrency.com` (no `Vary: Origin`); **fails closed with `HTTP 503`** when snapshot age > 15s |
| `GET /api/v1/LiveRates/display/stream` | Real-time SSE broadcaster pushing `rates`, `heartbeat`, `stale`, and `config-changed` events to connected TVs | Up to 600 concurrent SSE clients (`Cache-Control: no-cache, no-transform`, `X-Accel-Buffering: no`); automatic client fallback to `/display` polling if unavailable |
| `POST /api/v1/LiveRates/display/config-ping` | Authenticated webhook triggered by CRM saves (`X-Display-Webhook-Secret`) to broadcast `config-changed` over SSE | Zero-polling CRM config delivery; TVs immediately refetch `/data/live-display-config.json` from CDN |
| `GET /api/v1/LiveRates/display/history` | RAM-backed intraday tick history ring buffer (`LiveDisplayHistoryStore`) powering the Live Currency Graph | `Cache-Control: public, max-age=0, s-maxage=10, must-revalidate`; zero SQL queries |
| `GET /health` | Origin liveness & snapshot freshness probe | `Cache-Control: no-store`; `200` when snapshot age ≤ 15s, `503` when degraded/initializing |
| `GET /api/v1/LiveRates` | Internal/legacy raw SP endpoint (blocked externally by Cloudflare WAF on `live-rates.mk313.com`) | Executes `GetLiveRates` with validated parameter names |

## Architecture & Security Hardening

- **Fixed SQL load (0.5 QPS):** `LiveDisplayRefreshService` (`BackgroundService`) + `LiveDisplaySnapshotStore` (`SemaphoreSlim` single-flight) refreshes `GetLiveRates` every 2 seconds on loopback `127.0.0.1`, swapping an immutable pre-serialized JSON snapshot in RAM. Concurrent display polls never stampede SQL Server.
- **Honest freshness timestamps:** On SQL errors, `fetchedAtUtc` is preserved (never overwritten with `DateTime.UtcNow`) so downstream displays fail closed into their Liquid Glass offline shield after 15 seconds.
- **Tunnel-safe middleware order (`Program.cs`):** `UseForwardedHeaders` (loopback only) → static single-origin CORS (`https://pakistancurrency.com`, no `Vary: Origin`, handles `OPTIONS` 204) → `ExceptionHandlingMiddleware` → per-IP `RateLimiter` (`CF-Connecting-IP`, 300 req/min) → controllers & `/health`. `UseHttpsRedirection` is disabled behind Cloudflare Tunnel (`LiveDisplay:DisableHttpsRedirection = true`).
- **Secret hygiene:** `appsettings.json` contains placeholders only. Production SQL credentials live strictly in host-local `C:\inetpub\wwwroot\LiveExchangeRates\appsettings.Production.json` (gitignored, ACLs locked to `SYSTEM`, `Administrators`, `IIS AppPool\LiveExchangeRates`, using `Server=127.0.0.1;...;ApplicationIntent=ReadOnly;Connect Timeout=5;`).

## Local Development & Tests

```powershell
dotnet test
dotnet run --project LiveExchangeRates/LiveExchangeRates.csproj
```

## Production Deployment (`115.186.173.210` / `intelserver-wan`)

1. Publish self-contained `win-x64` (`.NET 11.0` bundled — server only has `.NET 8.0` installed):
   ```powershell
   dotnet publish LiveExchangeRates/LiveExchangeRates.csproj -c Release -r win-x64 --self-contained true -o ./publish
   ```
2. Stop AppPool `LiveExchangeRates`, sync `./publish` to `C:\inetpub\wwwroot\LiveExchangeRates` (preserving host-local `appsettings.Production.json`), and start AppPool (`AlwaysRunning`, `idleTimeout=0`, `preloadEnabled=true`, 04:00 daily recycle).
3. Tunnel service: Windows service `cloudflared` (Automatic) runs tunnel **`pce-live-rates`** (`--token-file C:\ProgramData\cloudflared\live-rates.token --protocol http2`) exposing `https://live-rates.mk313.com` → `http://127.0.0.1:8085` (WAN port `8085` closed).
4. Verify:
   ```powershell
   curl.exe -sI https://live-rates.mk313.com/health
   curl.exe -sI "https://live-rates.mk313.com/api/v1/LiveRates/display?bust=1"
   curl.exe -sI "https://live-rates.mk313.com/api/v1/LiveRates/display?bust=2"  # cf-cache-status: HIT
   curl.exe -sI https://live-rates.mk313.com/api/v1/LiveRates                  # 403 Forbidden (WAF)
   ```
