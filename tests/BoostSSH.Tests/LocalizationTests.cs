using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;

namespace BoostSSH.Tests;

public sealed class LocalizationTests
{
    [Theory]
    [InlineData("de-AT", "Save…", "Speichern…")]
    [InlineData("fr-CA", "Settings", "Paramètres")]
    [InlineData("zh-CN", "Username", "用户名")]
    [InlineData("zh-TW", "Username", "使用者名稱")]
    [InlineData("zh-HK", "Username", "用戶名稱")]
    [InlineData("sr-Latn-RS", "Connect", "Poveži se")]
    [InlineData("sr-Cyrl-RS", "Connect", "Повежи се")]
    [InlineData("de", "Connecting…", "Verbindung wird hergestellt…")]
    [InlineData("en-AU", "New", "New")]
    [InlineData("de", "Unknown caption", "Unknown caption")]
    [InlineData("ak", "Save", "Save")]
    [InlineData("af", "Port forwards…", "Port forwards…")]
    public void CaptionsRespectRegionScriptAndFallback(string locale, string key, string expected)
    {
        Assert.Equal(expected, Strings.Get(key, CultureInfo.GetCultureInfo(locale)));
    }

    [Fact]
    public void EveryAdvertisedTranslationResolvesInTheShippedAssembly()
    {
        var package = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "StoreAppxManifest.xml")).Root!;
        var ns = package.Name.Namespace;
        var languages = package.Element(ns + "Resources")!.Elements(ns + "Resource")
            .Select(element => element.Attribute("Language")!.Value).ToArray();
        Assert.Equal("en-US", languages[0]);
        foreach (var tag in languages.Skip(1))
        {
            var culture = CultureInfo.GetCultureInfo(tag);
            Assert.True(Strings.Get("Settings", culture) != "Settings", $"English fallback for {tag}");
        }
    }

    [Fact]
    public void EmbeddedCatalogsContainOnlyReviewedNonemptyLabels()
    {
        var assembly = typeof(Strings).Assembly;
        var resources = assembly.GetManifestResourceNames();
        Assert.DoesNotContain(resources, name => name.Contains("draft", StringComparison.OrdinalIgnoreCase));
        var catalogs = resources.Where(n => n.StartsWith("BoostSSH.Locales.", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(catalogs);
        foreach (var name in catalogs)
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var document = JsonDocument.Parse(stream);
            var keys = new HashSet<string>();
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                Assert.True(keys.Add(entry.Name), $"{name}: duplicate {entry.Name}");
                Assert.False(string.IsNullOrWhiteSpace(entry.Value.GetString()));
            }
            Assert.Contains("Settings", keys);
        }
    }

    [AvaloniaFact]
    public void LocalizedButtonsKeepAutomationIdsAndUserText()
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");
            using var desktop = new WindowTests.Desktop();
            var controls = desktop.Main.GetVisualDescendants().OfType<Button>().ToArray();
            Button ById(string id) => controls.Single(b => AutomationProperties.GetAutomationId(b) == id);
            Assert.Equal("Verbinden", ById("Connect").Content);
            Assert.Equal("Einstellungen", AutomationProperties.GetName(ById("Settings")));
            Assert.Equal("Save", Ui.Label("Save").Text);
        }
        finally { CultureInfo.CurrentUICulture = original; }
    }
}
