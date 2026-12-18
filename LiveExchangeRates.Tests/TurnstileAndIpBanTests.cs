using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Services.Auth;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LiveExchangeRates.Tests;

public sealed class TurnstileAndIpBanTests
{
    [Fact]
    public async Task TurnstileVerifier_FailOpen_WhenDisabled()
    {
        var verifier = CreateVerifier(new LiveDisplayOptions { TurnstileEnabled = false, TurnstileSecretKey = "secret" }, HttpStatusCode.OK, """{"success":false}""");
        Assert.True(await verifier.VerifyAsync(null, "1.2.3.4", "rates-login"));
    }

    [Fact]
    public async Task TurnstileVerifier_FailOpen_WhenSecretMissing()
    {
        var verifier = CreateVerifier(new LiveDisplayOptions { TurnstileEnabled = true, TurnstileSecretKey = "" }, HttpStatusCode.OK, """{"success":false}""");
        Assert.True(await verifier.VerifyAsync("token", "1.2.3.4", "rates-login"));
    }

    [Fact]
    public async Task TurnstileVerifier_RejectsEmptyToken_WhenEnabled()
    {
        var verifier = CreateVerifier(new LiveDisplayOptions
        {
            TurnstileEnabled = true,
            TurnstileSecretKey = "secret",
            TurnstileHostnames = []
        }, HttpStatusCode.OK, """{"success":true,"action":"rates-login","hostname":"pakistancurrency.com"}""");
        Assert.False(await verifier.VerifyAsync("", "1.2.3.4", "rates-login"));
        Assert.False(await verifier.VerifyAsync(null, "1.2.3.4", "rates-login"));
    }

    [Fact]
    public async Task TurnstileVerifier_AcceptsValidPayload_AndRejectsActionMismatch()
    {
        var opts = new LiveDisplayOptions
        {
            TurnstileEnabled = true,
            TurnstileSecretKey = "secret",
            TurnstileHostnames = ["pakistancurrency.com"]
        };
        var ok = CreateVerifier(opts, HttpStatusCode.OK, """{"success":true,"action":"rates-login","hostname":"pakistancurrency.com"}""");
        Assert.True(await ok.VerifyAsync("good-token", "1.2.3.4", "rates-login"));

        var badAction = CreateVerifier(opts, HttpStatusCode.OK, """{"success":true,"action":"other","hostname":"pakistancurrency.com"}""");
        Assert.False(await badAction.VerifyAsync("good-token", "1.2.3.4", "rates-login"));
    }

    [Fact]
    public async Task TurnstileVerifier_RejectsDisallowedHostname()
    {
        var verifier = CreateVerifier(new LiveDisplayOptions
        {
            TurnstileEnabled = true,
            TurnstileSecretKey = "secret",
            TurnstileHostnames = ["pakistancurrency.com"]
        }, HttpStatusCode.OK, """{"success":true,"action":"rates-login","hostname":"evil.example"}""");
        Assert.False(await verifier.VerifyAsync("good-token", "1.2.3.4", "rates-login"));
    }

    [Fact]
    public void IpBanStatus_DefaultsNotBanned()
    {
        var status = new IpBanStatus(false, null);
        Assert.False(status.IsBanned);
        Assert.Null(status.RetryAfter);
        Assert.Equal(0, status.FailedAttemptCount);
    }

    [Fact]
    public void LiveDisplayOptions_IpBanAndTurnstileDefaults()
    {
        var opts = new LiveDisplayOptions();
        Assert.False(opts.TurnstileEnabled);
        Assert.True(opts.IpBanEnabled);
        Assert.Equal(5, opts.IpBanMaxFailedAttempts);
        Assert.Equal(15, opts.IpBanAttemptWindowMinutes);
        Assert.Equal(60, opts.IpBanDurationMinutes);
        Assert.Contains("pakistancurrency.com", opts.TurnstileHostnames);
    }

    private static CloudflareTurnstileVerifier CreateVerifier(
        LiveDisplayOptions options,
        HttpStatusCode status,
        string body)
    {
        var handler = new StubHttpHandler(status, body);
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        return new CloudflareTurnstileVerifier(
            client,
            Options.Create(options),
            NullLogger<CloudflareTurnstileVerifier>.Instance);
    }

    private sealed class StubHttpHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        }
    }
}
