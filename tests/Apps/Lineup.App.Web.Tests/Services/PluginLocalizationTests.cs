using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Lineup.App.Web.Services;
using Lineup.Core.Extensibility.Configuration;
using Lineup.Plugin.GuideOutputs.Json.Plugin;
using Lineup.Plugin.GuideOutputs.Xmltv.Plugin;
using Lineup.Plugin.LineupLink.Physical;
using Lineup.Plugin.LineupLink.Virtual;
using Lineup.Plugin.M3U;
using Lineup.Plugin.SiliconDust.HDHomeRun.PhysicalTuner;
using Lineup.Plugin.SiliconDust.HDHomeRun.VirtualTuner;
using Lineup.Plugin.UniFiProtect;
using Lineup.Plugin.WebPlayer;
using Xunit;

namespace Lineup.App.Web.Tests.Services;

/// <summary>Verifies plugin-owned settings text is complete and localized for every supported Web culture.</summary>
public sealed class PluginLocalizationTests
{
    private static readonly Type[] SettingsProviderTypes =
    [
        typeof(HDHomeRunPhysicalTunerDriver),
        typeof(HdHomeRunVirtualTunerDriver),
        typeof(JsonGuideOutputDriver),
        typeof(LineupLinkPhysicalTunerDriver),
        typeof(LineupLinkVirtualTunerDriver),
        typeof(M3uGuideSourceDriver),
        typeof(M3uPhysicalTunerDriver),
        typeof(M3uVirtualTunerDriver),
        typeof(UniFiProtectDriver),
        typeof(WebPlayerVirtualTunerDriver),
        typeof(XmltvGuideOutputDriver)
    ];

    /// <summary>Provides every built-in localized settings provider in every supported culture.</summary>
    public static IEnumerable<object[]> ProvidersAndCultures() =>
        UiLocalization.SupportedCultures.SelectMany(culture => SettingsProviderTypes.Select(type => new object[] { culture, type.FullName! }));

    /// <summary>Verifies each built-in settings descriptor resolves complete, valid plugin text in every supported culture.</summary>
    /// <param name="culture">Supported UI culture.</param>
    /// <param name="providerTypeName">Full name of the settings provider type.</param>
    [Theory]
    [MemberData(nameof(ProvidersAndCultures))]
    public void SettingsDescriptor_SupportedCulture_IsValidAndComplete(string culture, string providerTypeName)
    {
        // Arrange
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var providerType = SettingsProviderTypes.Single(type => type.FullName == providerTypeName);
        var provider = (IAdapterSettingsProvider)RuntimeHelpers.GetUninitializedObject(providerType);
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);

            // Act
            var descriptor = provider.SettingsDescriptor;

            // Assert
            Assert.Empty(AdapterSettingsValidator.ValidateDescriptor(descriptor));
            Assert.All(descriptor.Fields, field => Assert.False(string.IsNullOrWhiteSpace(field.Label)));
            Assert.All(descriptor.Fields.SelectMany(field => field.Choices), choice => Assert.False(string.IsNullOrWhiteSpace(choice.Label)));
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    /// <summary>Verifies plugin descriptors switch to translated plugin text when the UI culture changes.</summary>
    [Fact]
    public void SettingsDescriptor_SpanishCulture_UsesPluginTranslation()
    {
        // Arrange
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var driver = new XmltvGuideOutputDriver();
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es-ES");

            // Act
            var field = driver.SettingsDescriptor.Fields.Single(setting => setting.Key == "includeUnavailablePrograms");

            // Assert
            Assert.Equal("Incluir marcadores de programas no disponibles", field.Label);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    /// <summary>Verifies every plugin translation catalog matches its neutral keys, has values, stays ordinally sorted, and keeps designer-readable ResX headers.</summary>
    [Fact]
    public void PluginResourceCatalogs_AllCultures_MatchNeutralCatalog()
    {
        // Arrange
        var neutralPaths = Directory.GetFiles(Path.Combine(FindRepositoryRoot(), "src", "Plugins"), "PluginStrings.resx", SearchOption.AllDirectories);
        var expectedCultures = UiLocalization.SupportedCultures.Where(culture => culture != UiLocalization.DefaultCulture).ToArray();

        // Act
        var problems = new List<string>();
        foreach (var neutralPath in neutralPaths)
        {
            var neutral = ReadEntries(neutralPath);
            var directory = Path.GetDirectoryName(neutralPath)!;
            foreach (var path in new[] { neutralPath }.Concat(expectedCultures.Select(culture => Path.Combine(directory, $"PluginStrings.{culture}.resx"))))
            {
                if (!File.Exists(path))
                {
                    problems.Add($"Missing catalog: {path}");
                    continue;
                }

                var entries = ReadEntries(path);
                var keys = entries.Select(entry => entry.Key).ToArray();
                if (!keys.SequenceEqual(neutral.Select(entry => entry.Key), StringComparer.Ordinal))
                {
                    problems.Add($"Keys differ from neutral catalog: {path}");
                }

                if (!keys.SequenceEqual(keys.Order(StringComparer.Ordinal), StringComparer.Ordinal))
                {
                    problems.Add($"Keys are not ordinally sorted: {path}");
                }

                problems.AddRange(entries.Where(entry => string.IsNullOrWhiteSpace(entry.Value)).Select(entry => $"Empty value '{entry.Key}': {path}"));
                var headers = XDocument.Load(path).Root!.Elements("resheader").Select(element => element.Attribute("name")!.Value).ToHashSet(StringComparer.Ordinal);
                problems.AddRange(new[] { "resmimetype", "version", "reader", "writer" }.Where(header => !headers.Contains(header)).Select(header => $"Missing resheader '{header}': {path}"));
            }
        }

        // Assert
        Assert.Equal(8, neutralPaths.Length);
        Assert.Empty(problems);
    }

    private static KeyValuePair<string, string>[] ReadEntries(string path) =>
        XDocument.Load(path).Root!.Elements("data")
            .Select(element => KeyValuePair.Create(element.Attribute("name")!.Value, element.Element("value")?.Value ?? string.Empty))
            .ToArray();

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Lineup.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Unable to locate the Lineup repository root.");
    }
}
