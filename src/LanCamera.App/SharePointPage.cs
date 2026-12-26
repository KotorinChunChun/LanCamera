using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using LanCamera.Runtime;
using Microsoft.Web.WebView2.Core;

namespace LanCamera.App;

/// <summary>
/// Keeps the SharePoint page open inside the app, normally unseen (v0.1.8). It runs on a thread of its own, so that
/// neither the video nor the window waits for the other. The window is shown only to sign in. Messages are taken from
/// the configured page alone.
/// </summary>
internal sealed partial class SharePointPage : IDisposable
{
    // The page must not slow down while nobody sees it, and has to tell the real addresses of this PC: a phone without
    // camera permission can only hide its own, so one side must be reachable.
    private const string Arguments = "--disable-features=CalculateNativeWinOcclusion,WebRtcHideLocalIpsWithMdns --disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60), Retry = TimeSpan.FromMinutes(5);

    private readonly NodeHost _host;
    private readonly SharePointLink _link;
    private readonly string _data;
    private readonly Dispatcher _dispatcher;
    private HwndSource? _window;
    private CoreWebView2Controller? _controller;
    private DispatcherTimer? _timer;
    private Uri? _page;
    private string? _error;
    private bool _busy, _shown, _elsewhere;
    private DateTime _opened, _troubleSince;

