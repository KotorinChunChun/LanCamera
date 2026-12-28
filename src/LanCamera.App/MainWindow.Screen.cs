using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using LanCamera.Runtime;
using LanCamera.Runtime.Net;
using Windows.Graphics.Capture;

namespace LanCamera.App;

public partial class MainWindow
{
    private ScreenInput? _screen;
    private CancellationTokenSource? _sharing;
    private readonly Dictionary<Window, uint> _excluded = [];

    private async void OnScreenShare(object sender, RoutedEventArgs args)
    {
        if (_sharing is not null) { StopScreenShare(); return; }
        if (_allowClose || _node.IsDisplay) return;
        using var lifetime = new CancellationTokenSource();
        _sharing = lifetime;
        ScreenButton.IsEnabled = false;
        ScreenButton.Content = "画面を選択中";
        string? failure = null;
        try
        {
            if (!GraphicsCaptureSession.IsSupported())
            {
                failure = "この環境では画面共有を利用できません。";
                return;
            }
            var picker = new GraphicsCapturePicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, new WindowInteropHelper(this).Handle);
            var item = await picker.PickSingleItemAsync();
            if (item is null || lifetime.IsCancellationRequested || _allowClose) return;
            if (item.DisplayName.Contains("LanCamera", StringComparison.OrdinalIgnoreCase))
            {
                failure = "映像のループを避けるため、LanCamera 以外の画面を選んでください。";
                return;
            }
            if (!ExcludeFromShare(this) || (_full is not null && !ExcludeFromShare(_full))
                || OwnedWindows.OfType<AdjustWindow>().Any(w => !ExcludeFromShare(w)))
            {
                failure = "LanCamera の映り込みを防止できないため、共有を開始できません。";
                return;
            }
            var input = _screen = _node.BeginScreenInput();
            ScreenButton.IsEnabled = true;
            ScreenButton.Content = "画面共有を停止";
            ScreenButton.Background = (Brush)FindResource("Program");
            ScreenButton.ToolTip = "共有中の画面をカメラ一覧と出力から外し、配信も停止します。";
            RefreshStatus();
            await Task.Run(() => WindowCapture.RunAsync(item, input, lifetime.Token));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!lifetime.IsCancellationRequested)
            {
                RuntimeLog.Warn($"screen share: {ex.GetType().Name} 0x{ex.HResult:X8}");
                failure = "画面を取得できません。共有先のウィンドウや Windows の権限を確認してください。";
            }
        }
        finally
        {
            StopScreenShare();
            _sharing = null;
            foreach (var (window, old) in _excluded)
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd != 0) WindowCapture.SetWindowDisplayAffinity(hwnd, old);
            }
            _excluded.Clear();
            ScreenButton.IsEnabled = true;
            ScreenButton.Content = "画面を追加";
            ScreenButton.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
            ScreenButton.ToolTip = "画面またはウィンドウをカメラ一覧に追加します。音声は含みません。";
            if (!_allowClose)
            {
                if (failure is not null)
                {
                    Message.Text = failure;
                    Message.Foreground = (Brush)FindResource("Warn");
                    _messageAt = DateTime.UtcNow;
                    ScreenButton.ToolTip = failure;
                }
                RefreshStatus();
            }
        }
    }

    internal void StopScreenShare()
    {
        _sharing?.Cancel();
        _screen?.Dispose();
        _screen = null;
    }

    // The main monitor and the optional full-screen output must never feed back into a shared monitor.
    private bool ExcludeFromShare(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0 || !WindowCapture.Exclude(hwnd, out uint old)) return false;
        _excluded.TryAdd(window, old);
        return true;
    }
}
