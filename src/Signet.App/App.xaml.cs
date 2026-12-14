using Microsoft.UI.Xaml;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.App;

/// <summary>Upstream <c>SignetApp</c>: builds the model on the real services and opens the one window.</summary>
public partial class App : Application
{
    private Window? window;
    private WalletViewModel? model;
    /// <summary>Kept for as long as the app runs, so its device watcher keeps reporting.</summary>
    private Services.CameraWatcher? cameraWatcher;
    /// <summary>A <c>signet://</c> link this launch was started with, handed to the model once it exists.</summary>
    private readonly Uri? launchURL;

    /// <summary>Started with <c>--preview</c>: mock chain and in-memory accounts (<c>MakePreviewModel</c>).</summary>
    private readonly bool preview;

    /// <summary>The preview window: no domain expiry reminders (they read the user's real accounts' names).</summary>
    public static bool IsPreview { get; private set; }

    public App(Uri? launchURL = null, bool preview = false)
    {
        this.launchURL = launchURL;
        this.preview = preview;
        IsPreview = preview;
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            // Windows-only: an exception escaping a UI event (an async handler) ends the process with
            // 0xC000027B and no trace. Keep the details, redacted and bounded, where support can read them.
            CrashLog.Append(e.Exception);
        };
    }

    /// <summary>
    /// Another launch was redirected here (<c>Program</c>), on a background thread: a link goes to the
    /// model like upstream's <c>onOpenURL</c>, and the window comes forward either way.
    /// </summary>
    public void Activated(Uri? url) => window?.DispatcherQueue.TryEnqueue(() =>
    {
        if (url is not null) model?.HandleIncomingURL(url);
        window.Activate();
    });

    /// <summary>The app's model, on the wallet directory and the live chain.</summary>
    public static WalletViewModel MakeModel()
    {
        // Signed operations survive a restart, so a lost reply can be followed up (S15).
        TaquitoBridge.Shared.OperationJournal = new OperationJournal(TezosClientStore.DefaultDirectory);
        return MakeWalletModel();
    }

    private static WalletViewModel MakeWalletModel()
    {
        var model = MakeLiveModel();
        // Shielded wallets live beside the keys, in tzel-<chain>.json; the rollup services are live.
        model.ConfigureShielded(WalletViewModel.FileShieldedStore);
        return model;
    }

    private static WalletViewModel MakeLiveModel() => new(
        chainFactory: network => new TaquitoChainService(network),
        keyGenerator: new KeyGenerator(),
        keyImporter: new BridgeKeyImporter(),
        importSource: TezosClientStore.OctezClientDirectory,
        directorySettings: new WalletDirectorySettings(),
        storeFactory: directory => (new TezosClientStore(directory), new FileAppStateStore(directory)),
        backupSettings: new BackupSettings(),
        dappStorageFactory: directory => new OctezConnectStorage(directory),
        startDApps: true,
        multisig: new BridgeMultisigService(),
        ledger: new BridgeLedgerService(),
        dappDiagnostics: DeveloperSettings.DAppDiagnostics,
        walletConnectFactory: directory => new WalletConnectManager(new WalletConnectStorage(directory), Models.WalletConnect.ProjectID,
                                                                    WalletConnectSocketPolicy.Factory));

    /// <summary>
    /// Windows-only: the <c>--preview</c> model, upstream's test-host model and <c>#Preview</c> data in a
    /// real window. Mock chain, in-memory accounts and proposals, no wallet directory, no dApp client.
    /// Captain Stake is held with a placeholder key, so the baker-only screens (Baking, Governance)
    /// show their full state; the mock chain accepts any signature.
    /// </summary>
    public static WalletViewModel MakePreviewModel()
    {
        var store = new InMemoryWalletStore();
        store.AddWithSecretKey(new Models.Wallet("Captain Stake", MockChainService.CaptainStake, publicKey: "edpkPreviewCaptainStake", keyKind: Models.KeyKind.Unencrypted), "edskPreview");
        foreach (var wallet in WalletViewModel.SampleWallets) store.AddWithSecretKey(wallet with { PublicKey = "edpkPreview" + wallet.Alias.Replace(" ", "") }, "edskPreview");
        return new WalletViewModel(chain: new MockChainService(), walletStore: store, multisig: new MockMultisigService(["edpkPreviewCaptainStake", "edpkPreviewMyAccount"], 2),
            ledger: new MockLedgerService([MockLedgerService.SampleDevice]));
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Views.Disclaimer.Suppressed = preview;
        model = preview ? MakePreviewModel() : MakeModel();
        window = new MainWindow(model);
        if (launchURL is not null) model.HandleIncomingURL(launchURL);
        window.Activate();
        // AirGap Vault signing opens its panel over this window, on the UI thread.
        AirGapSigning.Shared.Context = SynchronizationContext.Current;
        var owner = window;
        AirGapSigning.Shared.Present = session => Views.AirGapSignWindow.Show(session, owner);
        // Shows the Scan QR code items while a camera is attached.
        var scanModel = model;
        cameraWatcher = new Services.CameraWatcher(window.DispatcherQueue, hasCamera => scanModel.HasCamera = hasCamera);
        // Remembered passwords go when Windows suspends or the session is locked or disconnected
        // (upstream: the Mac sleeping, its screens sleeping, the session resigning or the screen locking).
        var queue = window.DispatcherQueue;
        void Forget() => queue.TryEnqueue(scanModel.ForgetRememberedPassphrases);
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, e) => { if (e.Mode == Microsoft.Win32.PowerModes.Suspend) Forget(); };
        Microsoft.Win32.SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionLock or Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect
                or Microsoft.Win32.SessionSwitchReason.RemoteDisconnect or Microsoft.Win32.SessionSwitchReason.SessionLogoff) Forget();
        };
        // The daily update check (upstream starts Sparkle except under the test host). The preview
        // window leaves it alone unless it is pointed at a local test feed.
        if (!preview || Environment.GetEnvironmentVariable(Services.UpdaterService.SourceOverrideVariable) is { Length: > 0 })
            Services.UpdaterService.Shared.Start(window.DispatcherQueue);
    }
}
