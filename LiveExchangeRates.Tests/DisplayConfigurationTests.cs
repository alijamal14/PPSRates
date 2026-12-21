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
    [InlineData("""{"tickerOptions":{"showBid":"yes"}}""")]
    [InlineData("""{"tickerOptions":{"unknown":true}}""")]
    [InlineData("""{"graphOptions":{"showLow":1}}""")]
    [InlineData("""{"globeOptions":{"showRateLabels":"true"}}""")]
    [InlineData("""{"attributeLabels":{"bid":""}}""")]
    [InlineData("""{"attributeLabels":{"bid":"12345678901234567890123456789"}}""")]
    [InlineData("""{"attributeLabels":{"unknown":"X"}}""")]
    public void RejectsMalformedPatches(string json) => Assert.NotNull(DisplayConfiguration.Validate(json,false));

    [Theory]
    [InlineData("""{"showFooterCredit":false}""")]
    [InlineData("""{"footerCreditText":"Powered by PPS Professionals Pak Soft","footerCreditPhone":"051-229776"}""")]
    [InlineData("""{"footerCreditPhone":""}""")]
    [InlineData("""{"tickerOptions":{"showFlag":true,"showBid":true,"showAsk":true,"showTt":false,"showChange":false,"showFooterText":true}}""")]
    [InlineData("""{"graphOptions":{"showBid":true,"showChange":false,"showFirst":true,"showLow":false,"showHigh":true,"showAsk":true}}""")]
    [InlineData("""{"globeOptions":{"showBid":true,"showAsk":true,"showTt":true,"showRateLabels":true}}""")]
    [InlineData("""{"attributeLabels":{"bid":"Buying","ask":"Selling","tt":"T.T. Rate","graphFirst":"Open PKR","graphLow":"Low","graphHigh":"High"}}""")]
    public void AcceptsFooterCreditSettings(string json) => Assert.Null(DisplayConfiguration.Validate(json, false));

    [Fact]
    public void MergesAttributeLabelsAndSurfaceOptionsAcrossLayers()
    {
        var row = DisplayConfiguration.Resolve([
            Layer("GLOBAL", 1, """{"attributeLabels":{"bid":"Buying","ask":"Selling","tt":"TT Rate"},"tickerOptions":{"showBid":true,"showTt":true}}"""),
            Layer("ZONE", 2, """{"attributeLabels":{"tt":"T.T."},"tickerOptions":{"showTt":false}}""")
        ])!;
        var obj = JsonNode.Parse(row.ConfigJson)!;
        Assert.Equal("Buying", obj["attributeLabels"]!["bid"]!.GetValue<string>());
        Assert.Equal("T.T.", obj["attributeLabels"]!["tt"]!.GetValue<string>());
        Assert.True(obj["tickerOptions"]!["showBid"]!.GetValue<bool>());
        Assert.False(obj["tickerOptions"]!["showTt"]!.GetValue<bool>());
    }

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
