using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lineup.Core.Common.Streaming;

namespace Lineup.Plugin.M3U;

/// <summary>One mapped physical channel and the playlist entry that serves it.</summary>
/// <param name="Channel">The physical source channel.</param>
/// <param name="Entry">The playlist entry.</param>
internal sealed record M3uMappedChannel(PhysicalSourceChannel Channel, M3uEntry Entry);

/// <summary>Maps playlist entries to stable physical channel identities and numbers.</summary>
internal static class M3uChannelMapper
{
    /// <summary>Prefix of generated keys for entries without a unique usable <c>tvg-id</c>.</summary>
    internal const string GeneratedKeyPrefix = "m3u:";
    private const int MaximumKeyLength = 500;
    private const int MaximumNumberLength = 100;
    private const int MaximumNameLength = 300;

    /// <summary>Maps entries in playlist order.</summary>
    /// <remarks>
    /// The first entry with a given <c>tvg-id</c> uses it as the provider key so guide sources keyed by XMLTV channel identifiers bind automatically.
    /// Other entries use a key derived from their <c>tvg-id</c>, name and occurrence, which remains stable when providers rotate stream URL tokens.
    /// </remarks>
    public static IReadOnlyList<M3uMappedChannel> Map(PhysicalDeviceId deviceId, M3uPlaylist playlist, M3uPhysicalConfiguration configuration)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var numbers = AssignNumbers(playlist.Entries, configuration);
        var mapped = new List<M3uMappedChannel>(playlist.Entries.Count);
        for (var index = 0; index < playlist.Entries.Count; index++)
        {
            var entry = playlist.Entries[index];
            var key = CreateKey(entry, keys, occurrences);
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            AddMetadata(metadata, "tvgId", entry.TvgId);
            AddMetadata(metadata, "logo", entry.Logo);
            AddMetadata(metadata, "group", entry.Group);
            mapped.Add(new M3uMappedChannel(
                new PhysicalSourceChannel
                {
                    Id = new SourceChannelId(deviceId, key),
                    ProviderNumber = numbers[index],
                    ProviderName = Truncate(entry.Name, MaximumNameLength),
                    Metadata = metadata
                },
                entry));
        }
        return mapped;
    }

    private static string CreateKey(M3uEntry entry, HashSet<string> keys, Dictionary<string, int> occurrences)
    {
        var tvgId = entry.TvgId?.Trim();
        if (!string.IsNullOrEmpty(tvgId) && tvgId.Length <= MaximumKeyLength && !tvgId.StartsWith(GeneratedKeyPrefix, StringComparison.Ordinal) && keys.Add(tvgId))
        {
            return tvgId;
        }
        var identity = $"{tvgId}\n{entry.Name.Trim()}";
        occurrences[identity] = occurrences.GetValueOrDefault(identity) + 1;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{identity}\n{occurrences[identity].ToString(CultureInfo.InvariantCulture)}"));
        var key = GeneratedKeyPrefix + Convert.ToHexStringLower(hash.AsSpan(0, 12));
        keys.Add(key);
        return key;
    }

    private static string[] AssignNumbers(IReadOnlyList<M3uEntry> entries, M3uPhysicalConfiguration configuration)
    {
        var numbers = new string?[entries.Count];
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (configuration.ChannelNumbering == M3uPhysicalConfiguration.PlaylistNumbering)
        {
            for (var index = 0; index < entries.Count; index++)
            {
                var number = entries[index].ChannelNumber?.Trim();
                if (!string.IsNullOrEmpty(number) && number.Length <= MaximumNumberLength && used.Add(number))
                {
                    numbers[index] = number;
                }
            }
        }
        var next = configuration.StartingChannelNumber;
        for (var index = 0; index < entries.Count; index++)
        {
            if (numbers[index] is not null)
            {
                continue;
            }
            string candidate;
            do
            {
                candidate = next.ToString(CultureInfo.InvariantCulture);
                next++;
            }
            while (!used.Add(candidate));
            numbers[index] = candidate;
        }
        return numbers!;
    }

    private static void AddMetadata(Dictionary<string, string> metadata, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            metadata[key] = value.Trim();
        }
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}
