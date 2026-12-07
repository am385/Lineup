using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;

namespace Lineup.Plugin.UniFiProtect;

/// <summary>Validated official Live View definition; camera ordering is never derived from names.</summary>
internal sealed record ProtectLiveView(string Id, string Name, int Layout, IReadOnlyList<string[]> Slots)
{
    /// <summary>Reads a bounded, structurally valid view while retaining all camera references.</summary>
    internal static ProtectLiveView Parse(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()) ||
            !value.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString()) ||
            !value.TryGetProperty("layout", out var layout) || layout.ValueKind != JsonValueKind.Number || !layout.TryGetDouble(out var count) ||
            count is < 1 or > 26 || count != Math.Truncate(count) ||
            !value.TryGetProperty("slots", out var slots) || slots.ValueKind != JsonValueKind.Array || slots.GetArrayLength() != count)
        {
            throw new InvalidDataException("Protect returned an invalid Live View identity, layout, or slot count.");
        }
        var cameras = new List<string[]>();
        foreach (var slot in slots.EnumerateArray())
        {
            if (slot.ValueKind != JsonValueKind.Object || !slot.TryGetProperty("cameras", out var members) || members.ValueKind != JsonValueKind.Array ||
                members.GetArrayLength() > 255 || !slot.TryGetProperty("cycleMode", out var mode) || mode.ValueKind != JsonValueKind.String || mode.GetString() is not ("time" or "motion") ||
                !slot.TryGetProperty("cycleInterval", out var interval) || interval.ValueKind != JsonValueKind.Number || !interval.TryGetDouble(out var seconds) || !double.IsFinite(seconds) ||
                members.EnumerateArray().Any(camera => camera.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(camera.GetString())))
            {
                throw new InvalidDataException("Protect returned an invalid Live View slot.");
            }
            cameras.Add(members.EnumerateArray().Select(camera => camera.GetString()!).ToArray());
        }
        return new(id.GetString()!, name.GetString()!, (int)count, cameras);
    }

    /// <summary>Creates a static-slot composition with no secret or mutable display information in its revision.</summary>
    internal PhysicalStreamComposition Compose(PhysicalDeviceId deviceId, IReadOnlyList<ProtectCamera> cameras)
    {
        if (Slots.Any(slot => slot.Length > 1))
        {
            throw new NotSupportedException("Live Views with rotating multi-camera slots are not supported yet. Use one camera per slot.");
        }
        var keys = Slots.Select(slot => slot.SingleOrDefault()).ToArray();
        var geometry = ProtectGridLayouts.Get(Layout);
        var connected = cameras.Where(camera => camera.State == "CONNECTED").Select(camera => camera.Id).ToHashSet(StringComparer.Ordinal);
        var revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { Layout, Slots })))).ToLowerInvariant();
        return new PhysicalStreamComposition
        {
            ChannelId = new(deviceId, $"liveview:{Id}"),
            DisplayName = Name,
            Revision = revision,
            Inputs = keys.OfType<string>().Distinct(StringComparer.Ordinal).Select(key =>
                new PhysicalCompositionInput(new PhysicalStreamRequest { ChannelId = new(deviceId, key) }, connected.Contains(key))).ToArray(),
            Tiles = geometry.Select((tile, index) => tile with { SourceKey = keys[index] }).ToArray()
        };
    }
}

/// <summary>Local Protect 1-26 grid topologies with normalized, resolution-independent tile geometry.</summary>
internal static class ProtectGridLayouts
{
    /// <summary>Expands one explicit preset, preserving its declared geometry order.</summary>
    internal static IReadOnlyList<PhysicalCompositionTile> Get(int layout) => layout switch
    {
        1 => Grid(1, 1),
        2 => Grid(2, 1),
        3 => Matrix("AAB", "AAC"),
        4 => Grid(2, 2),
        5 => Matrix("AABC", "AADE"),
        6 => Matrix("AAB", "AAC", "DEF"),
        7 => Quadrants(Grid(1, 1), Grid(1, 1), Grid(1, 1), Grid(2, 2)),
        8 => Matrix("ABC", "ABD", "EFG", "EFH"),
        9 => Grid(3, 3),
        10 => Matrix("AABC", "AADE", "FFGH", "FFIJ"),
        11 => Matrix("AABBC", "AABBD", "EEFGH", "EEIJK"),
        12 => Quadrants(Grid(1, 1), Grid(1, 1), Grid(1, 1), Grid(3, 3)),
        13 => Quadrants(Grid(1, 1), Grid(2, 2), Grid(2, 2), Grid(2, 2)),
        14 => Matrix("AABCD", "AAEFG", "HHIJK", "HHLMN"),
        15 => Quadrants(Grid(1, 1), Grid(1, 1), Grid(2, 2), Grid(3, 3)),
        16 => Grid(4, 4),
        17 => Matrix("AABCD", "AAEFG", "HIJKL", "MNOPQ"),
        18 => Quadrants(Grid(1, 1), Grid(2, 2), Grid(2, 2), Grid(3, 3)),
        19 => Matrix("AAABCD", "AAAEFG", "AAAHIJ", "KKLMNO", "KKPQRS"),
        20 => Quadrants(Grid(1, 1), Grid(3, 3), Grid(1, 1), Grid(3, 3)),
        21 => Quadrants(Grid(2, 2), Grid(2, 2), Grid(2, 2), Grid(3, 3)),
        22 => Matrix("AABCD", "AAEFG", "HIJKL", "MNOPQ", "RSTUV"),
        23 => Quadrants(Grid(1, 1), Grid(2, 2), Grid(3, 3), Grid(3, 3)),
        24 => Matrix("AABBCDE", "AABBFGH", "IIJJKLM", "IIJJNOP", "QQRRSTU", "QQRRVWX"),
        25 => Grid(5, 5),
        26 => Quadrants(Grid(2, 2), Grid(3, 3), Grid(3, 3), Grid(2, 2)),
        _ => throw new NotSupportedException("The Protect Live View layout must be an integer from 1 through 26.")
    };

    private static PhysicalCompositionTile[] Grid(int columns, int rows) =>
        Enumerable.Range(0, columns * rows).Select(index => new PhysicalCompositionTile(null, (double)(index % columns) / columns, (double)(index / columns) / rows, 1d / columns, 1d / rows)).ToArray();

    private static PhysicalCompositionTile[] Matrix(params string[] rows) =>
        rows.SelectMany(row => row).Distinct().Select(letter =>
        {
            var coordinates = rows.SelectMany((row, y) => row.Select((cell, x) => (cell, x, y))).Where(cell => cell.cell == letter).ToArray();
            var left = coordinates.Min(cell => cell.x);
            var top = coordinates.Min(cell => cell.y);
            return new PhysicalCompositionTile(null, (double)left / rows[0].Length, (double)top / rows.Length,
                (double)(coordinates.Max(cell => cell.x) - left + 1) / rows[0].Length, (double)(coordinates.Max(cell => cell.y) - top + 1) / rows.Length);
        }).ToArray();

    private static PhysicalCompositionTile[] Quadrants(params IReadOnlyList<PhysicalCompositionTile>[] quadrants) =>
        quadrants.SelectMany((tiles, index) => tiles.Select(tile => tile with
        {
            X = (index % 2 + tile.X) / 2,
            Y = (index / 2 + tile.Y) / 2,
            Width = tile.Width / 2,
            Height = tile.Height / 2
        })).ToArray();
}
