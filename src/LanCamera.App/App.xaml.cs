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
    public const string Version = "v0.1.19";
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
    private RoleWindow? _asking;
    private bool _starting;
    private bool _showAfterStart;
    private bool _quitting;

    internal static App Here => (App)Current;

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
            if (_asking is not null) { _asking.WindowState = WindowState.Normal; _asking.Activate(); return; }
            if (_starting) { _showAfterStart = true; return; }
            if (_error is not null) { _error.Activate(); return; }
            if (_main is not null) { ShowMain(); return; }
            _starting = true;
            _ = StartCameraAsync(data, test, Opt("--ui-snapshot"), background, null);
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
        if (_asking is not null) return null;
        if (_starting || _quitting) return "起動または終了の処理中です。";
        if (_main?.OwnedWindows.OfType<AdjustWindow>().Any() == true) return "調整画面を閉じてください。";
        if (_node?.Subscriptions.Snapshot().Any() == true || _node?.SendingBrowserVideo == true || _node?.Composition?.Stats().ConsumerActive == true) return "配信と会議アプリでの使用を止めてから終了してください。";
        return null;
    }

    /// <param name="change">The role to go on with, changed in the settings. Otherwise it is asked for, except at the start of Windows.</param>
    private async Task StartCameraAsync(string data, bool test, string? snapshot, bool background, NodeRole? change)
    {
        // 無表示の管理起動ではここに入らず、撮影・通信・設定の復元は表示要求まで待つ。
        await System.Windows.Threading.Dispatcher.Yield();
        if (change is null)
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
            var role = change ?? profile.RoleOnRestart ?? profile.Role; // RoleOnRestart: chosen in v0.1.13 or older
            if (change is null && snapshot is null && !background)
            {
                _asking = new RoleWindow(role);
                var chosen = await _asking.AskAsync();
                _asking = null;
                if (chosen is null)
                {
                    _starting = false;
                    Quit();
                    return;
                }
                role = chosen.Value;
            }
            if (role != profile.Role || profile.RoleOnRestart is not null)
            {
                profile = profile with { Role = role, RoleOnRestart = null };
                profile.Save(Path.Combine(data, "profile.json"));
            }
            _node = new LanCameraNode(data, profile);
            await _node.StartAsync();
            _host = new NodeHost(_node);
            await _host.StartAsync();
            if (_host.SharePoint is { } link) _page = new SharePointPage(_host, link, data);
            _main = new MainWindow(_host, data, _page);
            _tray = new TrayIcon(_node, ShowMain, StopSending, Quit, _main.StopScreenShare);
            Microsoft.Win32.SystemEvents.PowerModeChanged += PowerChanged;
            _changeRole = next => ChangeRoleAsync(data, test, next);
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
            await _main!.SnapshotAsync(Path.GetFullPath(snapshot));
            Quit();
        }
    }

    private Func<NodeRole, Task>? _changeRole;

    /// <summary>Goes on with another role at once: what is connected ends and comes back, the app itself keeps running.</summary>
    internal void ChangeRole(NodeRole role)
    {
        if (!_starting && !_quitting && _node is not null && _node.Profile.Role != role) _ = _changeRole?.Invoke(role);
    }

    private async Task ChangeRoleAsync(string data, bool test, NodeRole role)
    {
        _starting = true;
        var old = _main!;
        old.SavePlacement();
        old.Freeze($"「{Roles.Text(role)}」に切り替えています…");
        _main = null;
        try
        {
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background); // the text is drawn first
            await EndNodeAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RuntimeLog.Error("role change", ex);
        }
        // The old window stays until the new one covers it.
        await StartCameraAsync(data, test, null, background: false, role);
        old.Close();
    }

    private async Task EndNodeAsync()
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerChanged;
        _tray?.Dispose();
        _page?.Dispose();
        var (host, node) = (_host, _node);
        (_tray, _page, _host, _node) = (null, null, null, null);
        if (host is not null) await host.DisposeAsync();
        if (node is not null) await node.DisposeAsync();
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

    private void StopSending()
    {
        _main?.StopScreenShare();
        _node?.StopAllSending();
    }

    private void PowerChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) _node?.NotifyResume();
    }

    public async void Quit()
    {
        if (_asking is not null) { _asking.Close(); return; } // comes back here
        if (_quitting || _starting) return;
        _quitting = true;
        _main?.CloseTrayNotice();
        _main?.SavePlacement();
        _main?.AllowClose();
        _main?.Close();
        await EndNodeAsync();
        _single?.ReleaseMutex();
        ReleaseInstance();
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
