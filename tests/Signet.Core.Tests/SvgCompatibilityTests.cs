using System.Text;
using System.Xml.Linq;
using Signet.Services;

namespace Signet.Tests;

/// <summary>Windows-only: SVG artwork rewritten into what Direct2D draws.</summary>
public class SvgCompatibilityTests
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";

    private static string Rewritten(string svg, int pixels = 280) => Encoding.UTF8.GetString(SvgCompatibility.ForDirect2D(Encoding.UTF8.GetBytes(svg), pixels));

    /// <summary>The shape of the BORING FACTORY pixels: a PNG sprite sheet under a plain <c>href</c>, and no size.</summary>
    [Fact]
    public void GivesAnEmbeddedPictureItsXlinkHref()
    {
        var text = Rewritten("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 9 9"><rect width="9" height="9" fill="#fff"/><g><image href="data:image/png;base64,AAAA" width="54" height="9"><animate attributeName="x"/></image></g></svg>""");
        Assert.Contains("xlink:href=\"data:image/png;base64,AAAA\"", text, StringComparison.Ordinal);
        Assert.NotEqual('﻿', text[0]);
        var root = XDocument.Parse(text).Root!;
        Assert.Equal(("280", "280"), ((string?)root.Attribute("width"), (string?)root.Attribute("height")));
        Assert.Equal("54", (string?)root.Descendants(Svg + "image").Single().Attribute("width"));
    }

    [Fact]
    public void KeepsAnXlinkHrefAndTheProportions()
    {
        var root = XDocument.Parse(Rewritten("""<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="18" height="9px" viewBox="0 0 18 9"><image href="b" xlink:href="a"/></svg>""")).Root!;
        Assert.Equal("a", (string?)root.Descendants(Svg + "image").Single().Attribute(XLink + "href"));
        Assert.Equal(("280", "140"), ((string?)root.Attribute("width"), (string?)root.Attribute("height")));
    }

    /// <summary>Without a <c>viewBox</c> a new size would crop the drawing rather than scale it.</summary>
    [Fact]
    public void LeavesTheSizeOfADocumentWithoutAViewBox()
    {
        var root = XDocument.Parse(Rewritten("""<svg xmlns="http://www.w3.org/2000/svg" width="32" height="16"/>""")).Root!;
        Assert.Equal(("32", "16"), ((string?)root.Attribute("width"), (string?)root.Attribute("height")));
    }

    [Theory]
    [InlineData("<svg")]
    [InlineData("<?xml version=\"1.0\"?><html/>")]
    [InlineData("<!DOCTYPE svg [<!ENTITY a \"b\">]><svg xmlns=\"http://www.w3.org/2000/svg\">&a;</svg>")]
    public void ReturnsWhatItCannotReadAsItCame(string text) => Assert.Equal(text, Rewritten(text));
}
