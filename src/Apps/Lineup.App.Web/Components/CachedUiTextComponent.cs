using Lineup.App.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using System.Globalization;

namespace Lineup.App.Web.Components;

/// <summary>Reuses localized resource templates across renders of a periodically updated component.</summary>
public abstract class CachedUiTextComponent : ComponentBase
{
    private IStringLocalizer<UiStrings>? _labels;

    [Inject]
    private IStringLocalizer<UiStrings> Localizer { get; set; } = default!;

    /// <summary>Gets this component's cached labels and culture-aware format strings.</summary>
    protected IStringLocalizer<UiStrings> Labels => _labels ??= new RenderLocalizer(Localizer);

    private sealed class RenderLocalizer(IStringLocalizer<UiStrings> source) : IStringLocalizer<UiStrings>
    {
        private readonly Dictionary<string, LocalizedString> _resources = new(StringComparer.Ordinal);
        private CultureInfo? _culture;

        /// <inheritdoc />
        public LocalizedString this[string name]
        {
            get
            {
                var culture = CultureInfo.CurrentUICulture;
                if (!Equals(culture, _culture))
                {
                    _culture = culture;
                    _resources.Clear();
                }

                if (!_resources.TryGetValue(name, out var resource))
                {
                    resource = source[name];
                    _resources.Add(name, resource);
                }

                return resource;
            }
        }

        /// <inheritdoc />
        public LocalizedString this[string name, params object[] arguments]
        {
            get
            {
                var resource = this[name];
                var value = string.Format(CultureInfo.CurrentCulture, resource.Value, arguments);
                return new(resource.Name, value, resource.ResourceNotFound, resource.SearchedLocation);
            }
        }

        /// <inheritdoc />
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => source.GetAllStrings(includeParentCultures);
    }
}
