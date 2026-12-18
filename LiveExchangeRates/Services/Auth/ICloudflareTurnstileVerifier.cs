namespace LiveExchangeRates.Services.Auth;

public interface ICloudflareTurnstileVerifier
{
    /// <summary>
    /// Verifies a Turnstile response token. When Turnstile is disabled or the secret is missing, returns true (fail-open for ops).
    /// When enabled with a secret, requires success from siteverify and optional action/hostname match.
    /// </summary>
    Task<bool> VerifyAsync(
        string? token,
        string? clientIp,
        string? expectedAction = null,
        CancellationToken cancellationToken = default);
}
