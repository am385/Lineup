using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Lineup.Core.Common.Guides;

namespace Lineup.Core.Extensibility.Guides;

/// <summary>Limits and filtering applied while reading one XMLTV document.</summary>
public sealed record XmltvGuideReadOptions
{
    /// <summary>Gets an optional predicate selecting which XMLTV channel identifiers to import; all channels are imported when null.</summary>
    public Func<string, bool>? IncludeChannel { get; init; }

    /// <summary>Gets the maximum number of characters accepted from the document.</summary>
    public long MaximumCharacters { get; init; } = 1L << 30;

    /// <summary>Gets the maximum number of imported programmes.</summary>
    public int MaximumPrograms { get; init; } = 1_000_000;
}

/// <summary>Reads generic XMLTV documents into provider-neutral guide imports whose channel keys are the XMLTV channel identifiers.</summary>
/// <remarks>
/// The reader streams one top-level element at a time, prohibits DTDs and external resolution, and ignores programmes for channels that are not imported.
/// </remarks>
public static class XmltvGuideReader
{
    private const int MaximumKeyLength = 500;
    private const int MaximumNumberLength = 100;
    private const int MaximumNameLength = 300;
    private const int MaximumTitleLength = 500;
    private const int MaximumRootElements = 1_000;

    /// <summary>Reads one XMLTV document.</summary>
    /// <param name="content">The uncompressed XMLTV document.</param>
    /// <param name="sourceId">The guide source that owns the imported channels.</param>
    /// <param name="options">Optional limits and channel filtering.</param>
    /// <param name="cancellationToken">Token used to cancel reading.</param>
    /// <returns>A guide import whose coverage spans the imported programmes, or the next hour when there are none.</returns>
    /// <exception cref="InvalidDataException">The document is not well-formed XMLTV or exceeds a limit.</exception>
    public static async Task<GuideImport> ReadAsync(Stream content, GuideSourceId sourceId, XmltvGuideReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        options ??= new XmltvGuideReadOptions();
        var settings = new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
            MaxCharactersInDocument = options.MaximumCharacters,
            MaxCharactersFromEntities = 0
        };
        try
        {
            using var reader = XmlReader.Create(content, settings);
            return await ReadDocumentAsync(reader, sourceId, options, cancellationToken);
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException("The guide is not a well-formed XMLTV document.", exception);
        }
    }

    private static async Task<GuideImport> ReadDocumentAsync(XmlReader reader, GuideSourceId sourceId, XmltvGuideReadOptions options, CancellationToken cancellationToken)
    {
        if (await reader.MoveToContentAsync() != XmlNodeType.Element || reader.LocalName != "tv" || reader.NamespaceURI.Length != 0)
        {
            throw new InvalidDataException("The guide is not an XMLTV document.");
        }
        var rootAttributes = ReadRootAttributes(reader);
        var rootElements = new List<XElement>();
        var channels = new Dictionary<string, GuideChannel>(StringComparer.Ordinal);
        var programs = new List<(string ChannelKey, GuideProgram Program)>();
        if (reader.IsEmptyElement)
        {
            return CreateImport(sourceId, channels, programs, rootAttributes, rootElements);
        }
        await reader.ReadAsync();
        while (reader.NodeType != XmlNodeType.EndElement && !reader.EOF)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element)
            {
                await reader.ReadAsync();
                continue;
            }
            var element = (XElement)await XNode.ReadFromAsync(reader, cancellationToken);
            if (IsUnqualifiedNamed(element, "channel"))
            {
                AddChannel(element, sourceId, options, channels);
            }
            else if (IsUnqualifiedNamed(element, "programme"))
            {
                AddProgram(element, sourceId, options, programs);
            }
            else if (rootElements.Count < MaximumRootElements)
            {
                rootElements.Add(element);
            }
        }
        return CreateImport(sourceId, channels, programs, rootAttributes, rootElements);
    }

    private static List<XAttribute> ReadRootAttributes(XmlReader reader)
    {
        var attributes = new List<XAttribute>();
        if (reader.MoveToFirstAttribute())
        {
            do
            {
                if (reader.NamespaceURI.Length == 0 &&
                    reader.LocalName is not ("generator-info-name" or "generator-info-url"))
                {
                    attributes.Add(new XAttribute(reader.LocalName, reader.Value));
                }
            }
            while (reader.MoveToNextAttribute());
            reader.MoveToElement();
        }
        return attributes;
    }

    private static GuideImport CreateImport(GuideSourceId sourceId, Dictionary<string, GuideChannel> channels, List<(string ChannelKey, GuideProgram Program)> programs,
        List<XAttribute> rootAttributes, List<XElement> rootElements)
    {
        var imported = programs.Where(program => channels.ContainsKey(program.ChannelKey)).Select(program => program.Program).ToArray();
        var now = DateTimeOffset.UtcNow;
        var coverageStart = now;
        var coverageEnd = now.AddHours(1);
        if (imported.Length != 0)
        {
            coverageStart = imported.Min(program => program.StartUtc);
            coverageEnd = imported.Max(program => program.EndUtc);
        }
        return new GuideImport
        {
            SourceId = sourceId,
            Channels = channels.Values.ToArray(),
            Programs = imported,
            CoverageStartUtc = coverageStart,
            CoverageEndUtc = coverageEnd,
            FetchedAtUtc = now,
            SupplementalXml = XmltvSupplementalMetadata.Create(rootAttributes, rootElements)
        };
    }

    private static void AddChannel(XElement element, GuideSourceId sourceId, XmltvGuideReadOptions options, Dictionary<string, GuideChannel> channels)
    {
        var id = element.Attribute("id")?.Value.Trim();
        if (string.IsNullOrEmpty(id) || id.Length > MaximumKeyLength || channels.ContainsKey(id) || options.IncludeChannel?.Invoke(id) == false)
        {
            return;
        }
        var displayNames = Elements(element, "display-name").Where(name => name.Value.Trim().Length > 0).ToArray();
        var lcn = Elements(element, "lcn").FirstOrDefault();
        var number = SelectNumber(lcn, displayNames) ?? Truncate(id, MaximumNumberLength);
        var selectedName = displayNames.FirstOrDefault(name => !IsChannelNumber(name.Value.Trim()) && !name.Value.Trim().StartsWith($"{number} ", StringComparison.OrdinalIgnoreCase))
            ?? displayNames.FirstOrDefault();
        var icon = Elements(element, "icon").FirstOrDefault();
        var preserved = element.Elements().Where(child => child != selectedName && child != icon && child != lcn).Select(child => new XElement(child)).ToArray();
        var owned = new List<(string Key, XElement Element)>();
        AddOwnedShell(owned, "display-name", selectedName);
        AddOwnedShell(owned, "icon", icon, "src");
        channels.Add(id, new GuideChannel
        {
            Id = new GuideChannelId(sourceId, id),
            Number = number,
            Name = Truncate(selectedName?.Value.Trim() ?? id, MaximumNameLength),
            ImageUrl = NullIfEmpty(icon?.Attribute("src")?.Value),
            SupplementalXml = XmltvSupplementalMetadata.Create(element.Attributes().Where(attribute => !IsUnqualifiedNamed(attribute, "id")), preserved, owned)
        });
    }

    private static string? SelectNumber(XElement? lcn, IReadOnlyList<XElement> displayNames)
    {
        var explicitNumber = lcn?.Value.Trim();
        if (!string.IsNullOrEmpty(explicitNumber) && explicitNumber.Length <= MaximumNumberLength)
        {
            return explicitNumber;
        }
        return displayNames.Select(name => name.Value.Trim()).FirstOrDefault(IsChannelNumber);
    }

    private static void AddProgram(XElement element, GuideSourceId sourceId, XmltvGuideReadOptions options, List<(string ChannelKey, GuideProgram Program)> programs)
    {
        var channel = element.Attribute("channel")?.Value.Trim();
        if (string.IsNullOrEmpty(channel) || options.IncludeChannel?.Invoke(channel) == false ||
            !TryParseTimestamp(element.Attribute("start")?.Value, out var start) ||
            !TryParseTimestamp(element.Attribute("stop")?.Value, out var stop) || stop <= start)
        {
            return;
        }
        var title = Elements(element, "title").FirstOrDefault(candidate => candidate.Value.Trim().Length > 0);
        if (title is null)
        {
            return;
        }
        if (programs.Count >= options.MaximumPrograms)
        {
            throw new InvalidDataException($"The guide contains more than {options.MaximumPrograms} programmes.");
        }
        var subtitle = Elements(element, "sub-title").FirstOrDefault();
        var description = Elements(element, "desc").FirstOrDefault();
        var icon = Elements(element, "icon").FirstOrDefault();
        var preserved = element.Elements().Where(child => child != title && child != subtitle && child != description && child != icon).Select(child => new XElement(child)).ToArray();
        var owned = new List<(string Key, XElement Element)>();
        AddOwnedShell(owned, "title", title);
        AddOwnedShell(owned, "sub-title", subtitle);
        AddOwnedShell(owned, "desc", description);
        AddOwnedShell(owned, "icon", icon, "src");
        var metadata = XmltvProgramMetadataProjector.CreateAndProject(
            element.Attributes().Where(attribute => !IsUnqualifiedNamed(attribute, "start") && !IsUnqualifiedNamed(attribute, "stop") && !IsUnqualifiedNamed(attribute, "channel")),
            preserved,
            owned,
            out var supplementalXml);
        programs.Add((channel, new GuideProgram
        {
            ChannelId = new GuideChannelId(sourceId, channel),
            StartUtc = start,
            EndUtc = stop,
            Title = Truncate(title.Value.Trim(), MaximumTitleLength),
            EpisodeTitle = NullIfEmpty(subtitle?.Value.Trim()),
            Synopsis = NullIfEmpty(description?.Value.Trim()),
            ImageUrl = NullIfEmpty(icon?.Attribute("src")?.Value),
            EpisodeNumber = SelectEpisodeNumber(element),
            OriginalAirdateUtc = ParseOriginalAirdate(ElementValue(element, "date")),
            IsFirstAiring = SelectFirstAiring(element),
            SeriesId = NullIfEmpty(ElementValue(element, "series-id")),
            Categories = Elements(element, "category").Select(category => category.Value.Trim()).Where(category => category.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Metadata = metadata,
            SupplementalXml = supplementalXml
        }));
    }

    private static bool? SelectFirstAiring(XElement element)
    {
        if (Elements(element, "new").Any())
        {
            return true;
        }
        if (Elements(element, "previously-shown").Any())
        {
            return false;
        }
        return null;
    }

    /// <summary>Prefers an on-screen episode number and otherwise formats a zero-based <c>xmltv_ns</c> value as <c>S01E02</c>.</summary>
    private static string? SelectEpisodeNumber(XElement element)
    {
        var numbers = Elements(element, "episode-num").ToArray();
        var onScreen = numbers.FirstOrDefault(number => string.Equals(number.Attribute("system")?.Value, "onscreen", StringComparison.OrdinalIgnoreCase));
        if (onScreen is not null)
        {
            return NullIfEmpty(onScreen.Value.Trim());
        }
        var xmltvNs = numbers.FirstOrDefault(number => string.Equals(number.Attribute("system")?.Value, "xmltv_ns", StringComparison.OrdinalIgnoreCase));
        return xmltvNs is null ? null : FormatXmltvNs(xmltvNs.Value);
    }

    private static string? FormatXmltvNs(string value)
    {
        var parts = value.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }
        var season = ParseZeroBased(parts[0]);
        var episode = ParseZeroBased(parts[1]);
        if (season is null && episode is null)
        {
            return null;
        }
        if (season is null)
        {
            return string.Create(CultureInfo.InvariantCulture, $"E{episode:00}");
        }
        if (episode is null)
        {
            return string.Create(CultureInfo.InvariantCulture, $"S{season:00}");
        }
        return string.Create(CultureInfo.InvariantCulture, $"S{season:00}E{episode:00}");
    }

    private static int? ParseZeroBased(string part)
    {
        var slash = part.IndexOf('/', StringComparison.Ordinal);
        var number = (slash < 0 ? part : part[..slash]).Trim();
        return int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value < 100_000 ? value + 1 : null;
    }

    /// <summary>Parses XMLTV <c>YYYYMMDDhhmm[ss] [±hhmm]</c> timestamps; values without an offset are UTC.</summary>
    private static bool TryParseTimestamp(string? value, out DateTimeOffset result)
    {
        result = default;
        var text = value.AsSpan().Trim();
        var digits = 0;
        while (digits < text.Length && digits < 14 && char.IsAsciiDigit(text[digits]))
        {
            digits++;
        }
        if (digits is not (12 or 14))
        {
            return false;
        }
        var format = digits == 14 ? "yyyyMMddHHmmss" : "yyyyMMddHHmm";
        if (!DateTime.TryParseExact(text[..digits], format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return false;
        }
        var offsetText = text[digits..].Trim();
        if (!TryParseOffset(offsetText, out var offset))
        {
            return false;
        }
        result = new DateTimeOffset(local, offset).ToUniversalTime();
        return true;
    }

    private static bool TryParseOffset(ReadOnlySpan<char> text, out TimeSpan offset)
    {
        offset = TimeSpan.Zero;
        if (text.IsEmpty || text is "Z" or "UTC" or "GMT")
        {
            return true;
        }
        if (text[0] is not ('+' or '-'))
        {
            return false;
        }
        var sign = text[0] == '-' ? -1 : 1;
        Span<char> digits = stackalloc char[4];
        var count = 0;
        foreach (var character in text[1..])
        {
            if (character == ':')
            {
                continue;
            }
            if (!char.IsAsciiDigit(character) || count == digits.Length)
            {
                return false;
            }
            digits[count++] = character;
        }
        if (count != 4)
        {
            return false;
        }
        var hours = int.Parse(digits[..2], NumberStyles.None, CultureInfo.InvariantCulture);
        var minutes = int.Parse(digits[2..], NumberStyles.None, CultureInfo.InvariantCulture);
        if (hours > 14 || minutes > 59)
        {
            return false;
        }
        offset = TimeSpan.FromMinutes(sign * ((hours * 60) + minutes));
        return true;
    }

    private static DateTimeOffset? ParseOriginalAirdate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 8 ||
            !DateTime.TryParseExact(value.AsSpan(0, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date))
        {
            return null;
        }
        return new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc));
    }

    private static bool IsChannelNumber(string value)
    {
        if (value.Length == 0 || value.Length > MaximumNumberLength || !char.IsAsciiDigit(value[0]) || !char.IsAsciiDigit(value[^1]))
        {
            return false;
        }
        var separators = 0;
        foreach (var character in value)
        {
            if (character is '.' or '-')
            {
                separators++;
            }
            else if (!char.IsAsciiDigit(character))
            {
                return false;
            }
        }
        return separators <= 1;
    }

    private static void AddOwnedShell(List<(string Key, XElement Element)> owned, string key, XElement? element, params string[] excludedAttributes)
    {
        if (element is null)
        {
            return;
        }
        var shell = new XElement(element.Name,
            element.Attributes().Where(attribute => attribute.Name.Namespace != XNamespace.None || !excludedAttributes.Contains(attribute.Name.LocalName, StringComparer.Ordinal)));
        if (shell.HasAttributes)
        {
            owned.Add((key, shell));
        }
    }

    private static string? ElementValue(XElement parent, string localName) => Elements(parent, localName).FirstOrDefault()?.Value.Trim();

    private static IEnumerable<XElement> Elements(XElement parent, string localName) => parent.Elements().Where(element => IsUnqualifiedNamed(element, localName));

    private static bool IsUnqualifiedNamed(XElement element, string localName) =>
        element.Name.Namespace == XNamespace.None && string.Equals(element.Name.LocalName, localName, StringComparison.Ordinal);

    private static bool IsUnqualifiedNamed(XAttribute attribute, string localName) =>
        attribute.Name.Namespace == XNamespace.None && string.Equals(attribute.Name.LocalName, localName, StringComparison.Ordinal);

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}
