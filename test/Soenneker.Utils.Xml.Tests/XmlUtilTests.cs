using System.Text;
using System.Xml.Serialization;
using AwesomeAssertions;
using Soenneker.Tests.HostedUnit;


namespace Soenneker.Utils.Xml.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class XmlUtilTests : HostedUnitTest
{
    public XmlUtilTests(Host host) : base(host)
    {
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void Plain_utf8_preserves_markup_and_stream_ownership(bool leaveOpen)
    {
        static void Write(System.Xml.XmlWriter writer, string text)
        {
            writer.WriteStartElement("Root");
            writer.WriteElementString("Text", text);
            writer.WriteElementString("Empty", "");
            writer.WriteEndElement();
        }

        const string value = "two words \u00e9 \U0001f680";
        string expected = XmlUtil.SerializeWithWriter(value, Write, removeXsiNilElements: false)!;
        XmlUtil.SerializeWithWriter(value, Write).Should().Be(expected);
        using var destination = new System.IO.MemoryStream();
        XmlUtil.SerializeWithWriter(value, destination, Write, leaveOpen: leaveOpen);

        destination.CanWrite.Should().Be(leaveOpen);
        destination.ToArray().Should().Equal(Encoding.UTF8.GetBytes(expected));
    }

    [Test]
    [Arguments("a & b < c > d", "a &amp; b &lt; c &gt; d")]
    [Arguments("&&<>", "&amp;&amp;&lt;&gt;")]
    public void Escaped_text_preserves_writer_output(string value, string expected)
    {
        string? result = XmlUtil.SerializeWithWriter(value, static (writer, text) => writer.WriteElementString("Root", text));
        result.Should().EndWith($"<Root>{expected}</Root>");
    }

    [Test]
    public void Escaped_text_before_numeric_references_and_nil_elements_still_uses_the_filter()
    {
        const string raw = "<Root>&amp;&lt;&gt;&#65;<B nil='true'>omit</B></Root>";
        XmlUtil.SerializeWithWriter(raw, static (writer, text) => writer.WriteRaw(text)).Should().EndWith("<Root>&amp;&lt;&gt;A</Root>");
    }

    [Test]
    public void Noncanonical_markup_and_nested_nil_attributes_still_use_the_filter()
    {
        const string raw = "<Root><A/><B nil='T'>omit</B><C>&#65;</C><D>raw > text</D></Root>";
        string? result = XmlUtil.SerializeWithWriter(raw, static (writer, text) => writer.WriteRaw(text));
        result.Should().EndWith("<Root><A /><C>A</C><D>raw &gt; text</D></Root>");
    }

    [Test]
    public void Appending_to_a_stream_preserves_existing_bytes_and_omits_a_second_preamble()
    {
        using var output = new System.IO.MemoryStream();
        output.WriteByte(42);
        XmlUtil.SerializeWithWriter("text", output, static (writer, value) => writer.WriteElementString("Value", value), leaveOpen: true);
        Encoding.UTF8.GetString(output.ToArray()).Should().StartWith("*<?xml");
    }

    [Test]
    public void Reader_consumes_all_leading_byte_order_marks()
    {
        string? value = XmlUtil.DeserializeWithReader("\ufeff\ufeff<Value>text</Value>", static reader =>
        {
            reader.MoveToContent();
            return reader.ReadElementContentAsString();
        });
        value.Should().Be("text");
    }

    [Test]
    public void Serialize_removes_xsi_nil_elements_by_default()
    {
        var xml = XmlUtil.Serialize(new Sample
        {
            Required = "hello",
            Optional = null
        }, Encoding.UTF8, removeNamespaces: true, removeXsiNilElements: true);

        xml.Should().NotBeNull();
        xml.Should().NotContain("nil=\"true\"");
        xml.Should().NotContain("nil=\"1\"");
        xml.Should().NotContain("<Optional");
        xml.Should().Contain("<Required>hello</Required>");
    }

    [Test]
    public void Serialize_keeps_xsi_nil_elements_when_disabled()
    {
        var xml = XmlUtil.Serialize(new Sample
        {
            Required = "hello",
            Optional = null
        }, Encoding.UTF8, removeNamespaces: true, removeXsiNilElements: false);

        xml.Should().NotBeNull();
        (xml.Contains("nil=\"true\"") || xml.Contains("nil=\"1\"")).Should().BeTrue();
        xml.Should().Contain("<Optional");
        xml.Should().Contain("<Required>hello</Required>");
    }

    [Test]
    public void Deserialize_round_trip()
    {
        var original = new Sample
        {
            Required = "req",
            Optional = "opt"
        };

        var xml = XmlUtil.Serialize(original, Encoding.UTF8, removeNamespaces: true, removeXsiNilElements: true);
        var result = XmlUtil.Deserialize<Sample>(xml);

        result.Should().NotBeNull();
        result!.Required.Should().Be(original.Required);
        result.Optional.Should().Be(original.Optional);
    }
}

[XmlRoot("Sample")]
public class Sample
{
    [XmlElement("Required")]
    public string Required { get; set; } = string.Empty;

    [XmlElement("Optional", IsNullable = true)]
    public string? Optional { get; set; }
}
