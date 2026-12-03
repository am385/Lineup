using System.Globalization;
using System.Text.Json;
using Lineup.Core.Common.Streaming;

namespace Lineup.Plugin.UniFiProtect;

/// <summary>Persists stable camera minors independently of the configured major channel, camera names and discovery order.</summary>
internal sealed class ProtectChannelNumbers(string directory)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Migrates legacy numbers, allocates new camera minors and returns dotted numbers under the assigned major channel.</summary>
    internal async Task<IReadOnlyDictionary<string, string>> AssignAsync(PhysicalDeviceId deviceId, IEnumerable<string> cameraIds, int majorChannel, CancellationToken cancellationToken, bool liveViews = false)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var path = Path.Combine(directory, $"{deviceId.Value:N}.json");
            var assignments = new Dictionary<string, int>(StringComparer.Ordinal);
            var otherAssignments = new Dictionary<string, int>(StringComparer.Ordinal);
            var changed = false;
            if (File.Exists(path))
            {
                try
                {
                    await using var input = File.OpenRead(path);
                    var state = await JsonSerializer.DeserializeAsync<JsonElement>(input, cancellationToken: cancellationToken);
                    if (state.ValueKind != JsonValueKind.Object)
                    {
                        throw new InvalidDataException("The Protect channel assignment file must contain an object.");
                    }
                    var legacy = !state.TryGetProperty("cameraNumbers", out var values);
                    if (legacy)
                    {
                        values = state;
                    }
                    else if (values.ValueKind != JsonValueKind.Object || state.EnumerateObject().Any(property => property.Name is not ("cameraNumbers" or "liveViewNumbers")) ||
                        state.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != state.EnumerateObject().Count())
                    {
                        throw new InvalidDataException("The Protect channel assignment file contains ambiguous camera assignments.");
                    }
                    var cameras = ReadAssignments(values);
                    var views = state.TryGetProperty("liveViewNumbers", out var viewValues) ? ReadAssignments(viewValues) : new Dictionary<string, int>(StringComparer.Ordinal);
                    if (legacy)
                    {
                        cameras = cameras.OrderBy(pair => pair.Value).Select((pair, index) => KeyValuePair.Create(pair.Key, index + 1))
                            .ToDictionary(StringComparer.Ordinal);
                        changed = true;
                    }
                    assignments = liveViews ? views : cameras;
                    otherAssignments = liveViews ? cameras : views;
                }
                catch (JsonException)
                {
                    throw new InvalidDataException("The Protect channel assignment file is malformed; restore it before refreshing cameras.");
                }
            }
            var next = assignments.Count == 0 ? 1 : assignments.Values.Max() + 1;
            foreach (var id in cameraIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                if (assignments.ContainsKey(id))
                {
                    continue;
                }
                if (next > 999999)
                {
                    throw new InvalidOperationException("The Protect camera channel range is exhausted.");
                }
                assignments.Add(id, next++);
                changed = true;
            }
            if (changed)
            {
                Directory.CreateDirectory(directory);
                var staging = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        await JsonSerializer.SerializeAsync(output, new
                        {
                            cameraNumbers = liveViews ? otherAssignments : assignments,
                            liveViewNumbers = liveViews ? assignments : otherAssignments
                        }, cancellationToken: cancellationToken);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(staging, path, true);
                }
                finally
                {
                    File.Delete(staging);
                }
            }
            return assignments.ToDictionary(pair => pair.Key, pair => string.Create(CultureInfo.InvariantCulture, $"{majorChannel}.{pair.Value}"), StringComparer.Ordinal);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Dictionary<string, int> ReadAssignments(JsonElement values)
    {
        if (values.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The Protect channel assignment map must be an object.");
        }
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var property in values.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(property.Name) || property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var number) ||
                number is < 1 or > 999999 || !result.TryAdd(property.Name, number))
            {
                throw new InvalidDataException("The Protect channel assignment file contains invalid or duplicate assignments.");
            }
        }
        if (result.Values.Distinct().Count() != result.Count)
        {
            throw new InvalidDataException("The Protect channel assignment file contains duplicate numbers.");
        }
        return result;
    }
}
