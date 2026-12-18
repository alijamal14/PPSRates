using System.Net.Http.Json;
using System.Text.Json.Serialization;
using LiveExchangeRates.Models.Configuration;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Services.Auth;

public sealed class CloudflareTurnstileVerifier : ICloudflareTurnstileVerifier
{
    private readonly HttpClient _httpClient;
    private readonly LiveDisplayOptions _options;
    private readonly ILogger<CloudflareTurnstileVerifier> _logger;

    public CloudflareTurnstileVerifier(
        HttpClient httpClient,
        IOptions<LiveDisplayOptions> options,
        ILogger<CloudflareTurnstileVerifier> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<bool> VerifyAsync(
        string? token,
        string? clientIp,
        string? expectedAction = null,
        CancellationToken cancellationToken = default)
    {
        if (!_options.TurnstileEnabled)
            return true;

        if (string.IsNullOrWhiteSpace(_options.TurnstileSecretKey))
        {
            _logger.LogWarning("Turnstile is enabled but TurnstileSecretKey is not configured; skipping verify.");
            return true;
        }

        if (string.IsNullOrWhiteSpace(token) || token.Length > 2048)
            return false;

        try
        {
            using var content = new FormUrlEncodedContent(BuildForm(token, clientIp));
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://challenges.cloudflare.com/turnstile/v0/siteverify")
            {
                Content = content
            };

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Turnstile siteverify returned HTTP {StatusCode}", (int)response.StatusCode);
                return false;
            }

            TurnstileSiteVerifyResponse? payload;
            try
            {
                payload = await response.Content.ReadFromJsonAsync<TurnstileSiteVerifyResponse>(cancellationToken);
            }
            catch (System.Text.Json.JsonException ex)
            {
                _logger.LogWarning(ex, "Turnstile siteverify returned invalid JSON for {ClientIp}", clientIp ?? "unknown");
                return false;
            }

            if (payload?.Success != true)
            {
                _logger.LogWarning(
                    "Turnstile verification failed for {ClientIp}: {Errors}",
                    clientIp ?? "unknown",
                    payload?.ErrorCodes is { Length: > 0 } codes ? string.Join(", ", codes) : "unknown");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedAction) &&
                !string.Equals(payload.Action, expectedAction, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Turnstile action mismatch for {ClientIp}: expected {Expected}, got {Actual}",
                    clientIp ?? "unknown",
                    expectedAction,
                    payload.Action ?? "(null)");
                return false;
            }

            var allowedHosts = _options.TurnstileHostnames;
            if (allowedHosts is { Length: > 0 })
            {
                var hostname = payload.Hostname?.Trim() ?? string.Empty;
                if (!allowedHosts.Any(h => string.Equals(h.Trim(), hostname, StringComparison.OrdinalIgnoreCase)))
                {
                    _logger.LogWarning(
                        "Turnstile hostname rejected for {ClientIp}: {Hostname}",
                        clientIp ?? "unknown",
                        hostname);
                    return false;
                }
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Turnstile siteverify request failed for {ClientIp}", clientIp ?? "unknown");
            return false;
        }
    }

    private Dictionary<string, string> BuildForm(string token, string? clientIp)
    {
        var form = new Dictionary<string, string>
        {
            ["secret"] = _options.TurnstileSecretKey ?? string.Empty,
            ["response"] = token
        };

        if (!string.IsNullOrWhiteSpace(clientIp) &&
            !string.Equals(clientIp, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            form["remoteip"] = clientIp;
        }

        return form;
    }

    private sealed class TurnstileSiteVerifyResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("error-codes")]
        public string[]? ErrorCodes { get; set; }

        [JsonPropertyName("action")]
        public string? Action { get; set; }

        [JsonPropertyName("hostname")]
        public string? Hostname { get; set; }
    }
}
