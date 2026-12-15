using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Signet.Services;

/// <summary>
/// Windows-only: token artwork rewritten into the SVG 1.1 that Direct2D (<c>SvgImageSource</c>) draws.
/// Direct2D reads a picture embedded in an <c>&lt;image&gt;</c> from <c>xlink:href</c> alone and silently
/// skips one named by SVG 2's plain <c>href</c>, so an on-chain NFT that wraps a PNG that way
/// (Quantumnet's BORING FACTORY pixels) came out as its bare background. The Mac's NSImage
/// takes both forms.
/// </summary>
public static class SvgCompatibility
{
    private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";

    /// <summary>
    /// <c>svg</c> with every plain <c>href</c> repeated as <c>xlink:href</c>, and a document that has a
    /// <c>viewBox</c> sized to <c>pixels</c> on its long edge, so that a 9 × 9 drawing is not rasterised at
    /// 9 × 9. Anything that does not parse as an SVG document is returned as it came.
    /// </summary>
    public static byte[] ForDirect2D(byte[] svg, int pixels)
    {
        XDocument document;
        try
        {
            // Untrusted: no DTD is processed and nothing outside the document is resolved.
            using var reader = XmlReader.Create(new MemoryStream(svg), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException) { return svg; }
        if (document.Root is not { Name.LocalName: "svg" } root) return svg;

        foreach (var element in root.Descendants())
            if (element.Attribute("href") is { } href && element.Attribute(XLink + "href") is null)
                element.SetAttributeValue(XLink + "href", href.Value);
        // Declared by its usual prefix: the serialiser would otherwise invent one.
        if (root.GetPrefixOfNamespace(XLink) is null) root.SetAttributeValue(XNamespace.Xmlns + "xlink", XLink.NamespaceName);

        if (SizeOf(root) is var (width, height))
        {
            var scale = pixels / Math.Max(width, height);
            root.SetAttributeValue("width", (width * scale).ToString("0.###", CultureInfo.InvariantCulture));
            root.SetAttributeValue("height", (height * scale).ToString("0.###", CultureInfo.InvariantCulture));
        }

        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
            document.Save(writer);
        return output.ToArray();
    }

    /// <summary>
    /// The proportions of a document that scales (one with a <c>viewBox</c>): its own width and height
    /// when both are plain numbers, else the <c>viewBox</c>'s. Null when it has no usable <c>viewBox</c>.
    /// </summary>
    private static (double Width, double Height)? SizeOf(XElement root)
    {
        var box = ((string?)root.Attribute("viewBox") ?? "").Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (box.Length != 4 || Length(box[2]) is not { } boxWidth || Length(box[3]) is not { } boxHeight) return null;
        return Length((string?)root.Attribute("width")) is { } width && Length((string?)root.Attribute("height")) is { } height
            ? (width, height)
            : (boxWidth, boxHeight);
    }

    private static double? Length(string? text)
    {
        var number = (text ?? "").Trim();
        if (number.EndsWith("px", StringComparison.Ordinal)) number = number[..^2];
        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value > 0 ? value : null;
    }
}
