param(
    [string]$OriginBase = 'https://live-rates.mk313.com',
    [string]$PortalBase = 'https://pakistancurrency.com'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http

$handler = New-Object System.Net.Http.HttpClientHandler
$handler.AllowAutoRedirect = $false
$client = New-Object System.Net.Http.HttpClient($handler)
$client.Timeout = [TimeSpan]::FromSeconds(15)

try {
    Write-Host "=== 1. Origin Health ($OriginBase/health) ===" -ForegroundColor Cyan
    $healthRes = $client.GetAsync("$OriginBase/health").GetAwaiter().GetResult()
    $healthJson = $healthRes.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    Write-Output "HTTP $([int]$healthRes.StatusCode) -> $healthJson"
    if ([int]$healthRes.StatusCode -ne 200) { throw 'Origin health check did not return HTTP 200.' }
    $healthError = ($healthJson | ConvertFrom-Json).lastError
    if ($healthError) { Write-Warning "Health is OK but reports lastError: $healthError" }

    Write-Host "=== 2. Portal Pages ($PortalBase/PPS/eZForex/rates*) ===" -ForegroundColor Cyan
    foreach ($path in @('/PPS/eZForex/rates', '/PPS/eZForex/rates/tv', '/PPS/eZForex/rates/admin')) {
        $res = $client.GetAsync("$PortalBase$path").GetAwaiter().GetResult()
        $html = $res.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $hasNoIndex = $html -match 'noindex'
        $hasR2 = $html -match 'live-config\.mk313\.com'
        Write-Output "$path -> HTTP $([int]$res.StatusCode) | noindex=$hasNoIndex | hasR2Url=$hasR2"
        if ([int]$res.StatusCode -ne 200 -or $hasR2) { throw "Page check failed for $path" }
    }
    foreach ($legacy in @('/rates', '/rates/tv', '/rates/admin')) {
        $legRes = $client.GetAsync("$PortalBase$legacy").GetAwaiter().GetResult()
        $loc = $legRes.Headers.Location
        Write-Output "$legacy (redirect) -> HTTP $([int]$legRes.StatusCode) | Location=$loc"
        if ([int]$legRes.StatusCode -ne 301 -or "$loc" -ne "/PPS/eZForex$legacy") {
            throw "Expected HTTP 301 -> /PPS/eZForex$legacy for $legacy (got $([int]$legRes.StatusCode) -> $loc)"
        }
    }
    foreach ($retired in @('/live-display', '/display')) {
        $retRes = $client.GetAsync("$PortalBase$retired").GetAwaiter().GetResult()
        Write-Output "$retired (retired) -> HTTP $([int]$retRes.StatusCode)"
        if ([int]$retRes.StatusCode -ne 410) { throw "Expected HTTP 410 for retired route $retired" }
    }

    Write-Host "=== 3. Same-Origin Auth & Settings Proxy ($PortalBase/PPS/eZForex/rates/api/*) ===" -ForegroundColor Cyan
    $meRes = $client.GetAsync("$PortalBase/PPS/eZForex/rates/api/auth/me").GetAwaiter().GetResult()
    Write-Output "/PPS/eZForex/rates/api/auth/me -> HTTP $([int]$meRes.StatusCode) | CacheControl=$($meRes.Headers.CacheControl)"
    if ([int]$meRes.StatusCode -ne 401) { throw 'Expected HTTP 401 for unauthenticated /PPS/eZForex/rates/api/auth/me.' }

    $legacyMeRes = $client.GetAsync("$PortalBase/rates/api/auth/me").GetAwaiter().GetResult()
    Write-Output "/rates/api/auth/me (legacy proxy) -> HTTP $([int]$legacyMeRes.StatusCode)"
    if ([int]$legacyMeRes.StatusCode -ne 401) { throw 'Expected HTTP 401 for legacy /rates/api/auth/me proxy.' }

    $cookieReq = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, "$PortalBase/PPS/eZForex/rates/api/auth/me")
    $cookieReq.Headers.Add('Cookie', 'pps_session=verify-prod-invalid-session-token')
    $cookieMeRes = $client.SendAsync($cookieReq).GetAwaiter().GetResult()
    Write-Output "/PPS/eZForex/rates/api/auth/me (with cookie) -> HTTP $([int]$cookieMeRes.StatusCode)"
    if ([int]$cookieMeRes.StatusCode -ne 401) { throw 'Expected HTTP 401 for invalid session cookie on /PPS/eZForex/rates/api/auth/me (502 indicates missing auth SQL migration).' }

    $me = $meRes.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
    if ($me.authRequired -isnot [bool]) { throw 'Missing authentication policy in /auth/me.' }
    $dsRes = $client.GetAsync("$PortalBase/PPS/eZForex/rates/api/display-settings").GetAwaiter().GetResult()
    Write-Output "/PPS/eZForex/rates/api/display-settings -> HTTP $([int]$dsRes.StatusCode)"
    if ([int]$dsRes.StatusCode -ne 401) { throw 'Expected HTTP 401 for anonymous settings access.' }

    $sessRes = $client.GetAsync("$PortalBase/PPS/eZForex/rates/api/auth/sessions").GetAwaiter().GetResult()
    Write-Output "/PPS/eZForex/rates/api/auth/sessions -> HTTP $([int]$sessRes.StatusCode)"
    if ([int]$sessRes.StatusCode -ne 401) { throw 'Expected HTTP 401 for anonymous /auth/sessions.' }

    $secRes = $client.GetAsync("$PortalBase/PPS/eZForex/rates/api/admin/security-overview").GetAwaiter().GetResult()
    Write-Output "/PPS/eZForex/rates/api/admin/security-overview -> HTTP $([int]$secRes.StatusCode)"
    if ([int]$secRes.StatusCode -notin @(401, 403)) { throw 'Expected HTTP 401 or 403 for anonymous /admin/security-overview.' }

    $permRes = $client.GetAsync("$PortalBase/PPS/eZForex/rates/api/admin/permissions").GetAwaiter().GetResult()
    Write-Output "/PPS/eZForex/rates/api/admin/permissions -> HTTP $([int]$permRes.StatusCode)"
    if ([int]$permRes.StatusCode -ne 401) { throw 'Expected HTTP 401 for anonymous /admin/permissions.' }

    foreach ($z in @(1, 2)) {
        $zr = $client.GetAsync("$PortalBase/PPS/eZForex/rates/api/LiveRates/display/zones/$z").GetAwaiter().GetResult()
        if ($me.authRequired) {
            if ([int]$zr.StatusCode -ne 401) { throw "Expected HTTP 401 for anonymous zone $z access." }
            Write-Output "Zone $z requires authentication. Verify pricing on a paired screen."
            continue
        }
        $zObj = $zr.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        $usd = $zObj.rates | Where-Object { $_.symbol -eq 'USD' } | Select-Object -First 1
        Write-Output "/PPS/eZForex/rates/api/LiveRates/display/zones/$z -> HTTP $([int]$zr.StatusCode) | count=$($zObj.rates.Count) | USD BID=$($usd.bidPkr) ASK=$($usd.askPkr)"
        if ([int]$zr.StatusCode -ne 200 -or -not $zObj.success -or $zObj.rates.Count -eq 0) {
            throw "Zone $z live feed check failed."
        }
    }

    Write-Host 'All production verification checks passed.' -ForegroundColor Green
}
finally {
    $client.Dispose()
}