    public SharePointPage(NodeHost host, SharePointLink link, string dataDirectory)
    {
        (_host, _link, _data) = (host, link, Path.Combine(dataDirectory, "webview"));
        var ready = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "sharepoint page" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        _dispatcher = ready.Task.GetAwaiter().GetResult();
        _dispatcher.UnhandledException += (_, e) => { RuntimeLog.Error("sharepoint page", e.Exception); e.Handled = true; };
        _link.Outgoing += Send;
        _dispatcher.BeginInvoke(() =>
        {
            _timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromSeconds(5) };
            _timer.Tick += (_, _) => Watch();
            _timer.Start();
        });
        Apply();
    }

    /// <summary>One line for the settings, and whether signing in is what is missing.</summary>
    public (string Text, bool SignIn) Status
    {
        get
        {
            if (_host.Node.Profile.SharePointEnabled && _link.Page is null) return ("ページのアドレスを確認してください", false);
            if (!_host.Node.Profile.SharePointEnabled) return ("", false);
            if (Volatile.Read(ref _error) is { } error) return (error, false);
            return _link.State switch
            {
                PageState.Waiting => ($"待機しています（{_link.UserName}）{(_link.Connected > 0 ? $"　接続中 {_link.Connected}台" : "")}", false),
                PageState.Trouble => (_link.Trouble ?? "ページを使えません", true),
                _ => Volatile.Read(ref _elsewhere) ? ("サインインしてください", true) : ("ページを開いています…", true),
            };
        }
    }

    /// <summary>Follows the settings: opens the page, another one, or none.</summary>
    public void Apply() => _dispatcher.BeginInvoke(async () =>
    {
        var page = _link.Page;
        if (page == _page || _busy) return;
        _busy = true;
        try
        {
            _page = page;
            CloseView();
            if (page is null) _link.Closed();
            else await OpenAsync(page);
        }
        finally { _busy = false; }
        if (_link.Page != _page) Apply(); // changed meanwhile
    });

    private async Task OpenAsync(Uri page)
    {
        Volatile.Write(ref _error, null);
        _link.Opening();
        try
        {
            var options = new CoreWebView2EnvironmentOptions(Arguments) { AllowSingleSignOnUsingOSPrimaryAccount = !_host.Node.Profile.TestProfile };
            var environment = await CoreWebView2Environment.CreateAsync(null, _data, options);
            _window = new HwndSource(new HwndSourceParameters(App.Title("SharePoint"), 1100, 800) { WindowStyle = 0x00CF0000 }); // WS_OVERLAPPEDWINDOW, not visible
            _window.AddHook(Hook);
            _controller = await environment.CreateCoreWebView2ControllerAsync(_window.Handle);
            Fit();
            var view = _controller.CoreWebView2;
            var s = view.Settings;
            (s.AreDevToolsEnabled, s.AreDefaultContextMenusEnabled, s.IsStatusBarEnabled, s.AreDefaultScriptDialogsEnabled, s.IsPasswordAutosaveEnabled, s.IsGeneralAutofillEnabled) = (false, false, false, false, false, false);
            view.WebMessageReceived += (_, e) => { if (IsOurs(e.Source) && e.TryGetWebMessageAsString() is { } text) _link.Receive(text); };
            view.NavigationStarting += (_, e) => { if (!MayOpen(e.Uri)) e.Cancel = true; };
            view.NewWindowRequested += (_, e) => e.Handled = true;
            view.DownloadStarting += (_, e) => e.Cancel = true;
            view.PermissionRequested += (_, e) =>
            {
                // The page only receives: it never gets a camera or a microphone of this PC.
                e.State = IsOurs(e.Uri, originOnly: true) && e.PermissionKind is CoreWebView2PermissionKind.LocalNetwork or CoreWebView2PermissionKind.LoopbackNetwork
                    ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
                e.Handled = true;
            };
            view.SourceChanged += (_, _) => Volatile.Write(ref _elsewhere, !IsOurs(view.Source, originOnly: true));
            view.NavigationCompleted += (_, e) => { if (!e.IsSuccess) RuntimeLog.Warn($"sharepoint page: {e.WebErrorStatus}"); };
            view.ProcessFailed += (_, e) =>
            {
                RuntimeLog.Warn($"sharepoint page process: {e.ProcessFailedKind}");
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                    _dispatcher.BeginInvoke(Restart);
            };
            Load();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Volatile.Write(ref _error, "Microsoft Edge WebView2 ランタイムが必要です");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            RuntimeLog.Error("sharepoint page", ex);
            Volatile.Write(ref _error, "ページを開けませんでした");
        }
    }

    private void Load()
    {
        _opened = DateTime.UtcNow;
        _troubleSince = default;
        _link.Opening();
        _controller!.CoreWebView2.Navigate($"{_page}?env=WebView&receiver=1");
    }

    private void Restart()
    {
        if (_busy) return;
        _page = null;
        Apply();
    }

    private bool IsOurs(string? address, bool originOnly = false) => _page is { } page && Uri.TryCreate(address, UriKind.Absolute, out var at) &&
        at.GetLeftPart(UriPartial.Authority) == page.GetLeftPart(UriPartial.Authority) && (originOnly || string.Equals(at.AbsolutePath, page.AbsolutePath, StringComparison.OrdinalIgnoreCase));

    private bool MayOpen(string address) => Uri.TryCreate(address, UriKind.Absolute, out var to) &&
        (_host.Node.Profile.TestProfile ? to.IsLoopback || address == "about:blank" : to.Scheme == Uri.UriSchemeHttps || address == "about:blank");

    /// <summary>A page that stands still or lost its sign-in is opened again, but not while somebody signs in or is connected.</summary>
    private void Watch()
    {
        if (_busy || _page is null) return;
        var now = DateTime.UtcNow;
        if (_controller is null) // could not be opened
        {
            if (now - _opened > Retry) { _opened = now; Restart(); }
            return;
        }
        if (_link.State == PageState.Waiting && _shown && _link.Silence < Patience && !_elsewhere) HideWindow(); // signed in: done
        if (_link.State == PageState.Trouble) { if (_troubleSince == default) _troubleSince = now; } else _troubleSince = default;
        var still = _link.State is PageState.Waiting or PageState.Trouble && _link.Silence > Patience;
        var trouble = _troubleSince != default && now - _troubleSince > Retry && _link.Connected == 0;
        var neverCame = _link.State == PageState.Opening && now - _opened > Retry;
        if (!_shown && (still || trouble || neverCame)) Load();
    }

    private void Send(string text) => _dispatcher.BeginInvoke(() =>
    {
        try { if (_controller is { } c && IsOurs(c.CoreWebView2.Source)) c.CoreWebView2.PostWebMessageAsString(text); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { } // the page is going away
    });

    // ---------------------------------------------------------------- window

    /// <summary>For signing in. The password is typed into Microsoft's own page.</summary>
    public void ShowWindow() => _dispatcher.BeginInvoke(() =>
    {
        if (_window is null || _controller is null) return;
        _shown = true;
        _ = ShowWindow(_window.Handle, 9); // SW_RESTORE
        _ = SetForegroundWindow(_window.Handle);
        Fit();
        _controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
    });

    private void HideWindow()
    {
        _shown = false;
        if (_window is not null) _ = ShowWindow(_window.Handle, 0);
    }

    private nint Hook(nint hwnd, int message, nint w, nint l, ref bool handled)
    {
        if (message == 0x0005) Fit(); // WM_SIZE
        if (message != 0x0010) return 0; // WM_CLOSE: the page stays
        handled = true;
        HideWindow();
        return 0;
    }

    private void Fit()
    {
        if (_controller is null || _window is null || !GetClientRect(_window.Handle, out var r) || r.Right <= 0 || r.Bottom <= 0) return;
        _controller.Bounds = new System.Drawing.Rectangle(0, 0, r.Right, r.Bottom);
    }

    private void CloseView()
    {
        _controller?.Close();
        _controller = null;
        _window?.Dispose();
        _window = null;
        _shown = false;
    }

    public void Dispose()
    {
        _link.Outgoing -= Send;
        _dispatcher.Invoke(() => { _timer?.Stop(); CloseView(); }, TimeSpan.FromSeconds(5));
        _dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial bool GetClientRect(nint hwnd, out Rect rect);

    [LibraryImport("user32.dll", EntryPoint = "ShowWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial bool ShowWindow(nint hwnd, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial bool SetForegroundWindow(nint hwnd);
}
