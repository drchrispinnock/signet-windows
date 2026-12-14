using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Signet.App.Services;
using Signet.Models;
using Signet.Services;
using Signet.ViewModels;

namespace Signet.App.Views;

/// <summary>
/// App settings: appearance, where the wallet files live and how they are backed up. Nodes are
/// edited in <c>NetworksSheet</c>.
///
/// Windows: a dialog rather than the Mac's Settings window, with Velopack behind the Updates
/// section instead of Sparkle. Not ported yet: the Developer section (its switch is for dApps).
/// </summary>
public sealed partial class SettingsView : Sheet
{
    private readonly WalletViewModel model;
    private readonly StackPanel appearance = new() { Orientation = Orientation.Horizontal };
    private readonly ToggleSwitch showsDisclaimer = new() { Header = "Show the disclaimer at launch" };
    private readonly TextBlock walletPath = PathText();
    private readonly Button walletDefault = new() { Content = "Use Default" };
    private readonly TextBlock backupPath = PathText();
    private readonly Button backupDefault = new() { Content = "Use Default" };
    private readonly NumberBox generations = new()
    {
        Header = "Generations to keep", Minimum = BackupSettings.MinGenerations, Maximum = BackupSettings.MaxGenerations,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 140,
    };
    private readonly TextBlock lastBackup = new() { Style = (Style)Application.Current.Resources["SecondaryText"], VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };

    public SettingsView(WalletViewModel model) : base("Settings", 520)
    {
        this.model = model;
        RequestedTheme = AppearanceApplier.Current;

        // Appearance: one row, OS · Light · Dark, as the Mac's segmented picker.
        var stored = AppearanceExtensions.Stored();
        foreach (var option in AppearanceExtensions.AllCases)
        {
            var radio = new RadioButton { Content = option.Title(), GroupName = "appearance", IsChecked = option == stored, MinWidth = 0, Margin = new Thickness(0, 0, 16, 0) };
            radio.Checked += (_, _) =>
            {
                AppearanceApplier.Set(option, XamlRoot);
                RequestedTheme = AppearanceApplier.Theme(option);
            };
            appearance.Children.Add(radio);
        }
        showsDisclaimer.IsOn = UserDefaults.Standard.Object(Disclaimer.Key) is null || UserDefaults.Standard.Bool(Disclaimer.Key);
        showsDisclaimer.Toggled += (_, _) => UserDefaults.Standard.Set(Disclaimer.Key, showsDisclaimer.IsOn);
        Form.Children.Add(new TextBlock { Text = "Appearance" });
        Form.Children.Add(appearance);
        Form.Children.Add(showsDisclaimer);

        // Wallet directory
        if (model.WalletDirectory is not null)
        {
            Form.Children.Add(new SectionHeader("Wallet directory"));
            Form.Children.Add(walletPath);
            Form.Children.Add(Buttons(
                MakeButton("Show in Explorer", () => Reveal(model.WalletDirectory)),
                walletDefault,
                MakeButton("Choose…", async () => { if (await ChooseFolder() is { } path) model.ChangeWalletDirectory(path); })));
            walletDefault.Click += (_, _) => { if (model.DefaultWalletDirectory is { } fallback) model.ChangeWalletDirectory(fallback); };
            Form.Children.Add(Note("Wallet files are kept here in octez-client's format (public_key_hashs, public_keys, secret_keys). Choosing another directory switches to the wallets in it; nothing is moved or copied."));
        }

        // Backups
        if (model.BackupDirectory is not null)
        {
            Form.Children.Add(new SectionHeader("Backup folder"));
            Form.Children.Add(backupPath);
            Form.Children.Add(Buttons(
                MakeButton("Show in Explorer", () => Reveal(model.BackupDirectory)),
                backupDefault,
                MakeButton("Choose…", async () => { if (await ChooseFolder() is { } path) model.SetBackupDirectory(path); })));
            backupDefault.Click += (_, _) => { if (model.DefaultBackupDirectory is { } fallback) model.SetBackupDirectory(fallback); };
            generations.Value = model.BackupGenerations;
            generations.ValueChanged += (_, args) =>
            {
                if (!double.IsNaN(args.NewValue) && (int)args.NewValue != model.BackupGenerations) model.SetBackupGenerations((int)args.NewValue);
            };
            Form.Children.Add(generations);
            var last = new Grid { ColumnSpacing = 12 };
            last.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            last.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var backUpNow = MakeButton("Back Up Now", async () => await model.BackUp(force: true));
            Grid.SetColumn(backUpNow, 1);
            last.Children.Add(lastBackup);
            last.Children.Add(backUpNow);
            Form.Children.Add(last);
            Form.Children.Add(Note("The wallet files are copied here on every launch and after any key is created or renamed. Automatic copies are skipped when nothing has changed; Back Up Now always writes one. Only the newest generations are kept."));
        }

        PasswordsSection();
        NotificationsSection();
        NftSection();
        UpdatesSection();
        ExperimentalSection();
        DeveloperSection();

        CloseButtonText = "Done";
        DefaultButton = ContentDialogButton.Close;
        model.PropertyChanged += Changed;
        updater.PropertyChanged += UpdaterChanged;
        Closed += (_, _) =>
        {
            model.PropertyChanged -= Changed;
            updater.PropertyChanged -= UpdaterChanged;
        };
        Update();
    }

