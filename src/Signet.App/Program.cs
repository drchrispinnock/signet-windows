using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Win32;
using Velopack;
using Velopack.Sources;

namespace Signet.App;

/// <summary>
/// Windows-only entry point, in place of the generated one. Upstream gets two things from
/// Info.plist that Windows has to do in code:
/// <list type="bullet">
/// <item>the <c>signet</c> URL scheme (<c>CFBundleURLTypes</c>): claimed at every launch by the installed copy
/// alone (see <c>ClaimURLScheme</c>), so links do not land in a stale build;</item>
/// <item>one instance only (<c>LSMultipleInstancesProhibited</c>): a second launch, including one a
/// browser makes for a <c>signet://</c> link, hands its activation to the running instance, brings
/// that window forward and exits.</item>
/// </list>
/// </summary>
public static partial class Program
{
    private const string InstanceKey = "Signet.main";

    [STAThread]
    private static int Main(string[] args)
    {
        // Velopack's install, update and uninstall hooks run (and exit) here, before anything else.
        // Uninstalling also takes back the signet:// scheme this copy claimed.
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ =>
            {
                try { ActivationRegistrationManager.UnregisterForProtocolActivation(Models.DAppPairingLink.Scheme, Environment.ProcessPath ?? ""); }
                catch (Exception) { }
            })
            .Run();
        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (args.Contains("--preview"))
        {
            // A second, throwaway window on mock data (upstream's #Preview and test-host model): it
            // neither claims the single instance nor the signet:// scheme, and touches no files.
            Application.Start(callback =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new App(preview: true);
            });
            return 0;
        }
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        var main = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (!main.IsCurrent)
        {
            RedirectActivation(activation, main);
            return 0;
        }
        ClaimURLScheme();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            var app = new App(IncomingURL(activation));
            main.Activated += (_, redirected) => app.Activated(IncomingURL(redirected));
        });
        return 0;
    }

    /// <summary>The <c>signet://</c> link this activation carries, if any.</summary>
    private static Uri? IncomingURL(AppActivationArguments args) =>
        args.Kind == ExtendedActivationKind.Protocol && args.Data is Windows.ApplicationModel.Activation.IProtocolActivatedEventArgs protocol
            ? protocol.Uri
            : null;

    /// <summary>Set to 1 to let a copy that was not installed (a dev build) take <c>signet://</c> links.</summary>
    private const string URLSchemeVariable = "SIGNET_URL_SCHEME";

    /// <summary>
    /// Windows lists every copy that registered <c>signet://</c> (each under its own
    /// <c>App.&lt;hash of the exe path&gt;.Protocol</c>) and sends links to whichever one the user picked
    /// once, even a build since replaced or deleted, so Octez Connect opened an old copy. Only
    /// the copy Velopack installed claims the scheme, and it drops registrations whose
    /// <c>Signet.exe</c> is gone; any other copy withdraws its own, unless <c>SIGNET_URL_SCHEME=1</c>
    /// asks it to take links (choose it in Default apps afterwards).
    /// </summary>
    private static void ClaimURLScheme()
    {
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Signet.exe");
        try
        {
            if (IsInstalled() || Environment.GetEnvironmentVariable(URLSchemeVariable) == "1")
            {
                ActivationRegistrationManager.RegisterForProtocolActivation(Models.DAppPairingLink.Scheme, $"{exe},0", "Signet", exe);
                foreach (var stale in RegisteredCopies().Where(path => !File.Exists(path)))
                    ActivationRegistrationManager.UnregisterForProtocolActivation(Models.DAppPairingLink.Scheme, stale);
            }
            else if (RegisteredCopies().Any(path => string.Equals(path, exe, StringComparison.OrdinalIgnoreCase)))
            {
                ActivationRegistrationManager.UnregisterForProtocolActivation(Models.DAppPairingLink.Scheme, exe);
            }
        }
        catch (Exception e)
        {
            Trace.WriteLine($"Signet: could not update the signet:// registration: {e.Message}");
        }
    }

    /// <summary>Whether Velopack installed this copy (Setup or Portable), as the updater asks.</summary>
    private static bool IsInstalled()
    {
        try { return new UpdateManager(new SimpleFileSource(new DirectoryInfo(AppContext.BaseDirectory))).IsInstalled; }
        catch (Exception) { return false; }
    }

    /// <summary>The <c>Signet.exe</c> of every copy registered for <c>signet://</c> through the Windows App SDK.</summary>
    private static List<string> RegisteredCopies()
    {
        var copies = new List<string>();
        using var classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes");
        if (classes is null) return copies;
        foreach (var name in classes.GetSubKeyNames().Where(n => n.StartsWith("App.", StringComparison.Ordinal) && n.EndsWith(".Protocol", StringComparison.Ordinal)))
        {
            using var key = classes.OpenSubKey(name);
            using var application = key?.OpenSubKey("Application");
            using var open = key?.OpenSubKey(@"shell\open\command");
            if (application?.GetValue("ApplicationName") as string != "Signet" || open?.GetValue(null) is not string command) continue;
            // <exe path> "----ms-protocol:%1", the path unquoted even with spaces in it.
            var end = command.IndexOf(" \"----ms-protocol", StringComparison.Ordinal);
            var path = (end < 0 ? command : command[..end]).Trim().Trim('"');
            if (path.Length > 0) copies.Add(path);
        }
        return copies;
    }

    /// <summary>
    /// Passes this launch to the running instance and waits for it to take it. The wait must pump
    /// COM on this STA thread (<c>CoWaitForMultipleObjects</c>), as the Windows App SDK sample does.
    /// </summary>
    private static void RedirectActivation(AppActivationArguments args, AppInstance main)
    {
        using var done = new EventWaitHandle(false, EventResetMode.ManualReset);
        Task.Run(() =>
        {
            try { main.RedirectActivationToAsync(args).AsTask().Wait(); }
            finally { done.Set(); }
        });
        _ = CoWaitForMultipleObjects(0, 0xFFFFFFFF, 1, [done.SafeWaitHandle.DangerousGetHandle()], out _);
        // This process was started by the user or the browser, so it may give the window focus.
        try
        {
            var window = Process.GetProcessById((int)main.ProcessId).MainWindowHandle;
            if (window != IntPtr.Zero)
            {
                if (IsIconic(window)) ShowWindow(window, 9);  // SW_RESTORE
                SetForegroundWindow(window);
            }
        }
        catch (ArgumentException) { }
    }

    [DllImport("ole32.dll")]
    private static extern uint CoWaitForMultipleObjects(uint flags, uint timeout, uint count, IntPtr[] handles, out uint index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);
}
