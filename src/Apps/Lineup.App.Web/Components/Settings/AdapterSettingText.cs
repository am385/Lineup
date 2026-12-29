using Lineup.Core.Common.Configuration;

namespace Lineup.App.Web.Components.Settings;

/// <summary>Reads plugin-localized field text from an adapter settings descriptor for host-rendered editors.</summary>
/// <param name="descriptor">Descriptor supplied by the adapter's plugin, or <see langword="null"/> when no provider is registered.</param>
internal sealed class AdapterSettingText(AdapterSettingsDescriptor? descriptor)
{
    /// <summary>Gets the label for one field, falling back to its stable key when the descriptor omits it.</summary>
    /// <param name="key">Stable field key.</param>
    /// <returns>The plugin-localized label.</returns>
    internal string Label(string key) => Find(key)?.Label ?? key;

    /// <summary>Gets optional help text for one field.</summary>
    /// <param name="key">Stable field key.</param>
    /// <returns>The plugin-localized description, if any.</returns>
    internal string? Help(string key) => Find(key)?.Description;

    /// <summary>Gets the label for one choice, falling back to its serialized value.</summary>
    /// <param name="key">Stable field key.</param>
    /// <param name="value">Serialized choice value.</param>
    /// <returns>The plugin-localized choice label.</returns>
    internal string Choice(string key, string value) =>
        Find(key)?.Choices.FirstOrDefault(choice => string.Equals(choice.Value, value, StringComparison.Ordinal))?.Label ?? value;

    /// <summary>Gets the serialized values of one choice field in descriptor order.</summary>
    /// <param name="key">Stable field key.</param>
    /// <returns>The available choice values.</returns>
    internal IReadOnlyList<string> ChoiceValues(string key) => Find(key)?.Choices.Select(choice => choice.Value).ToArray() ?? [];

    private AdapterSettingDescriptor? Find(string key) =>
        descriptor?.Fields.FirstOrDefault(field => string.Equals(field.Key, key, StringComparison.Ordinal));
}
