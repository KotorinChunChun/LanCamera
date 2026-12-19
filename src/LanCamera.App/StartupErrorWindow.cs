using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LanCamera.App;

/// <summary>Own error window (no OS message box).</summary>
internal sealed class StartupErrorWindow : Window
{
    public StartupErrorWindow(string message)
    {
        Title = App.Title("起動エラー");
        Width = 560;
        Height = 240;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = (Brush)Application.Current.Resources["Bg"];
        var close = new Button { Content = "閉じる", HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Children =
            {
                new TextBlock { Text = "LanCamera を起動できませんでした", FontSize = 20, Margin = new Thickness(0, 0, 0, 10) },
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["SubText"] },
                close,
            },
        };
    }
}
