using System.Text;
using Signet.Models;
using Signet.Services;

namespace Signet.Tests;

/// <summary>
/// Fully on-chain NFTs carry their artwork inline as <c>data:</c> URIs; Signet shows them without
/// a request, and lists tokens whose artwork it cannot show rather than dropping them.
/// </summary>
public class DataURITests
{
    private const string Svg = """<svg xmlns="http://www.w3.org/2000/svg" width="32" height="16"><rect width="32" height="16" fill="red"/></svg>""";
    private static string SvgBase64 => "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(Svg));
    private static byte[] SvgBytes => Encoding.UTF8.GetBytes(Svg);

    /// <summary>The fixture with the SVG data URI in place of its marker.</summary>
    private static string Inline(string json) => json.Replace("SVG_DATA_URI", SvgBase64, StringComparison.Ordinal);

    /// <summary>Foundation's <c>addingPercentEncoding(withAllowedCharacters: .alphanumerics)</c>.</summary>
    private static string PercentEncoded(string text) =>
        string.Concat(Encoding.UTF8.GetBytes(text).Select(b => char.IsAsciiLetterOrDigit((char)b) ? ((char)b).ToString() : $"%{b:X2}"));

    [Fact]
    public void ParsesBase64PercentEncodedAndRawImages()
    {
        var base64 = DataURI.Parse(SvgBase64);
        Assert.NotNull(base64);
        Assert.True(base64.MimeType == "image/svg+xml" && base64.Data.SequenceEqual(SvgBytes));
        var percent = DataURI.Parse("data:image/svg+xml;charset=utf-8," + PercentEncoded(Svg));
        Assert.Equal(SvgBytes, percent?.Data);
        var raw = DataURI.Parse("data:image/svg+xml;utf8," + Svg);
        Assert.Equal(SvgBytes, raw?.Data);
        // Upper case, surrounding whitespace, unpadded and line-wrapped base64.
        var unpadded = SvgBase64.Replace("=", "", StringComparison.Ordinal);
        Assert.Equal(SvgBytes, DataURI.Parse("  DATA:IMAGE/SVG+XML;BASE64," + unpadded["data:image/svg+xml;base64,".Length..] + "\n")?.Data);
        // The canonical URL round-trips.
        var url = base64.Url;
        Assert.NotNull(url);
        Assert.Equal(base64, DataURI.FromURL(url));
        Assert.Equal(url, DataURI.ImageURLFor("data:image/svg+xml;utf8," + Svg));
    }

    [Theory]
    [InlineData("data:text/html;base64,PGgxPmhpPC9oMT4=")]
    [InlineData("data:,hello")]
    [InlineData("data:image/svg+xml;base64,")]
    [InlineData("data:image/svg+xml;base64,!!!")]
    [InlineData("data:image/png;base64")]
    [InlineData("image/png;base64,AAAA")]
    [InlineData("https://example.org/a.png")]
    public void RefusesWhatIsNotAnInlineImage(string uri) => Assert.Null(DataURI.Parse(uri));

    [Fact]
    public void RefusesAnImageOverTheLimit()
    {
        var big = "data:image/png;base64," + Convert.ToBase64String(new byte[101]);
        Assert.Null(DataURI.Parse(big, maxBytes: 100));
        Assert.NotNull(DataURI.Parse(big, maxBytes: 101));
    }

    [Fact]
    public void AnInlineImageIsItsOwnSingleCandidate()
    {
        var urls = IPFS.CandidateURLs(SvgBase64);
        Assert.True(urls.Count == 1 && DataURI.IsDataURL(urls[0]));
        Assert.Empty(IPFS.CandidateURLs("data:text/html;base64,PGgxPmhpPC9oMT4="));
    }

    [Fact]
    public async Task LoadsAnInlineSVGWithoutARequest()
    {
        var count = 0;
        var loader = new ImageLoader(fetch: _ => { Interlocked.Increment(ref count); return Task.FromResult<ImageLoader.Fetch>(new ImageLoader.Fetch.Unavailable()); });
        var image = await loader.ImageFor(IPFS.CandidateURLs(SvgBase64), maxPixelSize: 100);
        Assert.NotNull(image);
        Assert.Equal(0, count);
        Assert.True(ImageLoader.CacheKeyFor(DataURI.ImageURLFor(SvgBase64)!).Length < 100);
    }

    [Fact]
    public void ListsOnChainNFTsAndOnesWhoseArtworkCannotBeShown()
    {
        var rows = TzKTService.Decode(Encoding.UTF8.GetBytes(Inline("""
        [
          {"balance":"1","token":{"contract":{"address":"KT1A"},"tokenId":"1","standard":"fa2","metadata":{"name":"On chain","decimals":"0","displayUri":"SVG_DATA_URI"}}},
          {"balance":"1","token":{"contract":{"address":"KT1A"},"tokenId":"2","standard":"fa2","metadata":{"name":"Artifact only","decimals":"0","artifactUri":"SVG_DATA_URI"}}},
          {"balance":"1","token":{"contract":{"address":"KT1B"},"tokenId":"3","standard":"fa2","metadata":{"name":"Generative","decimals":"0","artifactUri":"data:text/html;base64,PGgxPmhpPC9oMT4="}}},
          {"balance":"1","token":{"contract":{"address":"KT1C"},"tokenId":"4","standard":"fa2","metadata":{"name":"No art","decimals":"0"}}}
        ]
        """)));
        var nfts = TzKTService.Nfts(rows);
        Assert.Equal(["On chain", "Artifact only", "Generative"], nfts.Select(n => n.Name));
        Assert.True(nfts[0].ImageURLs.Count == 1 && DataURI.IsDataURL(nfts[0].ImageURLs[0]));
        Assert.True(nfts[1].ImageURLs.Count == 1 && nfts[1].ArtifactURLs.Count == 1);
        Assert.True(nfts[2].ImageURLs.Count == 0 && nfts[2].ArtifactURLs.Count == 0);
    }

    [Fact]
    public async Task DownloadsAnInlineArtifactWithoutARequest()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var rows = TzKTService.Decode(Encoding.UTF8.GetBytes(Inline("""
            [{"balance":"1","token":{"contract":{"address":"KT1A"},"tokenId":"1","standard":"fa2","metadata":{"name":"On chain","decimals":"0","artifactUri":"SVG_DATA_URI"}}}]
            """)));
            var nft = TzKTService.Nfts(rows)[0];
            var downloader = new NFTDownloader(folder, (_, _) => throw new HttpRequestException("not connected"));
            var file = await downloader.Download(nft, TestContext.Current.CancellationToken);
            Assert.Equal(".svg", Path.GetExtension(file));
            Assert.Equal(SvgBytes, await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    /// <summary>
    /// tz5iYZf1… holds BORING FACTORY pixels on Quantumnet (KT1C23mw…, tokens 21 and 22): the
    /// indexer has no metadata for them and their <c>token_info</c> carries the SVG inline.
    /// </summary>
    [Fact, Trait(Category.Name, Category.Network)]
    public async Task ShowsQuantumnetOnChainPixels()
    {
        var tzkt = new TzKTService(Network.Quantumnet.TzktURL!);
        var portfolio = await tzkt.PortfolioFor(new Address("tz5iYZf12XaAdwNwAU4DKVd4wAuuj2ie5tAK"));
        var pixels = portfolio.Nfts.Where(n => n.Contract == "KT1C23mw9xqzHBn7VHmnaYyFA8kpLiECQC5J").ToList();
        Assert.True(pixels.Count >= 2);
        var image = await new ImageLoader().ImageFor(pixels[0].ImageURLs);
        Assert.NotNull(image);
    }
}
