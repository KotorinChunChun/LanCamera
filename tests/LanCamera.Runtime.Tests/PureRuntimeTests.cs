using System.Net.NetworkInformation;
using LanCamera.Core;
using LanCamera.Runtime;
using LanCamera.Runtime.Net;

namespace LanCamera.Runtime.Tests;

public class WindowPlacementTests
{
    private static readonly ScreenInfo Primary = new("\\\\.\\DISPLAY1", true, new ScreenRect(0, 0, 1600, 1152));
    private static readonly ScreenInfo Secondary = new("\\\\.\\DISPLAY2", false, new ScreenRect(1600, 0, 1600, 1152));

    [Fact]
    public void First_start_goes_to_secondary_monitor()
    {
        var p = WindowPlacementStore.Resolve(null, [Primary, Secondary], 1280, 800);
        Assert.True(p.Left >= 1600 && p.Left + p.Width <= 3200);
        Assert.Equal("\\\\.\\DISPLAY2", p.ScreenDevice);
    }

    [Fact]
    public void Saved_position_and_state_are_restored()
    {
        var saved = new WindowPlacementData(1700, 50, 1200, 900, true, null);
        var p = WindowPlacementStore.Resolve(saved, [Primary, Secondary], 1280, 800);
        Assert.Equal(1700, p.Left);
        Assert.True(p.Maximized);
        var dir = Path.Combine(Path.GetTempPath(), "lcm-wp-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "window.json");
        try
        {
            WindowPlacementStore.Save(path, p);
            Assert.Equal(p, WindowPlacementStore.Load(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Spanned_remote_desktop_screen_uses_right_half()
    {
        var span = new ScreenInfo("WinDisc", true, new ScreenRect(0, 0, 3200, 1152));
        var p = WindowPlacementStore.Resolve(null, [span], 1280, 800);
        Assert.True(p.Left >= 1600 && p.Left + p.Width <= 3200, $"left={p.Left}");
    }

    [Fact]
    public void Offscreen_saved_position_falls_back_to_secondary()
    {
        var saved = new WindowPlacementData(5000, 3000, 1200, 900, false, null);
        var p = WindowPlacementStore.Resolve(saved, [Primary, Secondary], 1280, 800);
        Assert.InRange(p.Left, 1600, 3200);
        var single = WindowPlacementStore.Resolve(saved, [Primary], 1280, 800);
        Assert.InRange(single.Left, 0, 1600);
    }
}

public class ProfileTests
{
    [Fact]
    public void Test_profile_is_confined_to_loopback()
    {
        var p = new NodeProfile { TestProfile = true, DiscoveryEnabled = true }.Validate();
        Assert.False(p.DiscoveryEnabled);
        Assert.Equal(System.Net.IPAddress.Loopback, p.BindAddress);
        Assert.Throws<InvalidOperationException>(() => new NodeProfile { TestProfile = true, ManualPeers = [new("x", "192.168.1.5", 1)] }.Validate());
        Assert.Throws<InvalidOperationException>(() => new NodeProfile { TestProfile = true, Broker = new BrokerSettings { Enabled = true, Url = "https://broker.example.com/" } }.Validate());
        new NodeProfile { TestProfile = true, ManualPeers = [new("x", "127.0.0.1", 1)], Broker = new BrokerSettings { Enabled = true, Url = "https://127.0.0.1:5001/" } }.Validate();
    }

    [Fact]
    public void Profile_roundtrip_and_broken_file_recovery()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lcm-prof-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "profile.json");
        try
        {
            var p = NodeProfile.LoadOrCreate(path, () => new NodeProfile { Name = "B", Role = NodeRole.Both, AllowedCameraKeys = ["cam-1"] });
            var again = NodeProfile.LoadOrCreate(path, () => new NodeProfile());
            Assert.Equal("B", again.Name);
            Assert.Equal(["cam-1"], again.AllowedCameraKeys);
            File.WriteAllText(path, "{{{");
            var recovered = NodeProfile.LoadOrCreate(path, () => new NodeProfile { Name = "fresh" });
            Assert.Equal("fresh", recovered.Name);
            Assert.True(File.Exists(path + ".broken"));
            Assert.Equal(p.Role, again.Role);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class LogTests
{
    [Theory]
    [InlineData("PIN=123456")]
    [InlineData("Authorization: Bearer sample")]
    [InlineData("Cookie: name=value; id=short")]
    [InlineData("{\"token\":\"sample\"}")]
    [InlineData("uri?code=1234")]
    public void Short_secret_values_and_untrusted_exception_messages_are_never_written(string field)
    {
        var line = RuntimeLog.Redact("operation\r\n" + field);
        Assert.Contains("[redacted]", line, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', line);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain(field, RuntimeLog.Describe(new IOException(field)), StringComparison.Ordinal);
    }

    [Fact]
    public void Redacts_secret_like_strings()
    {
        var s = RuntimeLog.Redact("key=" + new string('a', 64) + " token=" + Convert.ToBase64String(new byte[48]) + " ok");
        Assert.DoesNotContain(new string('a', 64), s, StringComparison.Ordinal);
        Assert.Contains("ok", s, StringComparison.Ordinal);
        Assert.Contains("[redacted]", s, StringComparison.Ordinal);
    }

    [Fact]
    public void Cleanup_removes_logs_older_than_seven_days()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lcm-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var old = Path.Combine(dir, "a-20261201.log");
            var fresh = Path.Combine(dir, "a-20261218.log");
            File.WriteAllText(old, "x");
            File.WriteAllText(fresh, "x");
            File.SetLastWriteTime(old, DateTime.Now.AddDays(-8));
            File.SetLastWriteTime(fresh, DateTime.Now.AddDays(-6));
            Assert.Equal(1, RuntimeLog.Cleanup(dir, DateTime.Now));
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(fresh));
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class NetworkInventoryTests
{
    [Theory]
    [InlineData(NetworkInterfaceType.Wireless80211, "Intel(R) Wi-Fi 6E AX211", "Wi-Fi", LocalLinkType.WiFi)]
    [InlineData(NetworkInterfaceType.Ethernet, "Realtek PCIe GbE Family Controller", "イーサネット", LocalLinkType.Ethernet)]
    [InlineData(NetworkInterfaceType.Wireless80211, "Microsoft Wi-Fi Direct Virtual Adapter #2", "ローカル エリア接続* 2", LocalLinkType.WiFiDirect)]
    [InlineData(NetworkInterfaceType.Ethernet, "Hyper-V Virtual Ethernet Adapter", "vEthernet (Default Switch)", LocalLinkType.Virtual)]
    [InlineData(NetworkInterfaceType.Loopback, "Software Loopback Interface 1", "Loopback", LocalLinkType.Loopback)]
    public void Classifies_interfaces(NetworkInterfaceType t, string desc, string name, LocalLinkType expected)
        => Assert.Equal(expected, NetworkInventory.Classify(t, desc, name));

    [Fact]
    public void Enumerates_without_throwing()
    {
        var list = NetworkInventory.Enumerate();
        Assert.Contains(list, i => i.Type == LocalLinkType.Loopback);
    }
}

public class InputHardeningTests
{
    [Theory]
    [InlineData("cam-e75bbe2f84bf", true)]
    [InlineData("test-1", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("a/b", false)]
    [InlineData("x\ny", false)]
    public void Camera_keys_from_peers_are_validated(string? key, bool ok) => Assert.Equal(ok, LanCameraNode.IsValidKey(key));

    [Fact]
    public void Overlong_camera_key_is_refused() => Assert.False(LanCameraNode.IsValidKey(new string('a', 65)));

    [Fact]
    public void Logged_peer_text_has_no_control_characters()
    {
        Assert.Equal("cam.subscribeINFO fake", LanCameraNode.SafeText("cam.subscribe\r\nINFO fake"));
        Assert.Equal("-", LanCameraNode.SafeText(null));
    }

    [Fact]
    public void Discovered_names_lose_control_and_bidi_override_characters()
    {
        Assert.Equal("会議室PCtxt.exe", LanCameraNode.SanitizeName("会議室PC\u202Etxt.exe\u0007"));
        Assert.Equal(40, LanCameraNode.SanitizeName(new string('あ', 100)).Length);
    }

    [Fact]
    public void Product_profile_never_keeps_test_generators()
    {
        var p = new NodeProfile { TestProfile = false, TestSources = [new TestSourceSettings(1, 1280, 720, 30, "x")] }.Validate();
        Assert.Empty(p.TestSources);
        var t = new NodeProfile { TestProfile = true, TestSources = [new TestSourceSettings(1, 1280, 720, 30, "x")] }.Validate();
        Assert.Single(t.TestSources);
    }
}
