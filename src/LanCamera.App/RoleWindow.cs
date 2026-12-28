using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LanCamera.Runtime;

namespace LanCamera.App;

internal static class Roles
{
    public static readonly (NodeRole Role, string Name, string About)[] All =
    [
        (NodeRole.Both, "送受信", "カメラを送り、届いた映像も使う"),
        (NodeRole.Sender, "送信", "このPCのカメラを送る"),
        (NodeRole.Receiver, "受信", "届いた映像を切り替えて使う"),
        (NodeRole.Display, "表示", "受信機の本番を映す"),
    ];

    public static string Text(NodeRole role) => All.First(r => r.Role == role).Name;
}

/// <summary>Asked at every start by a person, before any camera or connection is opened. The last role has the focus.</summary>
internal sealed class RoleWindow : Window
{
    public NodeRole? Chosen { get; private set; }

    public RoleWindow(NodeRole last)
    {
        Title = App.Title("役割の選択");
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = (Brush)Application.Current.Resources["Bg"];
        var choices = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2, Margin = new Thickness(16) };
        foreach (var (role, name, about) in Roles.All)
        {
            var button = new Button
            {
                Width = 300,
                Height = 110,
                Margin = new Thickness(6),
                BorderBrush = Ui.Res(role == last ? "Accent" : "Line"),
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = name, FontSize = 24, HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock { Text = about, Foreground = Ui.Res("SubText"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) },
                    },
                },
            }.Named(name);
            button.Click += (_, _) => { Chosen = role; Close(); };
            choices.Children.Add(button);
            if (role == last) Loaded += (_, _) => button.Focus();
        }
        Content = choices;
    }

    /// <summary>Null: closed without a choice.</summary>
    public Task<NodeRole?> AskAsync()
    {
        var done = new TaskCompletionSource<NodeRole?>();
        Closed += (_, _) => done.TrySetResult(Chosen);
        Show();
        Activate();
        return done.Task;
    }
}