    // ---- Passwords (upstream's passwordsSection) -----------------------------------------------------

    /// <summary>How long a wallet password, once typed and found to be right, is remembered.</summary>
    private void PasswordsSection()
    {
        Form.Children.Add(new SectionHeader("Passwords"));
        var minutes = new NumberBox
        {
            Header = "Remember passwords (minutes)", Minimum = PasswordCacheSettings.MinMinutes, Maximum = PasswordCacheSettings.MaxMinutes,
            Value = PasswordCacheSettings.Minutes(), SmallChange = 1, LargeChange = 5,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 180,
        };
        var shown = new TextBlock { Style = (Style)Application.Current.Resources["SecondaryText"], VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 6) };
        var note = Note("");
        void Describe()
        {
            var value = PasswordCacheSettings.Minutes();
            shown.Text = value == 0 ? "Never" : value == 1 ? "1 minute" : $"{value} minutes";
            note.Text = value == 0
                ? "Every operation from an encrypted account asks for its password."
                : $"Once you type an account's password and it opens the key, Signet keeps it in memory for {value} minute{(value == 1 ? "" : "s")} and does not ask again. It is never written to disk, and it is forgotten when the time is up, when Windows sleeps or is locked, or when Signet quits. Exporting a key and forgetting an account always ask.";
        }
        minutes.ValueChanged += (_, args) =>
        {
            if (double.IsNaN(args.NewValue)) { minutes.Value = PasswordCacheSettings.Minutes(); return; }
            var value = (int)Math.Clamp(Math.Round(args.NewValue), PasswordCacheSettings.MinMinutes, PasswordCacheSettings.MaxMinutes);
            if (value == PasswordCacheSettings.Minutes()) return;
            UserDefaults.Standard.Set(PasswordCacheSettings.Key, value);
            // A change of the setting forgets what is remembered (upstream's onChange).
            model.ForgetRememberedPassphrases();
            Describe();
        };
        Describe();
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        row.Children.Add(minutes);
        row.Children.Add(shown);
        Form.Children.Add(row);
        Form.Children.Add(note);
        Form.Children.Add(MakeButton("Forget remembered passwords", model.ForgetRememberedPassphrases));
    }

    // ---- Notifications (upstream's notificationsSection) ---------------------------------------------

    private void NotificationsSection()
    {
        Form.Children.Add(new SectionHeader("Notifications"));
        var reminders = new ToggleSwitch { Header = "Remind me before my Tezos Domains names expire", IsOn = DomainReminderSettings.IsOn() };
        var note = Note("");
        var testNote = new TextBlock { Style = (Style)Application.Current.Resources["SecondaryText"], VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var test = MakeButton("Show a test reminder", async () =>
        {
            testNote.Text = "Looking up your names…";
            if (await model.OwnedDomainNamesForReminders() is not { } names) { testNote.Text = "Tezos Domains could not be read."; return; }
            if (names.Count == 0) { testNote.Text = "None of your accounts owns a Tezos Domains name."; return; }
            if (DomainReminderService.TestReminder(names) is null) { testNote.Text = "None of your names is still current."; return; }
            DomainReminderAlerts.RequestTest(names);
            // Windows: one dialog at a time, so the alert comes up once Settings is closed.
            testNote.Text = "The test reminder appears when you close Settings.";
        });
        var testRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        testRow.Children.Add(test);
        testRow.Children.Add(testNote);
        void Describe()
        {
            note.Text = reminders.IsOn
                ? "Signet reminds you 2 months, 1 month, 2 weeks and 1 week before a name one of your accounts owns expires, then every day for the last week. It checks when it starts and once a day while it runs: a reminder that is due appears as an alert, with Renew to open the name on Tezos Domains, and the name stays on the dashboard until it is renewed. Nothing reaches you while Signet is closed."
                : "No reminders about Tezos Domains names.";
            testRow.Visibility = reminders.IsOn && !App.IsPreview ? Visibility.Visible : Visibility.Collapsed;
        }
        reminders.Toggled += (_, _) =>
        {
            UserDefaults.Standard.Set(DomainReminderSettings.Key, reminders.IsOn);
            Describe();
            DomainReminderAlerts.RequestCheck();
        };
        Describe();
        Form.Children.Add(reminders);
        Form.Children.Add(note);
        Form.Children.Add(testRow);
    }

    // ---- NFTs (upstream's nftSection) ----------------------------------------------------------------

    private void NftSection()
    {
        Form.Children.Add(new SectionHeader("NFTs"));
        var arrange = new ToggleSwitch { Header = "Arrange NFTs by address", IsOn = NFTDownloadSettings.ArrangesByAddress() };
        var note = Note("");
        void Describe() => note.Text = arrange.IsOn
            ? "Downloaded artwork goes into a folder named after the account's address, inside the wallet directory's nfts folder."
            : "Downloaded artwork from every account goes into the wallet directory's nfts folder together.";
        arrange.Toggled += (_, _) =>
        {
            UserDefaults.Standard.Set(NFTDownloadSettings.ArrangeByAddressKey, arrange.IsOn);
            Describe();
        };
        Describe();
        Form.Children.Add(arrange);
        Form.Children.Add(note);
    }

    // ---- Experimental Features (upstream's experimentalSection) --------------------------------------

    /// <summary>Features being tried out; each says what it changes.</summary>
    private void ExperimentalSection()
    {
        Form.Children.Add(new SectionHeader("Experimental Features"));
        var branding = new ComboBox { Header = "Layer 2 branding", MinWidth = 200 };
        foreach (var option in Enum.GetValues<Layer2Branding>())
        {
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            label.Children.Add(ChainSideExtensions.SmallLogo($"Assets/{option.Logo()}.svg", 16));
            label.Children.Add(new TextBlock { Text = option.Name(), VerticalAlignment = VerticalAlignment.Center });
            branding.Items.Add(new ComboBoxItem { Content = label, Tag = option });
        }
        var current = Layer2BrandingExtensions.Current();
        branding.SelectedIndex = (int)current;
        var note = Note("");
        void Describe(Layer2Branding choice) => note.Text = choice == Layer2Branding.TezosX
            ? "The Layer 2 is called Tezos X throughout Signet and shown with the Tezos X logo. Only the name and logo change: nodes, contracts and accounts are the same."
            : "The Layer 2 is called Etherlink, with Etherlink's logo.";
        branding.SelectionChanged += (_, _) =>
        {
            if ((branding.SelectedItem as ComboBoxItem)?.Tag is not Layer2Branding choice) return;
            Describe(choice);
            if (choice == Layer2BrandingExtensions.Current()) return;
            ExperimentalFeatures.Set(Layer2BrandingExtensions.Key, choice.RawValue());
        };
        Describe(current);
        Form.Children.Add(branding);
        Form.Children.Add(note);

        var marks = new RadioButtons { Header = "Layer marks", MaxColumns = 2 };
        foreach (var option in Enum.GetValues<LayerMarks>()) marks.Items.Add(option.Title());
        marks.SelectedIndex = (int)LayerMarksExtensions.Current();
        var marksNote = Note("");
        void DescribeMarks() => marksNote.Text = LayerMarksExtensions.Current() == LayerMarks.Logos
            ? $"The Activity, Assets, NFTs and Domains tabs mark Tezos and {Brand.L2} with their small logos."
            : $"The Activity, Assets, NFTs and Domains tabs mark Tezos and {Brand.L2} as L1 and L2.";
        marks.SelectionChanged += (_, _) =>
        {
            if (marks.SelectedIndex < 0 || (LayerMarks)marks.SelectedIndex == LayerMarksExtensions.Current()) return;
            ExperimentalFeatures.Set(LayerMarksExtensions.Key, ((LayerMarks)marks.SelectedIndex).RawValue());
            DescribeMarks();
        };
        DescribeMarks();
        Form.Children.Add(marks);
        Form.Children.Add(marksNote);

        var consolidates = new ToggleSwitch { Header = "Consolidated balances", IsOn = ConsolidatedBalances.IsOn() };
        var consolidatedNote = Note("");
        void DescribeConsolidated() => consolidatedNote.Text = consolidates.IsOn
            ? $"The dashboard shows one tez balance: everything the account holds on Tezos, on {Brand.L2} and shielded. Expand it to see spendable, staked, {Brand.L2} and shielded separately."
            : $"Tez, {Brand.L2} and shielded balances each have their own row.";
        consolidates.Toggled += (_, _) =>
        {
            ExperimentalFeatures.Set(ConsolidatedBalances.Key, consolidates.IsOn);
            DescribeConsolidated();
        };
        DescribeConsolidated();
        Form.Children.Add(consolidates);
        Form.Children.Add(consolidatedNote);

        var showsEVM = new ToggleSwitch { Header = "Show EVM address", IsOn = UserDefaults.Standard.Bool(ShowEVMAddress.Key) };
        var evmNote = Note("");
        void DescribeEVM() => evmNote.Text = showsEVM.IsOn
            ? $"Under the account's Tezos address, the header shows its address on {Brand.L2}'s EVM side, once the account is linked there (Receive › EVM)."
            : "The header shows the account's Tezos address only.";
        showsEVM.Toggled += (_, _) =>
        {
            UserDefaults.Standard.Set(ShowEVMAddress.Key, showsEVM.IsOn);
            DescribeEVM();
            _ = model.RefreshLinkedEVMAddress();
        };
        DescribeEVM();
        Form.Children.Add(showsEVM);
        Form.Children.Add(evmNote);
    }

    // ---- Developer (upstream's developerSection) ----------------------------------------------------

    private void DeveloperSection()
    {
        Form.Children.Add(new SectionHeader("Developer"));
        var armed = new ToggleSwitch { Header = "Verbose dApp log on the next launch", IsOn = DeveloperSettings.DAppDiagnosticsArmed };
        armed.Toggled += (_, _) => DeveloperSettings.DAppDiagnosticsArmed = armed.IsOn;
        Form.Children.Add(armed);
        if (model.Dapps.Diagnostics)
            Form.Children.Add(new TextBlock
            {
                Text = "Verbose dApp logging is on for this run; it switches itself off at the next launch.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange),
            });
        Form.Children.Add(Note($"The bridge log ({TaquitoBridge.LogFilePath}) never contains keys, signatures or message contents. The verbose dApp log adds the relay SDK's own debugging output, which includes decrypted dApp traffic; it is armed for one launch only."));
    }

    // ---- Updates (upstream's updatesSection, Velopack for Sparkle) ----------------------------------

    private readonly UpdaterService updater = UpdaterService.Shared;
    private readonly ToggleSwitch automaticChecks = new() { Header = "Check for updates automatically" };
    private readonly ToggleSwitch automaticDownloads = new() { Header = "Download and install them automatically" };
    private readonly TextBlock lastChecked = new() { Style = (Style)Application.Current.Resources["SecondaryText"], VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Button checkNow = new() { Content = "Check Now" };
    private readonly StackPanel updateStatus = new() { Spacing = 8 };

    private void UpdatesSection()
    {
        Form.Children.Add(new SectionHeader("Updates"));
        if (!updater.IsAvailable)
        {
            Form.Children.Add(Note($"This is Signet {updater.CurrentVersion}. Updates work in the installed copy of Signet (the Setup or Portable download from GitHub); this copy was not installed that way."));
            return;
        }
        automaticChecks.IsOn = updater.AutomaticallyChecksForUpdates;
        automaticDownloads.IsOn = updater.AutomaticallyDownloadsUpdates;
        automaticChecks.Toggled += (_, _) => { updater.AutomaticallyChecksForUpdates = automaticChecks.IsOn; UpdateUpdates(); };
        automaticDownloads.Toggled += (_, _) => updater.AutomaticallyDownloadsUpdates = automaticDownloads.IsOn;
        checkNow.Click += async (_, _) => await updater.CheckForUpdates();
        Form.Children.Add(automaticChecks);
        Form.Children.Add(automaticDownloads);
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(checkNow, 1);
        row.Children.Add(lastChecked);
        row.Children.Add(checkNow);
        Form.Children.Add(row);
        Form.Children.Add(updateStatus);
        Form.Children.Add(Note($"This is Signet {updater.CurrentVersion}. New releases are fetched from GitHub over HTTPS and installed when you restart Signet. Only Signet itself is replaced; your accounts stay in the wallet folder."));
        UpdateUpdates();
    }

    private void UpdaterChanged(object? sender, PropertyChangedEventArgs e) => DispatcherQueue.TryEnqueue(UpdateUpdates);

    private void UpdateUpdates()
    {
        if (!updater.IsAvailable) return;
        automaticDownloads.IsEnabled = automaticChecks.IsOn;
        lastChecked.Text = "Last checked: " + (updater.LastUpdateCheckDate?.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture) ?? "Never");
        checkNow.IsEnabled = updater.CanCheckForUpdates;
        updateStatus.Children.Clear();
        switch (updater.State)
        {
            case UpdaterService.UpdateState.Checking:
                updateStatus.Children.Add(Note("Checking…"));
                break;
            case UpdaterService.UpdateState.UpToDate:
                updateStatus.Children.Add(Note($"Signet {updater.CurrentVersion} is the latest version."));
                break;
            case UpdaterService.UpdateState.Available available:
                updateStatus.Children.Add(Note($"Signet {available.Version} is available."));
                updateStatus.Children.Add(Buttons(MakeButton("Download Update", async () => await updater.Download())));
                break;
            case UpdaterService.UpdateState.Downloading downloading:
                updateStatus.Children.Add(Note($"Downloading Signet {downloading.Version}… {downloading.Percent}%"));
                break;
            case UpdaterService.UpdateState.Ready ready:
                updateStatus.Children.Add(Note($"Signet {ready.Version} is ready. It is installed when Signet restarts."));
                updateStatus.Children.Add(Buttons(MakeButton("Restart to Update", updater.RestartToUpdate)));
                break;
            case UpdaterService.UpdateState.Failed failed:
                updateStatus.Children.Add(new TextBlock { Text = failed.Message, Style = (Style)Application.Current.Resources["ErrorText"], TextWrapping = TextWrapping.Wrap });
                break;
        }
    }

    private void Changed(object? sender, PropertyChangedEventArgs e) => Update();

    private void Update()
    {
        walletPath.Text = model.WalletDirectory ?? "";
        walletDefault.IsEnabled = !model.IsUsingDefaultWalletDirectory;
        backupPath.Text = model.BackupDirectory ?? "";
        backupDefault.IsEnabled = !model.IsUsingDefaultBackupDirectory;
        lastBackup.Text = $"Last backup: {LastBackupDescription}";
    }

    private string LastBackupDescription
    {
        get
        {
            if (model.LastBackupError is { } error) return $"Failed: {error}";
            if (model.LastBackup is not { } last) return "Not yet";
            var when = last.Date.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture);
            return last.Outcome switch
            {
                WalletBackup.Outcome.Created => $"Saved {when}",
                WalletBackup.Outcome.Unchanged => $"Up to date ({when})",
                _ => "No wallet files yet",
            };
        }
    }

    private static TextBlock PathText() => new()
    {
        Style = (Style)Application.Current.Resources["MonoText"], IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
    };

    private static Button MakeButton(string text, Action action)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => action();
        return button;
    }

    private static StackPanel Buttons(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var button in buttons) row.Children.Add(button);
        return row;
    }

    /// <summary>Opens the folder in File Explorer (upstream: Show in Finder), creating it first if need be.</summary>
    private static void Reveal(string? path)
    {
        if (path is null) return;
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private async Task<string?> ChooseFolder()
    {
        var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { CommitButtonText = "Use This Folder" };
        var result = await picker.PickSingleFolderAsync();
        return result?.Path;
    }
}
