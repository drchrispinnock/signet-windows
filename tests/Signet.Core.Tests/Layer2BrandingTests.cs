using Signet.Models;
using Signet.Services;

namespace Signet.Tests;

/// <summary>
/// Experimental Layer 2 branding: Etherlink by default, Tezos X on request; a rollup with a
/// name of its own keeps it, and both logos are in the app. The standard preferences are
/// never changed here (other suites run alongside and expect "Etherlink").
/// </summary>
public class Layer2BrandingTests
{
    [Fact]
    public void EtherlinkIsTheDefaultAndTezosXRenamesIt()
    {
        var defaults = UserDefaults.Temporary();
        Assert.Equal(Layer2Branding.Etherlink, Layer2BrandingExtensions.Current(defaults));
        defaults.Set(Layer2BrandingExtensions.Key, "tezosX");
        Assert.Equal(Layer2Branding.TezosX, Layer2BrandingExtensions.Current(defaults));
        defaults.Set(Layer2BrandingExtensions.Key, "nonsense");
        Assert.Equal(Layer2Branding.Etherlink, Layer2BrandingExtensions.Current(defaults));

        Assert.Equal("Etherlink", Network.Mainnet.L2NameFor(Layer2Branding.Etherlink));
        Assert.Equal("Tezos X", Network.Mainnet.L2NameFor(Layer2Branding.TezosX));
        Assert.Equal("Previewnet", Network.ShadownetPreviewnet.L2NameFor(Layer2Branding.TezosX));
        Assert.True(Layer2Branding.TezosX.Logo() == "TezosXLogo" && Layer2Branding.Etherlink.Logo() == "EtherlinkLogo");
        // The test host reads the default branding, whatever the app's preferences hold.
        Assert.True(UserDefaults.IsTestHost);
        Assert.Equal("Etherlink", Brand.L2);
    }

    /// <summary>
    /// Windows: the logos are linked from the submodule's asset catalogue into the app's
    /// <c>Assets</c> folder (upstream checks <c>NSImage(named:)</c>).
    /// </summary>
    [Fact]
    public void BothLogosAreBundled()
    {
        var project = File.ReadAllText(Path.Combine(TestSupport.RepositoryRoot, "src", "Signet.App", "Signet.App.csproj"));
        foreach (var branding in Enum.GetValues<Layer2Branding>())
        {
            Assert.Contains($@"Link=""Assets\{branding.Logo()}.svg""", project);
            Assert.Contains($@"Link=""Assets\{branding.MiniLogo()}.svg""", project);
        }
        // The tabs' Tezos X mark is its own asset with the bigger X.
        Assert.True(Layer2Branding.TezosX.MiniLogo() == "TezosXMini" && Layer2Branding.Etherlink.MiniLogo() == "EtherlinkLogo");
    }

    [Fact]
    public void LayerMarksAreLogosByDefault()
    {
        Assert.Equal(["tz", "L1/L2"], Enum.GetValues<LayerMarks>().Select(m => m.Title()));
        Assert.True(LayerMarksExtensions.FromRawValue("labels") == LayerMarks.Labels && LayerMarksExtensions.FromRawValue("x") is null);
        Assert.Equal(LayerMarks.Logos, LayerMarksExtensions.Current(UserDefaults.Temporary()));
    }
}
