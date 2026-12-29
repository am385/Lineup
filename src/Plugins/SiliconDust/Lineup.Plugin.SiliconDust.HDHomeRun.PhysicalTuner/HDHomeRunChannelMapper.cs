using Lineup.Core.Common.Guides;
using Lineup.Plugin.SiliconDust.HDHomeRun.Device.Models;

namespace Lineup.Plugin.SiliconDust.HDHomeRun.PhysicalTuner;

/// <summary>
/// Maps provider-specific HDHomeRun lineup channels to Core's neutral channel contract.
/// </summary>
public static class HDHomeRunChannelMapper
{
    /// <summary>
    /// Maps one HDHomeRun lineup channel with a stream URL.
    /// </summary>
    /// <param name="channel">Provider-specific channel.</param>
    /// <returns>The neutral Core channel.</returns>
    /// <exception cref="InvalidOperationException">The channel has no stream URL.</exception>
    public static TunerChannel ToCore(HDHomeRunChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (string.IsNullOrWhiteSpace(channel.URL))
        {
            throw new InvalidOperationException("The HDHomeRun channel does not have a stream URL.");
        }

        return new TunerChannel
        {
            GuideNumber = channel.GuideNumber,
            GuideName = channel.GuideName,
            VideoCodec = channel.VideoCodec,
            AudioCodec = channel.AudioCodec,
            HD = channel.HD,
            DRM = channel.DRM,
            Favorite = channel.Favorite,
            Tags = channel.Tags,
            SignalStrength = channel.SignalStrength,
            SignalQuality = channel.SignalQuality,
            URL = channel.URL,
            AdditionalProperties = channel.AdditionalProperties
        };
    }
}
