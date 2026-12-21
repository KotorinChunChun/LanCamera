using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LanCamera.App;

/// <summary>Shown the first time the main window is closed: the app stays in the tray (no OS message box).</summary>
internal sealed class TrayNoticeWindow : Window
{
    public TrayNoticeWindow(Rect mainWindow, Action quit)
    {
        Title = App.Title("トレイで動作中");
        Width = 600;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        Background = (Brush)Application.Current.Resources["Bg"];
        // Same monitor as the window that was just closed.
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = mainWindow.Left + Math.Max(0, (mainWindow.Width - Width) / 2);
        Top = mainWindow.Top + Math.Max(0, (mainWindow.Height - 260) / 2);
        var ok = new Button { Content = "このまま動かす", IsDefault = true, IsCancel = true };
        ok.Click += (_, _) => Close();
        var end = new Button { Content = "アプリを終了" };
        end.Click += (_, _) => { Close(); quit(); };
        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new TextBlock { Text = "LanCamera はトレイで動作中です", FontSize = 20, Margin = new Thickness(0, 0, 0, 8) },
                new TextBlock
                {
                    Text = "画面を閉じても、使用中と配信中のカメラは動き続けます。\n画面を戻す：トレイの LanCamera アイコンをダブルクリック、またはアプリをもう一度起動\n終了する：トレイのアイコンを右クリックして「終了」",
                    TextWrapping = TextWrapping.Wrap,
                },
                new TextBlock { Text = "この案内は初回だけ表示します。", Foreground = (Brush)Application.Current.Resources["SubText"], Margin = new Thickness(0, 6, 0, 8) },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { end, ok } },
            },
        };
    }
}
