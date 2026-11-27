using Signet.Services;

namespace Signet.Models;

/// <summary>
/// Experimental (Settings › Experimental Features): what the app calls Etherlink, the Layer 2
/// rollup, and which logo it shows for it. "Tezos X" is the name the Tezos X work gives the
/// two runtimes together; choosing it renames every user-facing "Etherlink" and swaps the
/// Etherlink logo for the Tezos coin with an X (<c>TezosXLogo</c>). Nothing about the chain changes:
/// contracts, nodes, chain ids and the code's own names stay Etherlink's. Kept in UserDefaults.
/// </summary>
public enum Layer2Branding { Etherlink, TezosX }

public static class Layer2BrandingExtensions
{
    public const string Key = "layer2Branding";

    public static string RawValue(this Layer2Branding branding) => branding switch
    {
        Layer2Branding.TezosX => "tezosX",
        _ => "etherlink",
    };

    public static Layer2Branding? FromRawValue(string? raw) => raw switch
    {
        "etherlink" => Layer2Branding.Etherlink,
        "tezosX" => Layer2Branding.TezosX,
        _ => null,
    };

    /// <summary>The name shown in the app.</summary>
    public static string Name(this Layer2Branding branding) => branding switch
    {
        Layer2Branding.TezosX => "Tezos X",
        _ => "Etherlink",
    };

    /// <summary>The asset drawn for the Layer 2 (an <c>Assets\…</c> file of the app).</summary>
    public static string Logo(this Layer2Branding branding) => branding switch
    {
        Layer2Branding.TezosX => "TezosXLogo",
        _ => "EtherlinkLogo",
    };

    /// <summary>
    /// The stored choice. The test host shares the app's preferences, so under it the
    /// standard defaults are ignored and the default branding is used (other defaults, as the
    /// tests pass them, are read as usual).
    /// </summary>
    public static Layer2Branding Current(UserDefaults? defaults = null)
    {
        if (defaults is null && UserDefaults.IsTestHost) return Layer2Branding.Etherlink;
        return FromRawValue((defaults ?? UserDefaults.Standard).String(Key)) ?? Layer2Branding.Etherlink;
    }
}

/// <summary>
/// Experimental (Settings › Experimental Features): show tez, Layer 2 and Shielded as one
/// tez balance that expands into its parts. Off by default; kept in UserDefaults.
/// </summary>
public static class ConsolidatedBalances
{
    public const string Key = "consolidatedBalances";

    public static bool IsOn(UserDefaults? defaults = null) => (defaults ?? UserDefaults.Standard).Bool(Key);
}

/// <summary>
/// Windows: a change to an experimental setting is announced here, so the dashboard redraws
/// (upstream's <c>@AppStorage</c> and <c>.id(branding)</c> on <c>WalletHomeView</c>).
/// </summary>
public static class ExperimentalFeatures
{
    public static event Action? Changed;

    public static void Set(string key, string value)
    {
        UserDefaults.Standard.Set(key, value);
        Changed?.Invoke();
    }

    public static void Set(string key, bool value)
    {
        UserDefaults.Standard.Set(key, value);
        Changed?.Invoke();
    }
}

/// <summary>Shorthands for user-facing text: <c>$"On {Brand.L2}"</c>, <c>Brand.L2Logo</c>.</summary>
public static class Brand
{
    public static string L2 => Layer2BrandingExtensions.Current().Name();
    public static string L2Logo => Layer2BrandingExtensions.Current().Logo();
}
