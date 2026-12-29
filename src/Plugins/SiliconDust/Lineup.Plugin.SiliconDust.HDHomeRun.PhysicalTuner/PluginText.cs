using System.Globalization;
using System.Resources;

namespace Lineup.Plugin.SiliconDust.HDHomeRun.PhysicalTuner;

/// <summary>Reads this plugin's localized user-facing text for the current UI culture.</summary>
internal static class PluginText
{
    private static readonly ResourceManager _resources = new("Lineup.Plugin.SiliconDust.HDHomeRun.PhysicalTuner.Resources.PluginStrings", typeof(PluginText).Assembly);

    /// <summary>Gets localized text for one resource name.</summary>
    /// <param name="name">Resource name in the plugin catalog.</param>
    /// <returns>Text for <see cref="CultureInfo.CurrentUICulture"/>, falling back to English.</returns>
    /// <exception cref="InvalidOperationException">The resource is missing from the neutral catalog.</exception>
    internal static string Get(string name) =>
        _resources.GetString(name, CultureInfo.CurrentUICulture) ?? throw new InvalidOperationException($"Plugin resource '{name}' is missing.");
}