using Microsoft.Extensions.Localization;

namespace Lineup.App.Web.Services;

/// <summary>Formats measured throughput separately from reported metadata and configured encoding targets.</summary>
public static class StreamBitRateFormatting
{
    /// <summary>Prefers a current measurement, retaining a labeled reported or target fallback during warm-up.</summary>
    public static string Format(IStringLocalizer<UiStrings> text, long? reported, long? measured = null, bool isTarget = false)
    {
        var value = measured ?? reported;
        if (value is null)
        {
            return text["Common_NotAvailable"];
        }
        var formatted = value >= 1_000_000 ? $"{value / 1_000_000d:0.##} Mbps" : $"{value / 1_000d:0} kbps";
        var key = measured.HasValue ? "Streaming_BitRateMeasured" : isTarget ? "Streaming_BitRateTarget" : "Streaming_BitRateReported";
        return text[key, formatted];
    }
}
