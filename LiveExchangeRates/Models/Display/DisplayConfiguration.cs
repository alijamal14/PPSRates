using System.Text.Json.Nodes;
using LiveExchangeRates.Models.Auth;

namespace LiveExchangeRates.Models.Display;

public static class DisplayConfiguration
{
    // Rows arrive in increasing specificity. Lists are ordered, atomic settings.
    public static DisplaySettingsRecord? Resolve(IEnumerable<DisplaySettingsRecord> ordered)
    {
        var config = new JsonObject();
        DisplaySettingsRecord? last = null;
        DisplaySettingsRecord? newest = null;
        foreach (var row in ordered)
        {
            if (last is null && row.ScopeType != "GLOBAL") return null;
            Merge(config, JsonNode.Parse(row.ConfigJson)!.AsObject());
            last = row;
            if (newest is null || row.RowVersion.AsSpan().SequenceCompareTo(newest.RowVersion) > 0)
                newest = row;
        }
        return last is null ? null : last with {
            ConfigJson = config.ToJsonString(), Revision = newest!.Revision,
            RowVersion = newest.RowVersion, UpdatedAtUtc = newest.UpdatedAtUtc
        };
    }

    private static void Merge(JsonObject result, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is JsonObject nested && result[key] is JsonObject existing) Merge(existing, nested);
            else result[key] = value?.DeepClone();
        }
    }

    private static readonly Dictionary<string, (int Min, int Max)> Ranges = new()
    {
        ["compactRowsPerPage"] = (4,10), ["compactPageSeconds"] = (5,30),
        ["compactSpotlightEveryCycles"] = (0,5), ["compactSpotlightSeconds"] = (4,15),
        ["globeQrSpotlightSeconds"] = (7,60), ["graphRotateSeconds"] = (5,60),
        ["decimalPlaces"] = (2,6), ["pctDecimalPlaces"] = (2,6),
        ["pollIntervalSeconds"] = (2,60), ["changeFadeSeconds"] = (10,300),
        ["feedStallSeconds"] = (30,1800), ["stallTempRevealSeconds"] = (60,180),
        ["announcementRotateSeconds"] = (4,60)
    };

    private static readonly HashSet<string> Flags = [
        "autoHideEmptyTt","showTicker","showSidePanel","showGlobe","graphRotateEnabled",
        "graphShowAskLine","showFeedbackQr","showChanges","showDayRange","weekendSlowPoll",
        "enableFeedStallShield","stallShieldWeekdaysOnly","enableStallShieldSaturday",
        "enableStallShieldSunday","autoRefreshOnRelease","showVersionBadge"
    ];

    // Animated background styles shared by the whole board and the rates table.
    // Keep in step with BACKDROP_STYLES in pakistancurrency/src/lib/live-display-config.ts.
    private static readonly HashSet<string> BackgroundStyles = [
        "aurora", "notes-fall", "notes-fly", "symbols", "coins", "gold-dust", "marble",
        "silk", "lattice", "waves", "orbs", "rays", "stars", "contours"
    ];

    private static readonly string[] CoreGlobeLayers = [
        "showBoxes", "showRates", "showTimes", "showMaps", "showFlags", "showLines", "showSunlight"
    ];

    public static string? Validate(string json, bool global)
    {
        if (json.Length > 100_000 || JsonNode.Parse(json) is not JsonObject obj)
            return "Expected a display settings object under 100,000 characters.";
        if (global)
        {
            string[] required = ["displayProfile", "columnsByProfile", "symbolOrder", "announcements",
                "graphRotateSymbols", "graphDefaultSymbol", "sideVisualMode", "globeOptions",
                "tickerFooterText", "ppsSupportPhones"];
            var missing = required.Concat(Flags).Concat(Ranges.Keys).FirstOrDefault(k => !obj.ContainsKey(k));
            if (missing is not null) return $"Global configuration is missing {missing}.";
            if (obj["columnsByProfile"] is not JsonObject { Count: 3 } ||
                obj["globeOptions"] is not JsonObject globeObj ||
                !CoreGlobeLayers.All(globeObj.ContainsKey))
                return "Include all three screen layouts and all globe layers.";
        }
        foreach (var (key, value) in obj)
        {
            var valid = key switch {
                "defaultZoneId" => value is null || Integer(value, 1, int.MaxValue),
                "updatedAt" => value is null || Text(value, 64),
                "performanceProfile" => value?.ToString() is "auto" or "premium" or "balanced" or "video" or "eco",
                "motionStyle" => value?.ToString() is "full" or "subtle" or "reduced",
                "rateAnimation" => value?.ToString() is "current" or "running" or "rolling" or "slot" or "flip"
                    or "pop" or "ticker-slide" or "decode" or "blur" or "fade" or "none",
                "rateHighlight" => value?.ToString() is "pill" or "flash" or "sweep" or "glow" or "row"
                    or "underline" or "none",
                "pageTransition" => value?.ToString() is "folio" or "slide" or "vertical" or "fade" or "zoom"
                    or "cascade" or "curtain" or "none",
                "cardTransition" => value?.ToString() is "glide" or "slide" or "fade" or "zoom" or "flip"
                    or "blur" or "none",
                "animationSpeed" => value?.ToString() is "snappy" or "normal" or "smooth",
                "boardBackground" => value is not null && (value.ToString() is "none" || BackgroundStyles.Contains(value.ToString())),
                "tableBackground" => value is not null && (value.ToString() is "glass" || BackgroundStyles.Contains(value.ToString())),
                "backgroundPalette" => value?.ToString() is "emerald" or "ocean" or "gold" or "violet" or "graphite",
                "backgroundIntensity" => value?.ToString() is "soft" or "medium" or "vivid",
                "tickerSpeed" => Integer(value, 40, 250),
                "displayProfile" => value?.ToString() is "compact24" or "compact32" or "standard",
                "sideVisualMode" => value?.ToString() is "graph" or "globe" or "both",
                "theme" => value?.ToString() is "light" or "dark" or "dynamic" or "system",
                "dynamicLightStart" or "dynamicLightEnd" => value is JsonValue hv && hv.TryGetValue<string>(out var hhmm)
                    && System.Text.RegularExpressions.Regex.IsMatch(hhmm, "^([01][0-9]|2[0-3]):[0-5][0-9]$"),
                "tickerFooterText" => Text(value, 240),
                "ppsSupportPhones" => Text(value, 120),
                "showFooterCredit" => Boolean(value),
                "showPauseButton" or "showRefreshButton" or "showInstallButton" => Boolean(value),
                "showZoneName" or "showLocationName" => Boolean(value),
                "footerCreditText" => Text(value, 80),
                "footerCreditPhone" => value is JsonValue pv && pv.TryGetValue<string>(out var phone) && phone.Length <= 40,
                "softwareName" => value is null || (value is JsonValue snv && snv.TryGetValue<string>(out var sn) && sn.Length <= 40),
                "softwareSubtitle" => value is null || (value is JsonValue ssv && ssv.TryGetValue<string>(out var ss) && ss.Length <= 40),
                "softwareMaker" => value is null || (value is JsonValue smv && smv.TryGetValue<string>(out var sm) && sm.Length <= 24),
                "softwareLogoUrl" => SoftwareLogoUrl(value),
                "graphDefaultSymbol" => Symbol(value),
                "symbolOrder" or "graphRotateSymbols" => value is JsonArray symbols &&
                    symbols.All(Symbol) && symbols.Select(s => s!.ToString()).Distinct().Count() == symbols.Count,
                "announcements" => value is JsonArray slides && slides.Count <= 20 &&
                    slides.All(s => s is JsonObject && Text(s["title"], 80) && Text(s["id"], 32)
                        && s["body"] is JsonValue body && body.TryGetValue<string>(out var content) && content.Length <= 480
                        && Boolean(s["active"]) && (s["kicker"] is null || Text(s["kicker"], 48))
                        && (s["align"] is null || s["align"]?.ToString() is "left" or "center" or "right")
                        && (s["scale"] is null || s["scale"]?.ToString() is "sm" or "md" or "lg")
                        && s["icon"]?.ToString() is "clock" or "phone" or "whatsapp" or "id-card" or "calendar" or "shield" or "megaphone" or "sparkles")
                    && slides.Select(s => s!["id"]!.ToString()).Distinct().Count() == slides.Count,
                "globeOptions" => value is JsonObject layers && layers.All(l =>
                    l.Key is "showBoxes" or "showRates" or "showTimes" or "showMaps" or "showFlags" or "showLines" or "showSunlight"
                        or "showBid" or "showAsk" or "showTt" or "showRateLabels"
                    && Boolean(l.Value)),
                "tickerOptions" => value is JsonObject tickerOpts && tickerOpts.All(t =>
                    t.Key is "showFlag" or "showBid" or "showAsk" or "showTt" or "showChange" or "showFooterText"
                    && Boolean(t.Value)),
                "graphOptions" => value is JsonObject graphOpts && graphOpts.All(g =>
                    g.Key is "showBid" or "showChange" or "showFirst" or "showLow" or "showHigh" or "showAsk"
                    && Boolean(g.Value)),
                "attributeLabels" => value is JsonObject attrLabels && attrLabels.All(a =>
                    a.Key is "currency" or "localTime" or "bid" or "ask" or "tt" or "openDay" or "dayRange"
                        or "graphFirst" or "graphLow" or "graphHigh"
                    && Text(a.Value, 28)),
                "columnsByProfile" => value is JsonObject profiles && profiles.All(p =>
                    p.Key is "compact24" or "compact32" or "standard" && p.Value is JsonArray cols &&
                    cols.Count is > 0 and <= 7 && cols.All(c => c is JsonObject &&
                    c["key"]?.ToString() is "currency" or "bid" or "ask" or "tt" or "openDay" or "dayRange" or "localTime"
                    && Boolean(c["visible"]) && Text(c["label"], 28)) &&
                    cols.Any(c => c!["visible"]!.GetValue<bool>()) &&
                    cols.Select(c => c!["key"]!.ToString()).Distinct().Count() == cols.Count),
                _ when Flags.Contains(key) => Boolean(value),
                _ when Ranges.TryGetValue(key, out var range) => Integer(value, range.Min, range.Max),
                _ => false
            };
            if (!valid) return $"Invalid display setting: {key}.";
        }
        return null;
    }

    private static bool Symbol(JsonNode? n) => Text(n, 8) && n!.ToString().Length >= 2 &&
        n.ToString().All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9');
    private static bool Text(JsonNode? n, int max) => n is JsonValue v &&
        v.TryGetValue<string>(out var t) && !string.IsNullOrWhiteSpace(t) && t.Length <= max;
    private static bool Integer(JsonNode? n, int min, int max) => n is JsonValue v &&
        v.TryGetValue<int>(out var i) && i >= min && i <= max;
    private static bool Boolean(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out _);

    private static bool SoftwareLogoUrl(JsonNode? n)
    {
        if (n is null) return true;
        if (n is not JsonValue v || !v.TryGetValue<string>(out var raw)) return false;
        var s = raw.Trim();
        if (s.Length == 0) return true;
        if (s.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            if (s.Length > 65_000) return false;
            return s.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("data:image/webp;base64,", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("data:image/svg+xml;base64,", StringComparison.OrdinalIgnoreCase);
        }
        if (s.Length > 500) return false;
        if (s.StartsWith('/') && !s.StartsWith("//", StringComparison.Ordinal)) return true;
        return Uri.TryCreate(s, UriKind.Absolute, out var uri)
            && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }
}
