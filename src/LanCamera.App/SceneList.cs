using System.Windows;
using System.Windows.Controls;
using LanCamera.Runtime.Net;

namespace LanCamera.App;

/// <summary>「シーンの管理」: name, overwrite and delete for every saved scene; the last two ask on the button itself.</summary>
internal sealed class SceneList(LanCameraNode node, StackPanel body, Action<string> overwrite)
{
    private readonly StackPanel _rows = new();
    private string _shown = "-";

    public void Build(out Action refresh)
    {
        body.Children.Add(_rows);
        refresh = Refresh;
        Refresh();
    }

    private void Refresh()
    {
        var scenes = node.Scenes.Scenes;
        var used = node.NewSceneName() is not null;
        var now = $"{used}|{string.Join("|", scenes.Select(s => s.Id + s.Name))}";
        // Not while a button waits for its second press or a name is being typed.
        if (now == _shown || TwoStep.Armed || (_shown != "-" && _rows.IsKeyboardFocusWithin && scenes.Count == _rows.Children.Count && System.Windows.Input.Keyboard.FocusedElement is TextBox)) return;
        _shown = now;
        _rows.Children.Clear();
        if (scenes.Count == 0) _rows.Children.Add(Ui.Line("保存したシーンはありません", sub: true));
        foreach (var s in scenes)
        {
            var id = s.Id;
            var name = new TextBox { Text = s.Name, MaxLength = 64, VerticalContentAlignment = VerticalAlignment.Center }.Named($"シーンの名前 {s.Name}");
            var rename = new Button { Content = "名前を変更", IsEnabled = false }.Named($"名前を変更 {s.Name}");
            name.TextChanged += (_, _) => rename.IsEnabled = name.Text.Trim() is { Length: > 0 } text && text != node.Scenes.Find(id)?.Name;
            void Rename()
            {
                if (!node.RenameScene(id, name.Text)) return;
                _shown = "-";
                Refresh();
            }
            rename.Click += (_, _) => Rename();
            name.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter && rename.IsEnabled) { e.Handled = true; Rename(); } };
            var over = TwoStep.Create("今の配置で上書き", s.Name, () => overwrite(id));
            over.IsEnabled = used;
            var delete = TwoStep.Create("削除", s.Name, () => { node.Scenes.Remove(id); Refresh(); });
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            foreach (var b in new[] { delete, over, rename })
            {
                DockPanel.SetDock(b, Dock.Right);
                row.Children.Add(b);
            }
            row.Children.Add(name);
            _rows.Children.Add(row);
        }
    }
}
