using Signet.Models;
using Signet.ViewModels;

namespace Signet.Tests;

internal static class TestLayer2Off
{
    /// <summary>
    /// Layer 2 is on by default for Mainnet and Shadownet (0.9.23); tests about layer 1 alone,
    /// or about what turning Layer 2 on changes, start from it off.
    /// </summary>
    public static WalletViewModel Layer2Off(this WalletViewModel model)
    {
        model.SetL2Enabled(false, Network.Mainnet);
        model.SetL2Enabled(false, Network.Shadownet);
        return model;
    }
}
