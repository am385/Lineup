using System.Buffers;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml;
using Xunit;

namespace Lineup.Plugin.SiliconDust.GuideSource.Tests;

/// <summary>
/// Verifies normalization of SiliconDust XMLTV input.
/// </summary>
public class SiliconDustXmltvParserTests
{
    /// <summary>Verifies accepted timestamp lengths, offsets, padding and UTC boundary conversions.</summary>
    [Theory]
    [InlineData("20260914220000", "2026-09-14T22:00:00+00:00")]
    [InlineData("202609142200", "2026-09-14T22:00:00+00:00")]
    [InlineData("202609142200 -0400", "2026-09-14T22:00:00-04:00")]
    [InlineData(" 20260914220000 -0400 ", "2026-09-14T22:00:00-04:00")]
    [InlineData("\t20260914220000 +0530\t", "2026-09-14T22:00:00+05:30")]
    [InlineData("20260914220000 -03:30", "2026-09-14T22:00:00-03:30")]
    [InlineData("20260914220000 +05:30", "2026-09-14T22:00:00+05:30")]
    [InlineData("20260914220000 +5:30", "2026-09-14T22:00:00+05:30")]
    [InlineData("20240229000000 +1400", "2024-02-29T00:00:00+14:00")]
    [InlineData("20261231235959 -0400", "2026-12-31T23:59:59-04:00")]
    public void TryParseTimestamp_AcceptedFormats_PreservesValueAndOffset(string input, string expectedText)
    {
        // Arrange
        var parse = CreateTimestampParser();
        var expected = DateTimeOffset.Parse(expectedText, CultureInfo.InvariantCulture);

        // Act
        var accepted = parse(input, out var actual);

        // Assert
        Assert.True(accepted);
        Assert.Equal(expected, actual);
        Assert.Equal(expected.Offset, actual.Offset);
    }

    /// <summary>Verifies malformed, missing and oversized timestamps retain their rejection behavior.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    [InlineData("20260229000000 +0000")]
    [InlineData("20260914246000 +0000")]
    [InlineData("2026091422000")]
    [InlineData("202609142200000")]
    [InlineData("20260914220000 +1430")]
    [InlineData("20260914220000 -2400")]
    [InlineData("20260914220000 Z")]
    [InlineData("20260914220000 +00x0")]
    [InlineData("20260914220000 +0000suffix")]
    public void TryParseTimestamp_InvalidFormats_RejectsInput(string? input)
    {
        // Arrange
        var parse = CreateTimestampParser();

        // Act
        var accepted = parse(input, out var actual);

        // Assert
        Assert.False(accepted);
        Assert.Equal(default, actual);
    }

    /// <summary>Verifies unusual long timestamp shapes do not truncate input to the bounded normalization buffer.</summary>
    [Fact]
    public void TryParseTimestamp_OversizedInput_RejectsWithoutTruncation()
    {
        // Arrange
        var parse = CreateTimestampParser();
        var input = new string('9', 32768) + " +0000";

        // Act
        var accepted = parse(input, out var actual);

        // Assert
        Assert.False(accepted);
        Assert.Equal(default, actual);
    }

    /// <summary>Verifies date prefixes retain the existing assumed-UTC to local-wall-time then UTC-kind behavior.</summary>
    [Theory]
    [InlineData("20260901", 2026, 9, 1)]
    [InlineData("20260901suffix", 2026, 9, 1)]
    [InlineData("20260101extra", 2026, 1, 1)]
    [InlineData("20240229", 2024, 2, 29)]
    public void ParseOriginalAirdate_ValidPrefix_PreservesLocalWallTimePolicy(string input, int year, int month, int day)
    {
        // Arrange
        var parse = CreateAirdateParser();
        var utc = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
        var localWallTime = TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.Local);
        var expected = new DateTimeOffset(DateTime.SpecifyKind(localWallTime, DateTimeKind.Utc)).ToUnixTimeSeconds();

        // Act
        var actual = parse(input);

