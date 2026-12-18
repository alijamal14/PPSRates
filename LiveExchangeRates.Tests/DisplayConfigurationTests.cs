using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Models.Display;
using System.Text.Json.Nodes;
using Xunit;

public class DisplayConfigurationTests
{
    static DisplaySettingsRecord Layer(string name, byte version, string json) =>
        new(1, name, 0, $"r{version}", json, DateTime.UtcNow, [version]);

    [Fact]
    public void MergesLayersAndReplacesArraysWithoutLosingParentRevision()
    {
        var row = DisplayConfiguration.Resolve([
            Layer("GLOBAL", 3, """{"globeOptions":{"showTimes":true,"showMaps":true},"symbolOrder":["EUR"]}"""),
            Layer("ZONE", 1, """{"globeOptions":{"showTimes":false},"symbolOrder":["AED","PKR"]}"""),
            Layer("LOCATION", 2, """{"symbolOrder":[]}""")
        ])!;
        var obj = JsonNode.Parse(row.ConfigJson)!;
        Assert.False(obj["globeOptions"]!["showTimes"]!.GetValue<bool>());
        Assert.True(obj["globeOptions"]!["showMaps"]!.GetValue<bool>());
        Assert.Empty(obj["symbolOrder"]!.AsArray());
        Assert.Equal("r3", row.Revision);
    }

    [Theory]
    [InlineData("""{"pollIntervalSeconds":0}""")]
    [InlineData("""{"performanceProfile":"invalid"}""")]
    [InlineData("""{"symbolOrder":["EUR","EUR"]}""")]
    [InlineData("""{"globeOptions":{"showTimes":1}}""")]
    [InlineData("""{"showTicker":"yes"}""")]
    [InlineData("""{"footerCreditText":""}""")]
    [InlineData("""{"showFooterCredit":"yes"}""")]
    [InlineData("""{"footerCreditPhone":"0123456789012345678901234567890123456789X"}""")]
    public void RejectsMalformedPatches(string json) => Assert.NotNull(DisplayConfiguration.Validate(json,false));

    [Theory]
    [InlineData("""{"showFooterCredit":false}""")]
    [InlineData("""{"footerCreditText":"Powered by PPS Professionals Pak Soft","footerCreditPhone":"051-229776"}""")]
    [InlineData("""{"footerCreditPhone":""}""")]
    public void AcceptsFooterCreditSettings(string json) => Assert.Null(DisplayConfiguration.Validate(json, false));

    [Fact]
    public void ExistingSqlSeedCanBeRestored()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "../../../../sql/migrations/004_display_settings.sql");
        var sql = File.ReadAllText(path);
        var start = sql.IndexOf("N'{", StringComparison.Ordinal) + 2;
        var end = sql.IndexOf("}'", start, StringComparison.Ordinal) + 1;
        Assert.Null(DisplayConfiguration.Validate(sql[start..end].Replace("''", "'"), true));
    }

    [Fact]
    public void AllowsEmptyOverridesOnly() {
        Assert.Null(DisplayConfiguration.Validate("{}", false));
        Assert.NotNull(DisplayConfiguration.Validate("{}", true));
    }
}
