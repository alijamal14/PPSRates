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
    [InlineData("""{"performanceProfile":"Video"}""")]
    [InlineData("""{"symbolOrder":["EUR","EUR"]}""")]
    [InlineData("""{"globeOptions":{"showTimes":1}}""")]
    [InlineData("""{"showTicker":"yes"}""")]
    [InlineData("""{"footerCreditText":""}""")]
    [InlineData("""{"showFooterCredit":"yes"}""")]
    [InlineData("""{"footerCreditPhone":"0123456789012345678901234567890123456789X"}""")]
    [InlineData("""{"softwareName":"0123456789012345678901234567890123456789X"}""")]
    [InlineData("""{"softwareName":123}""")]
    [InlineData("""{"softwareMaker":"0123456789012345678901234"}""")]
    [InlineData("""{"softwareMaker":99}""")]
    [InlineData("""{"softwareLogoUrl":"javascript:alert(1)"}""")]
    [InlineData("""{"softwareLogoUrl":"http://insecure.example/logo.png"}""")]
    [InlineData("""{"softwareLogoUrl":"//protocol-relative.example/logo.png"}""")]
    [InlineData("""{"softwareLogoUrl":"data:text/html;base64,PHNjcmlwdD4="}""")]
    [InlineData("""{"softwareLogoUrl":"data:image/svg+xml,<svg/>"}""")]
    [InlineData("""{"tickerOptions":{"showBid":"yes"}}""")]
    [InlineData("""{"tickerOptions":{"unknown":true}}""")]
    [InlineData("""{"graphOptions":{"showLow":1}}""")]
    [InlineData("""{"globeOptions":{"showRateLabels":"true"}}""")]
    [InlineData("""{"attributeLabels":{"bid":""}}""")]
    [InlineData("""{"attributeLabels":{"bid":"12345678901234567890123456789"}}""")]
    [InlineData("""{"attributeLabels":{"unknown":"X"}}""")]
    [InlineData("""{"rateAnimation":"invalid"}""")]
    [InlineData("""{"rateAnimation":123}""")]
    [InlineData("""{"rateHighlight":"neon"}""")]
    [InlineData("""{"pageTransition":"spin"}""")]
    [InlineData("""{"cardTransition":"bounce"}""")]
    [InlineData("""{"animationSpeed":"turbo"}""")]
    [InlineData("""{"boardBackground":"glass"}""")]
    [InlineData("""{"boardBackground":"fireworks"}""")]
    [InlineData("""{"boardBackground":null}""")]
    [InlineData("""{"boardBackground":7}""")]
    [InlineData("""{"tableBackground":"none"}""")]
    [InlineData("""{"tableBackground":["coins"]}""")]
    [InlineData("""{"backgroundPalette":"rose"}""")]
    [InlineData("""{"backgroundIntensity":"max"}""")]
    [InlineData("""{"tickerSpeed":20}""")]
    [InlineData("""{"tickerSpeed":300}""")]
    [InlineData("""{"tickerSpeed":"fast"}""")]
    public void RejectsMalformedPatches(string json) => Assert.NotNull(DisplayConfiguration.Validate(json,false));

    [Theory]
    [InlineData("""{"showFooterCredit":false}""")]
    [InlineData("""{"footerCreditText":"Powered by PPS Professionals Pak Soft","footerCreditPhone":"051-229776"}""")]
    [InlineData("""{"footerCreditPhone":""}""")]
    [InlineData("""{"softwareName":"eZForex","softwareMaker":"PPS","softwareLogoUrl":""}""")]
    [InlineData("""{"softwareName":"eZForex","softwareLogoUrl":"/brand/ezforex-mark.svg"}""")]
    [InlineData("""{"softwareName":"eZForex","softwareLogoUrl":"https://pakistancurrency.com/brand/ezforex-mark.svg"}""")]
    [InlineData("""{"softwareLogoUrl":"data:image/svg+xml;base64,PHN2Zy8+"}""")]
    [InlineData("""{"softwareLogoUrl":"data:image/png;base64,iVBORw0KGgo="}""")]
    [InlineData("""{"softwareName":null,"softwareLogoUrl":null}""")]
    [InlineData("""{"tickerOptions":{"showFlag":true,"showBid":true,"showAsk":true,"showTt":false,"showChange":false,"showFooterText":true}}""")]
    [InlineData("""{"graphOptions":{"showBid":true,"showChange":false,"showFirst":true,"showLow":false,"showHigh":true,"showAsk":true}}""")]
    [InlineData("""{"globeOptions":{"showBid":true,"showAsk":true,"showTt":true,"showRateLabels":true}}""")]
    [InlineData("""{"attributeLabels":{"bid":"Buying","ask":"Selling","tt":"T.T. Rate","graphFirst":"Open PKR","graphLow":"Low","graphHigh":"High"}}""")]
    [InlineData("""{"rateAnimation":"current","rateHighlight":"pill","pageTransition":"folio","cardTransition":"glide","animationSpeed":"normal"}""")]
    [InlineData("""{"rateAnimation":"running","rateHighlight":"flash","pageTransition":"slide","cardTransition":"flip","animationSpeed":"snappy"}""")]
    [InlineData("""{"rateAnimation":"rolling","rateHighlight":"sweep","pageTransition":"vertical","cardTransition":"zoom","animationSpeed":"smooth"}""")]
    [InlineData("""{"rateAnimation":"slot","rateHighlight":"glow","pageTransition":"cascade","cardTransition":"blur"}""")]
    [InlineData("""{"rateAnimation":"flip","rateHighlight":"row","pageTransition":"curtain","cardTransition":"fade"}""")]
    [InlineData("""{"rateAnimation":"pop","rateHighlight":"underline","pageTransition":"zoom","cardTransition":"slide"}""")]
    [InlineData("""{"rateAnimation":"ticker-slide","rateHighlight":"none","pageTransition":"fade","cardTransition":"none"}""")]
    [InlineData("""{"rateAnimation":"decode","pageTransition":"none"}""")]
    [InlineData("""{"rateAnimation":"blur"}""")]
    [InlineData("""{"rateAnimation":"fade"}""")]
    [InlineData("""{"rateAnimation":"none"}""")]
    [InlineData("""{"tickerSpeed":40}""")]
    [InlineData("""{"tickerSpeed":100}""")]
    [InlineData("""{"tickerSpeed":250}""")]
    public void AcceptsFooterCreditSettings(string json) => Assert.Null(DisplayConfiguration.Validate(json, false));

    [Theory]
    [InlineData("aurora")]
    [InlineData("notes-fall")]
    [InlineData("notes-fly")]
    [InlineData("symbols")]
    [InlineData("coins")]
    [InlineData("gold-dust")]
    [InlineData("marble")]
    [InlineData("silk")]
    [InlineData("lattice")]
    [InlineData("waves")]
    [InlineData("orbs")]
    [InlineData("rays")]
    [InlineData("stars")]
    [InlineData("contours")]
    public void AcceptsEveryBackgroundStyleOnBothSurfaces(string style) => Assert.Null(
        DisplayConfiguration.Validate($$"""{"boardBackground":"{{style}}","tableBackground":"{{style}}"}""", false));

    [Theory]
    [InlineData("""{"boardBackground":"none","tableBackground":"glass"}""")]
    [InlineData("""{"backgroundPalette":"emerald","backgroundIntensity":"soft"}""")]
    [InlineData("""{"backgroundPalette":"ocean","backgroundIntensity":"medium"}""")]
    [InlineData("""{"backgroundPalette":"gold","backgroundIntensity":"vivid"}""")]
    [InlineData("""{"backgroundPalette":"violet"}""")]
    [InlineData("""{"backgroundPalette":"graphite"}""")]
    public void AcceptsBackgroundSettings(string json) => Assert.Null(DisplayConfiguration.Validate(json, false));

    [Theory]
    [InlineData("auto")]
    [InlineData("premium")]
    [InlineData("balanced")]
    [InlineData("video")]
    [InlineData("eco")]
    public void AcceptsEveryPerformanceLevel(string level) => Assert.Null(
        DisplayConfiguration.Validate($$"""{"performanceProfile":"{{level}}"}""", false));

    [Theory]
    [InlineData("showZoneName")]
    [InlineData("showLocationName")]
    public void AcceptsHeaderNameSwitches(string key)
    {
        Assert.Null(DisplayConfiguration.Validate($$"""{"{{key}}":false}""", false));
        Assert.Equal($"Invalid display setting: {key}.",
            DisplayConfiguration.Validate($$"""{"{{key}}":"yes"}""", false));
    }

    [Fact]
    public void MergesBackgroundOverridesAcrossLayers()
    {
        var row = DisplayConfiguration.Resolve([
            Layer("GLOBAL", 1, """{"boardBackground":"aurora","tableBackground":"glass","backgroundPalette":"emerald","backgroundIntensity":"medium"}"""),
            Layer("ZONE", 2, """{"boardBackground":"notes-fly","backgroundPalette":"gold"}"""),
            Layer("LOCATION", 3, """{"tableBackground":"coins"}""")
        ])!;
        var obj = JsonNode.Parse(row.ConfigJson)!;
        Assert.Equal("notes-fly", obj["boardBackground"]!.GetValue<string>());
        Assert.Equal("coins", obj["tableBackground"]!.GetValue<string>());
        Assert.Equal("gold", obj["backgroundPalette"]!.GetValue<string>());
        Assert.Equal("medium", obj["backgroundIntensity"]!.GetValue<string>());
    }

    [Fact]
    public void MergesAnimationAndTransitionOverridesAcrossLayers()
    {
        var row = DisplayConfiguration.Resolve([
            Layer("GLOBAL", 1, """{"rateAnimation":"current","rateHighlight":"pill","pageTransition":"folio","cardTransition":"glide","animationSpeed":"normal"}"""),
            Layer("ZONE", 2, """{"rateAnimation":"rolling","pageTransition":"slide"}"""),
            Layer("LOCATION", 3, """{"rateHighlight":"flash","animationSpeed":"snappy"}""")
        ])!;
        var obj = JsonNode.Parse(row.ConfigJson)!;
        Assert.Equal("rolling", obj["rateAnimation"]!.GetValue<string>());
        Assert.Equal("flash", obj["rateHighlight"]!.GetValue<string>());
        Assert.Equal("slide", obj["pageTransition"]!.GetValue<string>());
        Assert.Equal("glide", obj["cardTransition"]!.GetValue<string>());
        Assert.Equal("snappy", obj["animationSpeed"]!.GetValue<string>());
    }

    [Fact]
    public void MergesAttributeLabelsAndSurfaceOptionsAcrossLayers()
    {
        var row = DisplayConfiguration.Resolve([
            Layer("GLOBAL", 1, """{"attributeLabels":{"bid":"Buying","ask":"Selling","tt":"TT Rate","openDay":"Open","graphLow":"Low","graphHigh":"High","dayRange":"Day Range"},"tickerOptions":{"showBid":true,"showTt":true}}"""),
            Layer("ZONE", 2, """{"attributeLabels":{"tt":"T.T.","openDay":"Start"},"tickerOptions":{"showTt":false}}""")
        ])!;
        var obj = JsonNode.Parse(row.ConfigJson)!;
        Assert.Equal("Buying", obj["attributeLabels"]!["bid"]!.GetValue<string>());
        Assert.Equal("T.T.", obj["attributeLabels"]!["tt"]!.GetValue<string>());
        Assert.Equal("Start", obj["attributeLabels"]!["openDay"]!.GetValue<string>());
        Assert.Equal("Low", obj["attributeLabels"]!["graphLow"]!.GetValue<string>());
        Assert.Equal("High", obj["attributeLabels"]!["graphHigh"]!.GetValue<string>());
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
