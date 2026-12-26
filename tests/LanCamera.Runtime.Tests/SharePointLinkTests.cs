using System.Collections.Concurrent;
using System.Text.Json;
using LanCamera.Core;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Net;

namespace LanCamera.Runtime.Tests;

/// <summary>v0.1.8: the app's side of the SharePoint page, and the code over the program. Loopback test profile only.</summary>
public sealed class SharePointLinkTests : IDisposable
{
    private const string Page = "http://127.0.0.1:9/sites/x/SitePages/SpLanCamera.aspx";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lcm-page-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("https://a.sharepoint.com/sites/x/SitePages/P.aspx?env=WebView&to=1#z", "https://a.sharepoint.com/sites/x/SitePages/P.aspx")]
    [InlineData(" https://A.sharepoint.com/SitePages/P.aspx ", "https://a.sharepoint.com/SitePages/P.aspx")]
    [InlineData("http://a.sharepoint.com/SitePages/P.aspx", null)]
    [InlineData("https://a.sharepoint.com.example.com/SitePages/P.aspx", null)]
    [InlineData("https://asharepoint.com/SitePages/P.aspx", null)]
    [InlineData("https://u:p@a.sharepoint.com/SitePages/P.aspx", null)]
    [InlineData("https://a.sharepoint.com/SitePages/", null)]
    [InlineData("http://127.0.0.1/P.aspx", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_a_page_of_sharepoint_is_accepted(string? text, string? expected) => Assert.Equal(expected, SharePointLink.PageAddress(text, false)?.ToString());

    [Fact]
    public async Task A_phone_is_served_inside_this_pc_without_opening_the_browser_page()
    {
        var node = new LanCameraNode(_dir, new NodeProfile
        {
            Name = "会議室", TestProfile = true, ControlPort = 0, MediaPort = 0, OutputChannel = null, RegisterVirtualCamera = false, PhysicalCamerasEnabled = false,
            DiscoveryEnabled = false, TestSources = [], SharePointEnabled = true, SharePointUrl = Page,
        });
        await using var _ = node;
        await node.StartAsync();
        await using var host = new NodeHost(node);
        await host.StartAsync();
        Assert.NotNull(host.Remote);
        Assert.Empty(host.RemoteAddresses()); // not offered as an address, not turned on either
        Assert.False(node.Profile.RemoteControlEnabled);

        var link = host.SharePoint!;
        var sent = new BlockingCollection<JsonElement>();
        link.Outgoing += t => sent.Add(JsonDocument.Parse(t).RootElement.Clone());
        JsonElement Next(string t)
        {
            while (sent.TryTake(out var m, 10000)) if (m.GetProperty("t").GetString() == t) return m;
            throw new TimeoutException(t);
        }
        link.Opening();
        Assert.Null(node.JoinLink);
        link.Receive("not json");
        link.Receive("""{"t":"ready","personId":"1x","personName":"n"}""");
        Assert.Empty(sent);
        link.Receive("""{"t":"ready","personId":"10","personName":"試験 太郎"}""");
        var start = Next("start");
        Assert.Equal("会議室", start.GetProperty("name").GetString());
        Assert.Equal($"{Page}?env=WebView&to={start.GetProperty("id").GetString()}.10", node.JoinLink);
        link.Receive("""{"t":"state","ok":true}""");
        Assert.Equal(PageState.Waiting, link.State);

        link.Receive("""{"t":"peer","p":"short","personId":"20","deviceId":"bbbbbbbbbbbbbbbb"}""");
        Assert.Equal(0, link.Connected);
        link.Receive("""{"t":"peer","p":"aaaaaaaaaaaaaaaa","personId":"20","personName":"試験 花子","deviceId":"bbbbbbbbbbbbbbbb","deviceName":"iPhone"}""");
        Next("welcome");
        link.Receive("""{"t":"open","p":"aaaaaaaaaaaaaaaa","c":1,"path":"/rpc"}""");
        Next("data");
        link.Receive($$"""{"t":"data","p":"aaaaaaaaaaaaaaaa","c":1,"b":"{{Convert.ToBase64String([3, .. """{"id":1,"path":"/api/state"}"""u8])}}"}""");
        var state = Convert.FromBase64String(Next("data").GetProperty("b").GetString()!);
        Assert.Contains("\\u0022canControl\\u0022:false", System.Text.Encoding.UTF8.GetString(state), StringComparison.Ordinal);

        await host.SetSharePointAsync(false, Page);
        Assert.Null(host.Remote);
        Assert.Equal(0, Next("end").GetProperty("code").GetInt32());
        Assert.Equal(0, link.Connected);
        link.Closed();
        Assert.Null(node.JoinLink);
    }

    [Fact]
    public async Task The_code_over_the_program_can_be_read_and_is_not_in_the_preview()
    {
        const string text = "https://example.sharepoint.com/sites/abcdefghijkl/SitePages/SpLanCamera.aspx?env=WebView&to=0123456789abcdef.12345";
        using var engine = new CompositionEngine(new Switcher(new Scene("none", "none", LayoutKind.Single, [], Transition.Cut), null, _ => true),
            new CompositionOptions { OutputChannel = null, DefaultWidth = 1280, DefaultHeight = 720, MonitorWidth = 1280, MonitorHeight = 720 });
        string? program = null, preview = null;
        var pictures = 0;
        engine.ProgramMonitor += m => { program = Read(m); Interlocked.Increment(ref pictures); };
        engine.PreviewMonitor += m => preview ??= Read(m);
        engine.SetQr(QrCode.Encode(text));
        engine.Start();
        for (var i = 0; i < 400 && program is null; i++) await Task.Delay(25);
        Assert.Equal(text, program);
        engine.SetQr(null);
        await Task.Delay(500);
        var before = pictures;
        for (var i = 0; i < 200 && pictures < before + 3; i++) await Task.Delay(25);
        Assert.Null(program);
        Assert.Null(preview);
    }

    private static string? Read(MonitorImage m) => QrReader.Read(m.Bgra, m.Width, m.Height);
}
