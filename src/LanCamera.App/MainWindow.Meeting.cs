using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LanCamera.Core;
using LanCamera.Runtime.Net;

namespace LanCamera.App;

public partial class MainWindow
{
    private bool _meeting;
    private readonly Dictionary<InputRef, Button> _choices = [];

    private void OnMeetingMode(object sender, RoutedEventArgs e)
    {
        _meeting = !_meeting;
        MeetingButton.Content = _meeting ? "詳細操作" : "簡易表示";
        MeetingPanel.Visibility = _meeting ? Visibility.Visible : Visibility.Collapsed;
        PeerSummary.Visibility = ProgramStats.Visibility = TileScroll.Visibility = _meeting ? Visibility.Collapsed : Visibility.Visible;
        RefreshStatus();
    }

    private void OnMeetingAdd(object sender, RoutedEventArgs e) => ShowAdd();

    private void UpdateMeeting(SwitcherSnapshot? snap, IReadOnlyList<InputListItem> inputs)
    {
        if (snap is null || _node.IsDisplay) return;
        MeetingButton.Visibility = Visibility.Visible;
        if (!_meeting) return;
        MeetingTake.Visibility = snap.Instant ? Visibility.Collapsed : Visibility.Visible;
        MeetingTake.IsEnabled = snap.ActiveTransition is null && snap.Preview.Layers.Count > 0;
        foreach (var gone in _choices.Keys.Except(inputs.Select(i => i.Input)).ToList())
        {
            MeetingChoices.Children.Remove(_choices[gone]);
            _choices.Remove(gone);
        }
        var shown = snap.ShownTarget ?? snap.Shown;
        var planned = shown.Layout != snap.Preview.Layout || !shown.Layers.SequenceEqual(snap.Preview.Layers);
        var onAir = snap.Shown.Inputs.Concat(snap.ShownTarget?.Inputs ?? []).ToHashSet();
        foreach (var i in inputs)
        {
            if (!_choices.TryGetValue(i.Input, out var button))
            {
                var input = i.Input;
                button = new Button { MaxWidth = 300, MinHeight = 38 };
                button.Click += (_, _) =>
                {
                    var current = _node.Inputs().FirstOrDefault(a => a.Input == input);
                    if (current?.State == InputText.NotReceiving) Receive(input);
                    else if (current is not null) Select(input);
                };
                MeetingChoices.Children.Add(button);
                _choices.Add(input, button);
            }
            var selected = snap.Preview.Inputs.Contains(i.Input);
            var off = i.State == InputText.NotReceiving;
            var showing = onAir.Contains(i.Input);
            var badge = showing ? "本番　" : selected ? "切替予定　" : "";
            button.Content = badge + i.ShortName + (off ? "　受信する" : "");
            button.ToolTip = i.Name + "　" + i.State;
            button.BorderBrush = Ui.Res(showing ? "Program" : selected ? "Preview" : "Line");
            AutomationProperties.SetName(button, (off ? "受信 " : "選択 ") + i.Name);
        }

        var stats = _node.Composition?.Stats();
        var absent = onAir.Concat(snap.Preview.Inputs).Distinct().Where(i => _node.Composition?.IsReady(i) != true).ToList();
        var camera = $"本番　{ProgramName.Text}";
        if (snap.ActiveTransition is not null) camera += "（切替中）";
        if (planned) camera += $"　｜　切替予定　{PreviewName.Text}";
        var signal = absent.Count > 0 ? $"{NameOf(absent[0], inputs)}　映像待ち"
            : onAir.Count == 0 ? "本番未反映" : "映像受信中";
        var output = _node.Profile.TestProfile ? "試験用・会議出力なし"
            : stats?.OutputOwnerBusy == true ? "別の LanCamera が出力を使用中"
            : _node.VirtualCameraStatus switch
            {
                "active" => stats?.ConsumerActive == true ? "仮想カメラ使用中" : "仮想カメラ利用可能",
                "not-registered" => "仮想カメラ未登録",
                "error" => "仮想カメラ起動失敗",
                _ => "仮想カメラ出力なし",
            };
        var stopHint = _node.SendingStopped && stats is { ConsumerActive: true, OutputOwnerBusy: false }
            ? "　会議映像は会議アプリで停止してください" : "";
        MeetingState.Text = $"{camera}　／　{signal}　／　{output}{stopHint}";
        MeetingHint.Text = Message.Text.Length > 0 && Message.Foreground == FindResource("Warn") ? Message.Text
            : inputs.Count == 0 ? "カメラを接続するか「別端末を追加」を選んでください。"
            : snap.Preview.Layers.Count == 0 ? "使うカメラを選んでください。"
            : snap.Recovering.Count > 0 ? "復帰確認中です。安定すると元の配置に戻ります。"
            : absent.Count > 0 ? "送信側の配信と、このPCの受信を確認してください。"
            : !snap.Instant && planned && snap.ActiveTransition is null ? "切替予定の映像を確認して「本番に反映」を押してください。"
            : _node.Profile.TestProfile ? "この画面で本番の映像を確認できます。"
            : stats?.OutputOwnerBusy == true ? "同じPCのほかの LanCamera を確認してください。"
            : _node.VirtualCameraStatus != "active" ? "設定の「基本」で会議アプリへの出力を確認してください。"
            : stats?.ConsumerActive == true ? "映像を止めるときは会議アプリ側でもカメラをオフにしてください。"
            : "会議アプリのカメラで「LanCamera」を選択してください。";
    }
}
