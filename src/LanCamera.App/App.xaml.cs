using System.IO;
using System.Threading;
using System.Windows;
using KotorinToys.Integration;
using LanCamera.Runtime;
using LanCamera.Runtime.Net;

namespace LanCamera.App;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "WPF Application lifetime; disposed in Quit().")]
public partial class App : Application
{
    public const string Version = "v0.1.13";
    private Mutex? _single;
    private EventWaitHandle? _showRequest;
    private RegisteredWaitHandle? _showWait;
    private LanCameraNode? _node;
    private NodeHost? _host;
    private TrayIcon? _tray;
    private MainWindow? _main;
    private SharePointPage? _page;
    private System.Windows.Forms.Control? _dispatcher;
    private ManagementEndpoint? _management;
    private StartupErrorWindow? _error;
    private bool _starting;
    private bool _showAfterStart;
    private bool _quitting;

    public static string Title(string window) => $"{window} - LanCamera - {Version}";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Verification aid: software rendering lets window-only capture (PrintWindow) work over remote desktop.
        if (Environment.GetEnvironmentVariable("LCM_WPF_SOFTWARE") == "1")
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        var args = e.Args;
        string? Opt(string n) => Array.IndexOf(args, n) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var test = args.Contains("--test");
        var silent = args.Contains("--startup");
        var data = Opt("--data") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanCamera", test ? "test" : "default");
        data = Path.GetFullPath(data);
        // One app instance per profile directory (A/B/C test terminals each use their own --data).
        var instance = "Local\\LanCamera.App." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(data.ToLowerInvariant())))[..16];
        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, instance + ".Show");
        _single = new Mutex(true, instance, out var first);
        if (!first)
        {
            // Already running, maybe hidden in the tray: ask that instance to show its window. This process was
            // started by the user, so it may pass on the right to take the foreground.
            if (!silent && !args.Contains(Autostart.BackgroundArgument))
            {
                _ = AllowSetForegroundWindow(AnyProcess);
                _showRequest.Set();
            }
            Shutdown(0);
            return;
        }
        var background = !silent && args.Contains(Autostart.BackgroundArgument);
        void Open()
        {
            if (_quitting) return;
            if (_starting) { _showAfterStart = true; return; }
            if (_error is not null) { _error.Activate(); return; }
            if (_main is not null) { ShowMain(); return; }
            _starting = true;
            _ = StartCameraAsync(data, test, Opt("--ui-snapshot"), background);
            background = false;
        }

        _showWait = ThreadPool.RegisterWaitForSingleObject(_showRequest, (_, _) => Dispatcher.BeginInvoke(Open), null, Timeout.Infinite, executeOnlyOnce: false);
        // 独立した試験端末や別の保存先から通常の管理窓口を奪わない。
        if (test || Opt("--data") is null)
        {
            var id = test ? "lan-camera-test-" + instance[^16..].ToLowerInvariant() : "lan-camera";
            _dispatcher = new System.Windows.Forms.Control();
            _management = new ManagementEndpoint(id, _dispatcher, Open, Quit, StopBlockReason);
        }
        if (!silent) Open();
    }

    private string? StopBlockReason()
    {
        if (_starting || _quitting) return "起動または終了の処理中です。";
        if (_main?.OwnedWindows.OfType<AdjustWindow>().Any() == true) return "調整画面を閉じてください。";
        if (_node?.Subscriptions.Snapshot().Any() == true || _node?.SendingBrowserVideo == true || _node?.Composition?.Stats().ConsumerActive == true) return "配信と会議アプリでの使用を止めてから終了してください。";
        return null;
    }

    private async Task StartCameraAsync(string data, bool test, string? snapshot, bool background)
    {
        // 無表示の管理起動ではここに入らず、撮影・通信・設定の復元は表示要求まで待つ。
        await System.Windows.Threading.Dispatcher.Yield();
        DispatcherUnhandledException += (_, ex) =>
        {
            RuntimeLog.Error("ui", ex.Exception);
            ex.Handled = true;
        };
        try
        {
            Directory.CreateDirectory(data);
            RuntimeLog.Configure(Path.Combine(data, "logs"), "app");
            var profile = NodeProfile.LoadForStart(Path.Combine(data, "profile.json"), test,
                () => new NodeProfile { Name = Environment.MachineName, Role = NodeRole.Both, RemoteControlEnabled = false });
            if (profile.RoleOnRestart is { } next)
            {
                profile = profile with { Role = next, RoleOnRestart = null };
                profile.Save(Path.Combine(data, "profile.json"));
            }
            _node = new LanCameraNode(data, profile);
            await _node.StartAsync();
            _host = new NodeHost(_node);
            await _host.StartAsync();
            if (_host.SharePoint is { } link) _page = new SharePointPage(_host, link, data);
            _main = new MainWindow(_host, data, _page);
            _tray = new TrayIcon(_node, ShowMain, StopSending, Quit);
            Microsoft.Win32.SystemEvents.PowerModeChanged += PowerChanged;
            if (!background || _showAfterStart || _node.IsDisplay) _main.Show();
        }
        catch (Exception ex)
        {
            RuntimeLog.Error("startup", ex);
            Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerChanged;
            _tray?.Dispose();
            _tray = null;
            _main?.AllowClose();
            _main?.Close();
            _main = null;
            _page?.Dispose();
            _page = null;
            // Release whatever StartAsync opened (cameras, encoders, sockets) before showing the error.
            try
            {
                if (_host is not null) await _host.DisposeAsync();
                if (_node is not null) await _node.DisposeAsync();
            }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
            {
                RuntimeLog.Error("startup cleanup", cleanup);
            }
            _host = null;
            _node = null;
            _error = new StartupErrorWindow(ex.Message);
            _error.Closed += (_, _) => Shutdown(1);
            _error.Show();
            return;
        }
        finally { _starting = false; }
        if (snapshot is not null)
        {
            await _main.SnapshotAsync(Path.GetFullPath(snapshot));
            Quit();
        }
    }

    private void ShowMain()
    {
        if (_main is null) return;
        _main.CloseTrayNotice();
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    private const int AnyProcess = -1; // ASFW_ANY

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>Signing out or shutting down Windows closes the windows: no tray notice then.</summary>
    public bool IsSessionEnding { get; private set; }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsSessionEnding = true;
        base.OnSessionEnding(e);
    }

    private void StopSending() => _node?.StopAllSending();

    private void PowerChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) _node?.NotifyResume();
    }

    public void Quit() => End(restart: false);

    /// <summary>Ends completely, then starts again with the same profile. The window is shown: somebody asked for it.</summary>
    public void Restart() => End(restart: true);

    private async void End(bool restart)
    {
        if (_quitting || _starting) return;
        _quitting = true;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerChanged;
        _main?.CloseTrayNotice();
        _tray?.Dispose();
        _main?.SavePlacement();
        _main?.AllowClose();
        _main?.Close();
        _page?.Dispose();
        if (_host is not null) await _host.DisposeAsync();
        if (_node is not null) await _node.DisposeAsync();
        _single?.ReleaseMutex();
        ReleaseInstance();
        // Both names must be gone, or the new one takes this one for a running app.
        if (restart && Environment.ProcessPath is { } exe)
        {
            var next = new System.Diagnostics.ProcessStartInfo(exe);
            foreach (var a in Environment.GetCommandLineArgs().Skip(1).Where(a => a != Autostart.BackgroundArgument && a != "--startup")) next.ArgumentList.Add(a);
            try { System.Diagnostics.Process.Start(next)?.Dispose(); }
            catch (System.ComponentModel.Win32Exception ex) { RuntimeLog.Error("restart", ex); }
        }
        Shutdown(0);
    }

    private void ReleaseInstance()
    {
        if (_single is null) return;
        _management?.Dispose();
        _dispatcher?.Dispose();
        _showWait?.Unregister(null);
        _showRequest?.Dispose();
        _single?.Dispose();
        _single = null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ReleaseInstance();
        base.OnExit(e);
    }
}
