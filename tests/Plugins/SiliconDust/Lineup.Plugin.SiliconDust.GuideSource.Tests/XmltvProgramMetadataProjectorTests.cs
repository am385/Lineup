using System.Text.Json;
using System.Xml.Linq;
using Lineup.Core.Extensibility.Guides;
using Xunit;

namespace Lineup.Plugin.SiliconDust.GuideSource.Tests;

/// <summary>Verifies direct envelope projection retains persisted XML normalization and independent ownership.</summary>
public sealed class XmltvProgramMetadataProjectorTests
{
    /// <summary>Verifies compact and whitespace-preserving metadata match the persisted-input route without sharing caller state.</summary>
    [Theory]
    [InlineData("<programme />")]
    [InlineData("<programme><date>20260901</date></programme>")]
    [InlineData("<programme><unknown><title>not official</title></unknown></programme>")]
    [InlineData("<programme xmlns:v='urn:vendor'><v:title>vendor</v:title><v:category>vendor</v:category><category>official</category></programme>")]
    [InlineData("<programme><title>A <b>B</b> C</title><title>second</title><desc>  <b> </b>  </desc></programme>")]
    [InlineData("<programme><title><b>A</b> <i>B</i></title><title> </title><desc><![CDATA[ ]]><b>B</b> </desc></programme>")]
    [InlineData("<programme><title><![CDATA[ A\r\nB\rC ]]></title><desc>A&#13;B&#10;C</desc></programme>")]
    [InlineData("<programme xml:space='preserve'><title> <b>A</b> </title><category>   </category></programme>")]
    [InlineData("<programme><title xml:space='preserve'> <b>A</b> </title><title> <b>B</b> </title></programme>")]
    [InlineData("<programme><title xmlns='urn:vendor'>not official</title><title xmlns=''>official</title></programme>")]
    [InlineData("<programme pdc-start='a&#13;b' vps-start='v' showview='s' videoplus='p' clumpidx='c'><keyword xml:lang='fr' lang='en'> &amp;&lt; </keyword></programme>")]
    [InlineData("""
        <programme pdc-start="p" vps-start="v" showview="s" videoplus="p" clumpidx="c">
          <credits><director> D </director><actor role="Lead" guest="yes"> A </actor><unknown> U </unknown></credits>
          <episode-num system="xmltv_ns">0.1.0</episode-num><episode-num system="onscreen">S1E2</episode-num>
          <rating system="MPAA"><value>TV-14</value><icon src="rating.png" width="2" height="3" /></rating>
          <star-rating system="score"><value>8/10</value></star-rating>
          <language lang="en">English</language><orig-language>French</orig-language><country>US</country>
          <keyword>one</keyword><keyword>two</keyword><title lang="es">Alternate</title><sub-title>Pilot</sub-title><desc>Synopsis</desc>
          <category>Drama</category><url system="home">https://example.invalid</url><review type="text" source="s" reviewer="r" xml:lang="en">Review</review>
          <image type="poster" size="large" orient="P" system="uri" id="i">image.png</image><icon src="icon.png" width="10" height="20" />
          <length units="minutes">30</length><length units="minutes">60</length>
          <video><present>yes</present><colour>yes</colour><aspect>16:9</aspect><quality>HD</quality></video>
          <audio><present>yes</present><stereo>stereo</stereo></audio>
          <subtitles type="onscreen"><language lang="es">Spanish</language></subtitles>
          <previously-shown start="date" channel="station" /><premiere lang="en">First</premiere><last-chance>Last</last-chance><new /><live />
        </programme>
        """)]
    public void CreateAndProject_SelectedContent_MatchesPersistedProjection(string xml)
    {
        foreach (var options in new[] { LoadOptions.None, LoadOptions.PreserveWhitespace })
        {
            // Arrange
            var source = XElement.Parse(xml, options);
            var original = source.ToString(SaveOptions.DisableFormatting);
            (string Key, XElement Element)[] owned =
            [
                ("title", new XElement("title", new XAttribute(XNamespace.Xml + "lang", "fr"), new XAttribute("lang", "en"))),
                ("sub-title", new XElement("sub-title", new XAttribute("lang", "es"))),
                ("desc", new XElement("desc", new XAttribute("lang", "de"))),
                ("title", new XElement("title", new XAttribute("lang", "ignored")))
            ];
            var expectedXml = XmltvSupplementalMetadata.Create(source.Attributes(), source.Elements(), owned);
            var expectedMetadata = JsonSerializer.Serialize(XmltvProgramMetadataProjector.Project(expectedXml));

            // Act
            var metadata = XmltvProgramMetadataProjector.CreateAndProject(source.Attributes(), source.Elements(), owned, out var persisted);
            var actualMetadata = JsonSerializer.Serialize(metadata);
            var unchanged = source.ToString(SaveOptions.DisableFormatting);
            source.RemoveAll();
            owned[0].Element.SetAttributeValue(XNamespace.Xml + "lang", "changed");

            // Assert
            Assert.Equal(expectedXml, persisted);
            Assert.Equal(expectedMetadata, actualMetadata);
            Assert.Equal(original, unchanged);
            Assert.Equal(actualMetadata, JsonSerializer.Serialize(metadata));
            Assert.Equal(expectedXml, persisted);
        }
    }