        // Assert
        Assert.Equal(expected, actual);
    }

    /// <summary>Verifies invalid prefixes stay absent rather than being trimmed or accepted as partial dates.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("        ")]
    [InlineData("2026090")]
    [InlineData("20260229")]
    [InlineData("20261301suffix")]
    [InlineData(" 20260901")]
    public void ParseOriginalAirdate_InvalidPrefix_ReturnsNull(string? input)
    {
        // Arrange
        var parse = CreateAirdateParser();

        // Act
        var actual = parse(input);

        // Assert
        Assert.Null(actual);
    }

    /// <summary>Verifies warmed timestamp normalization and original-airdate prefixes do not allocate temporary strings.</summary>
    [Fact]
    public void ParseDates_WarmedInputs_AvoidsTemporaryStrings()
    {
        // Arrange
        var timestamp = CreateTimestampParser();
        var airdate = CreateAirdateParser();
        long ParseDates()
        {
            timestamp(" 20260914220000 -0400 ", out var start);
            timestamp("\t20260914223000 -0400\t", out var stop);
            return start.Ticks ^ stop.Ticks ^ airdate("20260901suffix").GetValueOrDefault();
        }
        for (var index = 0; index < 128; index++) { ParseDates(); }

        // Act
        var before = GC.GetAllocatedBytesForCurrentThread();
        long checksum = 0;
        for (var index = 0; index < 1024; index++) { checksum ^= ParseDates(); }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.Equal(0, checksum);
        Assert.InRange(allocated, 0, 4096);
    }

    /// <summary>Verifies invalid timing is skipped while accepted date prefixes and supplemental content survive complete parsing.</summary>
    [Fact]
    public void Parse_TimestampDecisions_PreservesSkippingAndSupplementalData()
    {
        // Arrange
        const string xml = """
            <tv>
              <channel id="station"><lcn>7.1</lcn></channel>
              <programme start=" 202402290000 +0530 " stop="20240229003000 +05:30" channel="station">
                <title>Accepted</title><date> 20240229suffix </date><category>Drama</category>
              </programme>
              <programme start="20260229000000 +0000" stop="20260301003000 +0000" channel="station"><title>Invalid date</title></programme>
              <programme stop="20240229003000 +0000" channel="station"><title>Missing start</title></programme>
              <programme start="20240229003000 +0000" stop="20240229000000 +0000" channel="station"><title>Reversed</title></programme>
              <programme start="20240229000000 +0000" stop="20240229000000 +0000" channel="station"><title>Empty</title></programme>
            </tv>
            """;
        var utcAirdate = new DateTime(2024, 2, 29, 0, 0, 0, DateTimeKind.Utc);
        var expectedAirdate = new DateTimeOffset(DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utcAirdate, TimeZoneInfo.Local), DateTimeKind.Utc)).ToUnixTimeSeconds();

        // Act
        var snapshot = new SiliconDustXmltvParser().Parse(Encoding.UTF8.GetBytes(xml));

        // Assert
        var program = Assert.Single(Assert.Single(snapshot.Segments).Guide);
        Assert.Equal("Accepted", program.Title);
        Assert.Equal(new DateTimeOffset(2024, 2, 29, 0, 0, 0, TimeSpan.FromMinutes(330)).ToUnixTimeSeconds(), program.StartTime);
        Assert.Equal(program.StartTime + 1800, program.EndTime);
        Assert.Equal(expectedAirdate, program.OriginalAirdate);
        Assert.Contains("20240229suffix", program.SupplementalXml);
        Assert.Equal(["Drama"], program.Filter);
    }

    /// <summary>Verifies exact input segments and independently owned results for array-backed and hidden-array memory.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Parse_MemorySegments_PreserveDataAndOwnership(bool nonArray, bool sliced)
    {
        // Arrange
        const string xml = """
            <tv xmlns:vendor="urn:example:provider" source-info-name="Example">
              <vendor:root marker="root-marker" />
              <channel id="station" vendor:marker="channel-marker"><display-name>Channel</display-name><lcn>7.1</lcn></channel>
              <programme start="20260914220000 +0000" stop="20260914223000 +0000" channel="station" vendor:marker="program-marker">
                <title>Show &amp; More</title><desc>Description</desc><vendor:extra>kept</vendor:extra>
              </programme>
            </tv>
            """;
        var parser = new SiliconDustXmltvParser();
        var content = Encoding.UTF8.GetBytes(xml);
        var expected = JsonSerializer.Serialize(parser.Parse(content));
        var offset = sliced ? 17 : 0;
        var storage = new byte[content.Length + (sliced ? 41 : 0)];
        Array.Fill(storage, (byte)0xff);
        content.CopyTo(storage, offset);
        var original = storage.ToArray();
        using var owner = new ArrayHidingMemoryManager(storage);
        ReadOnlyMemory<byte> input = nonArray ? owner.Memory : storage;
        input = input.Slice(offset, content.Length);
        Assert.Equal(!nonArray, MemoryMarshal.TryGetArray(input, out _));

        // Act
        var result = parser.Parse(input);

        // Assert
        Assert.Equal(original, storage);
        var channel = Assert.Single(result.Segments);
        Assert.Equal("7.1", channel.GuideNumber);
        Assert.Equal("Show & More", Assert.Single(channel.Guide).Title);
        Assert.Contains("root-marker", result.SupplementalXml);
        Assert.Contains("channel-marker", channel.SupplementalXml);
        Assert.Contains("program-marker", Assert.Single(channel.Guide).SupplementalXml);

        // Act
        Array.Clear(storage);

        // Assert
        Assert.Equal(expected, JsonSerializer.Serialize(result));
    }

    /// <summary>Verifies sliced input retains XML byte-order and encoding detection.</summary>
    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    public void Parse_SlicedEncodedInput_PreservesByteOrderMarks(string encodingName)
    {
        // Arrange
        var encoding = Encoding.GetEncoding(encodingName);
        var content = encoding.GetPreamble().Concat(encoding.GetBytes("<tv><channel id=\"station\"><lcn>7.1</lcn><display-name>Caf\u00e9</display-name></channel></tv>")).ToArray();
        var storage = new byte[content.Length + 31];
        Array.Fill(storage, (byte)0xff);
        content.CopyTo(storage, 13);

        // Act
        var result = new SiliconDustXmltvParser().Parse(storage.AsMemory(13, content.Length));

        // Assert
        Assert.Equal("Caf\u00e9", Assert.Single(result.Segments).GuideName);
    }

    /// <summary>Verifies malformed XML and prohibited document types fail on both memory paths without modifying caller storage.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("<tv>")]
    [InlineData("<!DOCTYPE tv [<!ENTITY value \"unsafe\">]><tv>&value;</tv>")]
    public void Parse_InvalidMemorySegments_PreserveXmlFailures(string xml)
    {
        // Arrange
        var content = Encoding.UTF8.GetBytes(xml);
        var original = content.ToArray();
        using var owner = new ArrayHidingMemoryManager(content);
        var parser = new SiliconDustXmltvParser();

        // Act
        var arrayError = Record.Exception(() => parser.Parse(content));
        var nonArrayError = Record.Exception(() => parser.Parse(owner.Memory));

        // Assert
        Assert.IsType<XmlException>(arrayError);
        Assert.IsType<XmlException>(nonArrayError);
        Assert.Equal(original, content);
    }

    /// <summary>Verifies the existing non-XMLTV root failure is unchanged on both memory paths.</summary>
    [Fact]
    public void Parse_UnexpectedRoot_PreservesInvalidDataFailure()
    {
        // Arrange
        var content = Encoding.UTF8.GetBytes("<other />");
        using var owner = new ArrayHidingMemoryManager(content);
        var parser = new SiliconDustXmltvParser();

        // Act
        var arrayError = Record.Exception(() => parser.Parse(content));
        var nonArrayError = Record.Exception(() => parser.Parse(owner.Memory));

        // Assert
        Assert.IsType<InvalidDataException>(arrayError);
        Assert.IsType<InvalidDataException>(nonArrayError);
    }

    /// <summary>Verifies default memory still reaches the existing XML validation failure.</summary>
    [Fact]
    public void Parse_DefaultMemory_RejectsMissingDocument()
    {
        // Arrange
        var parser = new SiliconDustXmltvParser();

        // Act
        var error = Record.Exception(() => parser.Parse(default));

        // Assert
        Assert.IsType<XmlException>(error);
    }

    /// <summary>Verifies array-backed parsing avoids one document-sized allocation while the non-array fallback remains supported.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Parse_ArrayBackedInput_AvoidsDocumentSizedCopy(bool sliced)
    {
        // Arrange
        var content = Encoding.UTF8.GetBytes("<tv><!--" + new string('x', 128 * 1024) + "--><channel id=\"station\"><lcn>7.1</lcn></channel></tv>");
        var storage = new byte[content.Length + (sliced ? 41 : 0)];
        var offset = sliced ? 17 : 0;
        content.CopyTo(storage, offset);
        ReadOnlyMemory<byte> input = storage.AsMemory(offset, content.Length);
        using var owner = new ArrayHidingMemoryManager(storage);
        ReadOnlyMemory<byte> nonArray = owner.Memory.Slice(offset, content.Length);
        var parser = new SiliconDustXmltvParser();
        for (var index = 0; index < 8; index++)
        {
            parser.Parse(input);
            parser.Parse(nonArray);
        }

        // Act
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 8; index++)
        {
            parser.Parse(input);
        }
        var directAllocation = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 8; index++)
        {
            parser.Parse(nonArray);
        }
        var copiedAllocation = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.InRange(copiedAllocation - directAllocation, 8L * content.Length * 9 / 10, 8L * content.Length * 11 / 10);
    }

    /// <summary>
    /// Verifies that channel numbers and program metadata are mapped into provider-neutral guide models.
    /// </summary>
    [Fact]
    public void Parse_MapsChannelAndProgramMetadata()
    {
        // Arrange
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <tv source-info-name="HDHomeRun">
              <channel id="US123.hdhomerun.com">
                <display-name>WTEST</display-name>
                <display-name>7.1 WTEST</display-name>
                <lcn>7.1</lcn>
                <icon src="https://example.test/channel.png" />
              </channel>
              <programme start="20260914220000 -0400" stop="20260914223000 -0400" channel="US123.hdhomerun.com">
                <title lang="en">Test Show</title>
                <sub-title lang="en">Pilot</sub-title>
                <desc lang="en">Description</desc>
                <date>20250901</date>
                <category>Series</category>
                <category>Drama</category>
                <icon src="https://example.test/program.png" />
                <episode-num system="dd_progid">EP0001.0001</episode-num>
                <episode-num system="onscreen">S01E02</episode-num>
                <series-id>12345</series-id>
                <new />
              </programme>
            </tv>
            """;
        var parser = new SiliconDustXmltvParser();

        // Act
        var channel = Assert.Single(parser.Parse(Encoding.UTF8.GetBytes(xml)).Segments);

        // Assert
        var program = Assert.Single(channel.Guide);
        Assert.Equal("7.1", channel.GuideNumber);
        Assert.Equal("WTEST", channel.GuideName);
        Assert.Equal("https://example.test/channel.png", channel.ImageURL);
        Assert.Equal("Test Show", program.Title);
        Assert.Equal("Pilot", program.EpisodeTitle);
        Assert.Equal("Description", program.Synopsis);
        Assert.Equal("S01E02", program.EpisodeNumber);
        Assert.Equal("12345", program.SeriesID);
        Assert.Equal(1, program.First);
        Assert.Equal(["Series", "Drama"], program.Filter);
        Assert.Equal(new DateTimeOffset(2026, 9, 14, 22, 0, 0, TimeSpan.FromHours(-4)).ToUnixTimeSeconds(), program.StartTime);
    }

    /// <summary>
    /// Verifies that unsafe document types are rejected.
    /// </summary>
    [Fact]
    public void Parse_RejectsDocumentTypeDefinitions()
    {
        // Arrange
        const string xml = """<!DOCTYPE tv [<!ENTITY value "unsafe">]><tv>&value;</tv>""";
        var parser = new SiliconDustXmltvParser();

        // Act
        var action = () => parser.Parse(Encoding.UTF8.GetBytes(xml));

        // Assert
        Assert.Throws<System.Xml.XmlException>(action);
    }

    /// <summary>
    /// Verifies that station IDs shared by simulcast channels retain every logical channel number.
    /// </summary>
    [Fact]
    public void Parse_FansSharedStationProgramsOutToEveryLogicalChannel()
    {
        // Arrange
        const string xml = """
            <tv>
              <channel id="shared"><display-name>Primary</display-name><lcn>7.1</lcn></channel>
              <channel id="shared"><display-name>Simulcast</display-name><lcn>107.1</lcn></channel>
              <programme start="20260914220000 +0000" stop="20260914223000 +0000" channel="shared">
                <title>Shared Show</title>
              </programme>
            </tv>
            """;
        var parser = new SiliconDustXmltvParser();

        // Act
        var channels = parser.Parse(Encoding.UTF8.GetBytes(xml)).Segments;

        // Assert
        Assert.Equal(["7.1", "107.1"], channels.Select(channel => channel.GuideNumber));
        Assert.All(channels, channel => Assert.Equal("Shared Show", Assert.Single(channel.Guide).Title));
    }

    /// <summary>
    /// Verifies distinct station identities sharing a logical channel number are not silently merged.
    /// </summary>
    [Fact]
    public void Parse_DifferentStationsWithSameNumber_RetainsBothCandidates()
    {
        // Arrange
        const string xml = """
            <tv>
              <channel id="station-a"><display-name>Station A</display-name><lcn>7.1</lcn></channel>
              <channel id="station-b"><display-name>Station B</display-name><lcn>7.1</lcn></channel>
              <programme start="20260914220000 +0000" stop="20260914223000 +0000" channel="station-a">
                <title>Show A</title>
              </programme>
              <programme start="20260914223000 +0000" stop="20260914230000 +0000" channel="station-b">
                <title>Show B</title>
              </programme>
            </tv>
            """;
        var parser = new SiliconDustXmltvParser();

        // Act
        var channels = parser.Parse(Encoding.UTF8.GetBytes(xml)).Segments;

        // Assert
        Assert.Equal(2, channels.Count);
        Assert.All(channels, channel => Assert.Equal("7.1", channel.GuideNumber));
        Assert.Equal(2, channels.Select(channel => channel.ProviderKey).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(channels, channel => channel.GuideName == "Station A" && Assert.Single(channel.Guide).Title == "Show A");
        Assert.Contains(channels, channel => channel.GuideName == "Station B" && Assert.Single(channel.Guide).Title == "Show B");
    }

    /// <summary>
    /// Verifies minimal source data does not allocate empty supplemental envelopes.
    /// </summary>
    [Fact]
    public void Parse_MinimalTypedData_LeavesSupplementalMetadataNull()
    {
        // Arrange
        const string xml = """
            <tv>
              <channel id="station"><display-name>Channel</display-name><lcn>7.1</lcn></channel>
              <programme start="20260914220000 +0000" stop="20260914223000 +0000" channel="station"><title>Show</title></programme>
            </tv>
            """;
        var parser = new SiliconDustXmltvParser();

        // Act
        var result = parser.Parse(Encoding.UTF8.GetBytes(xml));

        // Assert
        Assert.Null(result.SupplementalXml);
        var channel = Assert.Single(result.Segments);
        Assert.Null(channel.SupplementalXml);
        Assert.Null(Assert.Single(channel.Guide).SupplementalXml);
    }

    private static TimestampParser CreateTimestampParser() =>
        typeof(SiliconDustXmltvParser).GetMethod("TryParseTimestamp", BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<TimestampParser>();

    private static Func<string?, long?> CreateAirdateParser() =>
        typeof(SiliconDustXmltvParser).GetMethod("ParseOriginalAirdate", BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<Func<string?, long?>>();

    private delegate bool TimestampParser(string? value, out DateTimeOffset result);

    private sealed class ArrayHidingMemoryManager(byte[] content) : MemoryManager<byte>
    {
        /// <inheritdoc />
        public override Span<byte> GetSpan() => content;
        /// <inheritdoc />
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void Unpin() { }
        /// <inheritdoc />
        protected override void Dispose(bool disposing) { }
    }
}
