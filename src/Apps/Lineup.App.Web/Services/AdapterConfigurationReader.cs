using System.Text.Json;

namespace Lineup.App.Web.Services;

/// <summary>Reads adapter configuration for settings editors without letting malformed saved JSON break rendering.</summary>
internal static class AdapterConfigurationReader
{
    /// <summary>Reads adapter configuration with the adapter's reader.</summary>
    /// <typeparam name="T">The adapter configuration type.</typeparam>
    /// <param name="configuration">The saved adapter configuration.</param>
    /// <param name="read">The adapter's configuration reader.</param>
    /// <returns>The configuration, or <see langword="null"/> when the saved JSON cannot be read.</returns>
    public static T? TryRead<T>(JsonElement configuration, Func<JsonElement, T> read)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(read);
        try
        {
            return read(configuration);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