    /// <summary>Verifies the combined path retains the literal persisted format of the previous writer.</summary>
    [Fact]
    public void CreateAndProject_PersistedEnvelope_MatchesLegacyBytes()
    {
        // Arrange
        var source = XElement.Parse("""<programme pdc-start="a&#x9;b&#xA;c&#xD;d"><category><![CDATA[News & Weather]]></category><new /></programme>""");
        const string expected = """<supplemental xmlns="urn:lineup:xmltv-supplemental:v1"><attributes><attribute name="pdc-start" namespace="" value="a&#x9;b&#xA;c&#xD;d" /></attributes>"""
            + """<elements><category xmlns=""><![CDATA[News & Weather]]></category><new xmlns="" /></elements></supplemental>""";

        // Act
        _ = XmltvProgramMetadataProjector.CreateAndProject(source.Attributes(), source.Elements(), null, out var persisted);

        // Assert
        Assert.Equal(expected, persisted);
    }

    /// <summary>Verifies constructed carriage returns and mixed whitespace retain save/reload behavior.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateAndProject_ConstructedText_MatchesSerializedNormalization(bool preserve)
    {
        // Arrange
        var title = new XElement("title", new XText(" A\r\nB\rC "), new XElement("b", "bold"), new XText(" \r\n "));
        if (preserve)
        {
            title.SetAttributeValue(XNamespace.Xml + "space", "preserve");
        }
        var elements = new[] { title, new XElement("desc", new XCData("A\r\nB\rC")), new XElement("category", new XText(" \r\n ")) };
        var expectedXml = XmltvSupplementalMetadata.Create(elements: elements);
        var expectedMetadata = JsonSerializer.Serialize(XmltvProgramMetadataProjector.Project(expectedXml));

        // Act
        var metadata = XmltvProgramMetadataProjector.CreateAndProject(null, elements, null, out var persisted);

        // Assert
        Assert.Equal(expectedXml, persisted);
        Assert.Equal(expectedMetadata, JsonSerializer.Serialize(metadata));
    }

    /// <summary>Verifies empty envelopes retain null persisted and structured results.</summary>
    [Fact]
    public void CreateAndProject_Empty_ReturnsNull()
    {
        // Arrange
        var expected = XmltvProgramMetadataProjector.Project(null);

        // Act
        var metadata = XmltvProgramMetadataProjector.CreateAndProject(null, null, null, out var persisted);

        // Assert
        Assert.Null(expected);
        Assert.Null(metadata);
        Assert.Null(persisted);
    }

    /// <summary>Verifies persisted-input validation remains explicit for unsupported, malformed and DTD content.</summary>
    [Theory]
    [InlineData("<other />")]
    [InlineData("<supplemental")]
    [InlineData("<!DOCTYPE supplemental [<!ENTITY x 'value'>]><supplemental>&x;</supplemental>")]
    public void Project_InvalidPersistedInput_Throws(string content)
    {
        // Arrange
        var project = () => XmltvProgramMetadataProjector.Project(content);

        // Act
        var exception = Record.Exception(project);

        // Assert
        Assert.IsType<InvalidDataException>(exception);
    }

    /// <summary>Verifies combined construction avoids the persisted-envelope text reader on the date-only import path.</summary>
    [Fact]
    public void CreateAndProject_WarmedDateEnvelope_ReducesAllocation()
    {
        // Arrange
        XElement[] elements = [new("date", "20260901")];
        for (var index = 0; index < 64; index++)
        {
            _ = XmltvProgramMetadataProjector.Project(XmltvSupplementalMetadata.Create(elements: elements));
            _ = XmltvProgramMetadataProjector.CreateAndProject(null, elements, null, out _);
        }
        const int count = 128;

        // Act
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < count; index++)
        {
            _ = XmltvProgramMetadataProjector.Project(XmltvSupplementalMetadata.Create(elements: elements));
        }
        var separateBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < count; index++)
        {
            _ = XmltvProgramMetadataProjector.CreateAndProject(null, elements, null, out _);
        }
        var combinedBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.InRange(combinedBytes, 1, separateBytes * 80 / 100);
    }
}
