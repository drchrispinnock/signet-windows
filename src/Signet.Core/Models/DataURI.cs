using System.Text;
using Signet.Services;

namespace Signet.Models;

/// <summary>
/// An inline image carried in a <c>data:</c> URI (RFC 2397), as fully on-chain NFTs give their
/// artwork: <c>data:image/svg+xml;base64,…</c>, or the SVG itself, percent-encoded or as is
/// (<c>data:image/svg+xml;utf8,&lt;svg …&gt;</c>). Nothing is fetched: the bytes are in the metadata.
///
/// Only image types are accepted, and at most <c>MaxBytes</c> once decoded (the same cap as a
/// downloaded artwork), so a token's metadata cannot hand the decoder anything else.
/// </summary>
public sealed record DataURI
{
    public string MimeType { get; }
    public byte[] Data { get; }

    public const int MaxBytes = ImageLoader.MaxBytes;

    /// <summary>What a tile can show. Windows: SVG is drawn by <c>SvgImageSource</c>, the rest by Windows Imaging Component.</summary>
    public static readonly IReadOnlySet<string> ImageTypes = new HashSet<string>
    {
        "image/svg+xml", "image/png", "image/jpeg", "image/jpg", "image/gif",
        "image/webp", "image/avif", "image/bmp", "image/tiff", "image/heic",
    };

    private DataURI(string mimeType, byte[] data)
    {
        MimeType = mimeType;
        Data = data;
    }

    /// <summary>
    /// The image in <c>text</c>, or <c>null</c> when it is not a well-formed <c>data:</c> URI of an image type
    /// within the size limit.
    /// </summary>
    public static DataURI? Parse(string text, int maxBytes = MaxBytes)
    {
        // Percent-encoding at most triples the bytes; anything longer cannot fit.
        if (Encoding.UTF8.GetByteCount(text) > (long)maxBytes * 3 + 1024) return null;
        var trimmed = text.Trim();
        var comma = trimmed.IndexOf(',');
        if (!trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || comma < 0) return null;
        var header = trimmed[5..comma];
        var payload = trimmed[(comma + 1)..];

        var parameters = header.Split(';').Select(p => p.Trim().ToLowerInvariant()).ToList();
        var mime = parameters[0];
        if (!ImageTypes.Contains(mime)) return null;
        var isBase64 = parameters.Skip(1).Contains("base64");

        byte[]? data;
        if (isBase64)
        {
            // Whitespace is ignored; a percent-encoded `=` or `+` is undone; padding is optional.
            var base64 = new string(payload.Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (base64.Contains('%')) base64 = Unescaped(base64);
            base64 = base64.Replace('-', '+').Replace('_', '/');
            var remainder = base64.Length % 4;
            if (remainder == 1) return null;
            if (remainder > 0) base64 += new string('=', 4 - remainder);
            try { data = Convert.FromBase64String(base64); }
            catch (FormatException) { data = null; }
        }
        else
        {
            data = Encoding.UTF8.GetBytes(Unescaped(payload));
        }
        if (data is null || data.Length == 0 || data.Length > maxBytes) return null;
        return new DataURI(mime == "image/jpg" ? "image/jpeg" : mime, data);
    }

    /// <summary>
    /// Upstream's <c>removingPercentEncoding ?? text</c>. Windows: an escape that is not valid UTF-8
    /// is left as it was rather than the whole text.
    /// </summary>
    private static string Unescaped(string text) => text.Contains('%') ? Uri.UnescapeDataString(text) : text;

    /// <summary>The image in a <c>data:</c> URL, as <c>url</c> made it (upstream's <c>init?(url:)</c>).</summary>
    public static DataURI? FromURL(Uri url) => IsDataURL(url) ? Parse(url.OriginalString) : null;

    /// <summary>
    /// The same image in one canonical form, <c>data:&lt;type&gt;;base64,&lt;bytes&gt;</c>, which <c>Uri</c>
    /// always accepts (a raw SVG has spaces and angle brackets that it would escape).
    /// </summary>
    public Uri? Url => Uri.TryCreate($"data:{MimeType};base64,{Convert.ToBase64String(Data)}", UriKind.Absolute, out var url) ? url : null;

    /// <summary><c>uri</c> as a canonical <c>data:</c> URL, or <c>null</c> when it is not an inline image.</summary>
    public static Uri? ImageURLFor(string uri) => Parse(uri)?.Url;

    public static bool IsDataURL(Uri url) => url.IsAbsoluteUri && url.Scheme.Equals("data", StringComparison.OrdinalIgnoreCase);

    public bool Equals(DataURI? other) => other is not null && MimeType == other.MimeType && Data.AsSpan().SequenceEqual(other.Data);

    public override int GetHashCode() => HashCode.Combine(MimeType, Data.Length);
}
