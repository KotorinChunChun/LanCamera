using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using LanCamera.Core;

namespace LanCamera.Remote.Tests;

public sealed class RemoteAuthTests
{
    [Fact]
    public async Task Trusted_receiver_pin_is_scoped_to_one_local_https_server()
    {
        using var one = new TempDir();
        using var two = new TempDir();
        await using var a = await Harness.StartAsync(new TestTarget(one.Path), one.Path);
        await using var b = await Harness.StartAsync(new TestTarget(two.Path), two.Path);
        Assert.NotEqual(a.CertificateFingerprint, b.CertificateFingerprint);
        using var wrong = new Phone(b, a.CertificateFingerprint);
        await Assert.ThrowsAsync<HttpRequestException>(() => wrong.GetStateAsync());
        using var right = new Phone(b);
        Assert.Equal(Uri.UriSchemeHttps, right.Base.Scheme);
        Assert.Equal(HttpStatusCode.Unauthorized, (await right.GetStateAsync()).Status);
    }

    [Fact]
    public async Task Unregistered_browser_is_rejected_for_state_events_and_every_command()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = new Phone(host);
        var before = target.Switcher.Snapshot();

        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetStateAsync()).Status);
        using (var req = phone.Request(HttpMethod.Get, "/api/events"))
        using (var res = await phone.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead))
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);

        // Forged cookie and a CSRF header do not help.
        phone.Cookie = RemoteControlHost.SecureCookieName + "=" + new string('A', 43);
        phone.Csrf = "forged";
        foreach (var (path, body) in Commands(target, before.StateVersion))
        {
            var (status, json) = await phone.PostAsync(path, body);
            Assert.Equal(HttpStatusCode.Unauthorized, status);
            Assert.Equal("Unauthorized", json.Status());
        }
        Assert.Equal(before.StateVersion, target.Switcher.Snapshot().StateVersion);
        // No pairing code is open: pairing with a guess is refused as well.
        using (var res = await phone.PairAsync("000000")) Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Empty(host.Devices);
    }

    [Fact]
    public async Task Revoke_is_immediate_and_closes_the_event_stream()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        var id = Assert.Single(host.Devices).Id;

        using var req = phone.Request(HttpMethod.Get, "/api/events");
        using var res = await phone.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.StartsWith("text/event-stream", res.Content.Headers.ContentType!.ToString(), StringComparison.Ordinal);
        await using var stream = await res.Content.ReadAsStreamAsync();
        var buf = new byte[4096];
        var first = Encoding.UTF8.GetString(buf, 0, await stream.ReadAsync(buf));
        Assert.Contains("event: state", first, StringComparison.Ordinal);

        Assert.True(host.Revoke(id));
        Assert.Empty(host.Devices);

        // The stream must end (read returns 0) promptly.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (await stream.ReadAsync(buf, cts.Token) > 0)
        {
        }

        var before = target.Switcher.Snapshot().StateVersion;
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetStateAsync()).Status);
        var (status, _) = await phone.PostAsync("/api/select", new { expectedStateVersion = target.Switcher.Snapshot().StateVersion, requestId = Harness.NewId(), deviceId = target.DeviceId, input = TestTarget.B.ToString() });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        using (var req2 = phone.Request(HttpMethod.Get, "/api/events"))
        using (var res2 = await phone.Http.SendAsync(req2, HttpCompletionOption.ResponseHeadersRead))
            Assert.Equal(HttpStatusCode.Unauthorized, res2.StatusCode);
        Assert.Equal(before, target.Switcher.Snapshot().StateVersion);
        Assert.False(host.Revoke(id));
    }

    [Fact]
    public async Task Logout_and_expiry_end_the_registration()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path, lifetime: TimeSpan.FromSeconds(2));
        using var phone = await Harness.PairedPhoneAsync(host);
        using var other = await Harness.PairedPhoneAsync(host);
        Assert.Equal(2, host.Devices.Count);

        var (status, _) = await phone.PostAsync("/api/logout", new { deviceId = target.DeviceId });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetStateAsync()).Status);
        Assert.Single(host.Devices);

        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetStateAsync()).Status);
        Assert.Empty(host.Devices);
    }

    [Fact]
    public async Task Pair_cookie_is_secure_httponly_samesite_strict()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        var sc = phone.LastSetCookie!.ToLowerInvariant();
        Assert.StartsWith("__host-lancamera=", sc, StringComparison.Ordinal);
        Assert.Contains("secure", sc, StringComparison.Ordinal);
        Assert.Contains("httponly", sc, StringComparison.Ordinal);
        Assert.Contains("samesite=strict", sc, StringComparison.Ordinal);
        Assert.Contains("path=/", sc, StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", sc, StringComparison.Ordinal);
    }

    internal static IEnumerable<(string Path, object Body)> Commands(TestTarget target, long version) =>
    [
        ("/api/select", new { expectedStateVersion = version, requestId = Harness.NewId(), deviceId = target.DeviceId, input = TestTarget.B.ToString() }),
        ("/api/recall", new { expectedStateVersion = version, requestId = Harness.NewId(), deviceId = target.DeviceId, sceneId = "s2" }),
        ("/api/layout", new { expectedStateVersion = version, requestId = Harness.NewId(), deviceId = target.DeviceId, layout = "Grid2x2" }),
        ("/api/move", new { requestId = Harness.NewId(), deviceId = target.DeviceId, input = TestTarget.B.ToString() }),
        ("/api/save", new { requestId = Harness.NewId(), deviceId = target.DeviceId, expectedStateVersion = version }),
        ("/api/take", new { requestId = Harness.NewId(), deviceId = target.DeviceId, expectedStateVersion = version }),
        ("/api/cut", new { requestId = Harness.NewId(), deviceId = target.DeviceId, expectedStateVersion = version }),
        ("/api/logout", new { deviceId = target.DeviceId }),
    ];
}

public sealed class RemoteCommandTests
{
    [Fact]
    public async Task Duplicate_take_switches_program_once_and_stale_version_is_rejected()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);

        var (s1, sel) = await phone.PostAsync("/api/select", new { expectedStateVersion = target.Switcher.Snapshot().StateVersion, requestId = Harness.NewId(), deviceId = target.DeviceId, input = TestTarget.B.ToString() });
        Assert.Equal(HttpStatusCode.OK, s1);
        Assert.Equal("Done", sel.Status());
        var (_, state) = await phone.GetStateAsync();
        var shown = state.GetProperty("stateVersion").GetInt64();
        var programBefore = target.Switcher.Snapshot().ProgramVersion;

        // The same Take sent twice (double tap / network retry), concurrently and then once more.
        var requestId = Harness.NewId();
        var body = new { requestId, deviceId = target.DeviceId, expectedStateVersion = shown };
        var results = await Task.WhenAll(phone.PostAsync("/api/take", body), phone.PostAsync("/api/take", body));
        var again = await phone.PostAsync("/api/take", body);
        var all = results.Append(again).ToList();
        Assert.All(all, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Single(all, r => r.Body.Status() == "Done");
        Assert.Equal(2, all.Count(r => r.Body.Status() == "Duplicate"));
        var snap = target.Switcher.Snapshot();
        Assert.Equal(programBefore + 1, snap.ProgramVersion);
        Assert.Contains(TestTarget.B, snap.Program.Inputs);

        // A take from a screen showing an older version is refused and program stays.
        await phone.PostAsync("/api/select", new { expectedStateVersion = target.Switcher.Snapshot().StateVersion, requestId = Harness.NewId(), deviceId = target.DeviceId, input = TestTarget.C.ToString() });
        var (staleStatus, stale) = await phone.PostAsync("/api/take", new { requestId = Harness.NewId(), deviceId = target.DeviceId, expectedStateVersion = shown });
        Assert.Equal(HttpStatusCode.Conflict, staleStatus);
        Assert.Equal("StaleVersion", stale.Status());
        var (cutStatus, cut) = await phone.PostAsync("/api/cut", new { requestId = Harness.NewId(), deviceId = target.DeviceId, expectedStateVersion = shown });
        Assert.Equal(HttpStatusCode.Conflict, cutStatus);
        Assert.Equal("StaleVersion", cut.Status());
        var old = new { requestId = Harness.NewId(), deviceId = target.DeviceId, input = TestTarget.B.ToString(), expectedStateVersion = shown };
        foreach (var attempt in Enumerable.Range(0, 2))
        {
            var rejected = await phone.PostAsync("/api/select", old);
            Assert.Equal(HttpStatusCode.Conflict, rejected.Status);
            Assert.Equal("StaleVersion", rejected.Body.Status());
        }
        var recallOld = await phone.PostAsync("/api/recall", new { requestId = Harness.NewId(), deviceId = target.DeviceId, sceneId = "s2", expectedStateVersion = shown });
        Assert.Equal("StaleVersion", recallOld.Body.Status());
        Assert.Contains(TestTarget.C, target.Switcher.Snapshot().Preview.Inputs);
        Assert.Equal(programBefore + 1, target.Switcher.Snapshot().ProgramVersion);

        // Take without expectedStateVersion is not accepted.
        var (noVer, _) = await phone.PostAsync("/api/take", new { requestId = Harness.NewId(), deviceId = target.DeviceId });
        Assert.Equal(HttpStatusCode.BadRequest, noVer);
        Assert.Equal(programBefore + 1, target.Switcher.Snapshot().ProgramVersion);
    }

    [Fact]
    public async Task Select_recall_and_cut_go_through_the_switcher()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        var (_, recall) = await phone.PostAsync("/api/recall", new { expectedStateVersion = target.Switcher.Snapshot().StateVersion, requestId = Harness.NewId(), deviceId = target.DeviceId, sceneId = "s2" });
        Assert.Equal("Done", recall.Status());
        Assert.Equal("s2", target.Switcher.Snapshot().Preview.Id);
        Assert.Equal("s1", target.Switcher.Snapshot().Program.Id);
        var (_, state) = await phone.GetStateAsync();
        Assert.Equal("ボード", state.GetProperty("preview").GetProperty("name").GetString());
        Assert.Equal("試験PC", state.GetProperty("nodeName").GetString());
        var (_, cut) = await phone.PostAsync("/api/cut", new { requestId = Harness.NewId(), deviceId = target.DeviceId, expectedStateVersion = state.GetProperty("stateVersion").GetInt64() });
        Assert.Equal("Done", cut.Status());
        Assert.Equal("s2", target.Switcher.Snapshot().Program.Id);

        // Unknown input / scene and malformed request ids are refused before reaching the switcher.
        var v = target.Switcher.Snapshot().StateVersion;
        Assert.Equal(HttpStatusCode.BadRequest, (await phone.PostAsync("/api/select", new { expectedStateVersion = target.Switcher.Snapshot().StateVersion, requestId = Harness.NewId(), deviceId = target.DeviceId, input = "pc-x/none" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await phone.PostAsync("/api/recall", new { expectedStateVersion = target.Switcher.Snapshot().StateVersion, requestId = Harness.NewId(), deviceId = target.DeviceId, sceneId = "nope" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await phone.PostAsync("/api/select", new { expectedStateVersion = target.Switcher.Snapshot().StateVersion, requestId = "1", deviceId = target.DeviceId, input = TestTarget.A.ToString() })).Status);
        Assert.Equal(v, target.Switcher.Snapshot().StateVersion);
    }

    [Fact]
    public async Task Layout_and_order_are_shared_with_the_window()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        target.Switcher.Instant = true;
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        async Task<string?> Shown() => (await phone.GetStateAsync()).Body.GetProperty("layout").GetString();
        async Task<HttpStatusCode> Set(string path, object body) => (await phone.PostAsync(path, body)).Status;
        object Layout(string? layout) => new { requestId = Harness.NewId(), deviceId = target.DeviceId, layout };
        object Move(string? input, string? before) => new { requestId = Harness.NewId(), deviceId = target.DeviceId, input, before };

        var choices = (await phone.GetStateAsync()).Body.GetProperty("layouts").EnumerateArray().ToList();
        Assert.Equal(["自動", "単一", "左右", "上下", "2×2", "小窓", "メイン＋サブ"], choices.Select(c => c.GetProperty("name").GetString()));
        Assert.Equal("auto", await Shown());
        foreach (var id in choices.Select(c => c.GetProperty("id").GetString()).Reverse())
        {
            Assert.Equal(HttpStatusCode.OK, await Set("/api/layout", Layout(id)));
            Assert.Equal(id, await Shown());
        }
        Assert.True(target.Switcher.Snapshot().AutoLayout);
        target.Switcher.Execute(new SetLayoutCommand("window", CommandSource.Desktop, LayoutKind.PictureInPicture));
        Assert.Equal("PictureInPicture", await Shown());
        foreach (var bad in new[] { null, "", "Free", "1", "single" }) Assert.Equal(HttpStatusCode.BadRequest, await Set("/api/layout", Layout(bad)));
        Assert.Equal("PictureInPicture", await Shown());

        Assert.Equal(HttpStatusCode.OK, await Set("/api/move", Move(TestTarget.B.ToString(), TestTarget.A.ToString())));
        Assert.Equal(HttpStatusCode.OK, await Set("/api/move", Move(TestTarget.B.ToString(), null)));
        Assert.Equal([(TestTarget.B.ToString(), TestTarget.A.ToString()), (TestTarget.B.ToString(), null)], target.Moves);
        foreach (var bad in new[] { null, "pc-x/none" }) Assert.Equal(HttpStatusCode.BadRequest, await Set("/api/move", Move(bad, null)));
    }

    [Fact]
    public async Task A_scene_is_saved_with_the_name_of_the_pc_and_a_camera_is_told_that_it_is_on_air()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        target.Switcher.Instant = true;
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        async Task<bool> Is(string what) => (await phone.GetStateAsync()).Body.GetProperty(what).GetBoolean();
        async Task<HttpStatusCode> Save() => (await phone.PostAsync("/api/save", new { requestId = Harness.NewId(), deviceId = target.DeviceId })).Status;
        Assert.False(await Is("canSaveScene"));
        Assert.Equal(HttpStatusCode.BadRequest, await Save());
        target.NewSceneName = "左右　A＋B";
        Assert.True(await Is("canSaveScene"));
        Assert.Equal(HttpStatusCode.OK, await Save());
        Assert.Equal(["発表者", "ボード", "分割", "左右　A＋B"], target.Scenes().Select(s => s.Name));

        var id = host.Devices[0].Id;
        host.SetRoles(id, BrowserRoles.Camera); // sees nothing else of the program
        Assert.False(await Is("selfOnAir"));
        Assert.True(InputRef.TryParse(target.BrowserInputRef(id), out var self));
        target.Switcher.Execute(new SelectCameraCommand("w", CommandSource.Desktop, self));
        target.Switcher.Tick();
        Assert.True(await Is("selfOnAir"));
        Assert.False(await Is("canSaveScene"));
        Assert.Equal(HttpStatusCode.Forbidden, await Save());
    }

    [Fact]
    public async Task Csrf_origin_and_device_mismatch_are_rejected_without_state_change()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        using var other = await Harness.PairedPhoneAsync(host);
        var before = target.Switcher.Snapshot();

        foreach (var (path, body) in RemoteAuthTests.Commands(target, before.StateVersion))
        {
            // Missing CSRF header.
            var r = await phone.PostAsync(path, body, csrf: false);
            Assert.Equal(HttpStatusCode.Forbidden, r.Status);
            // Another browser's CSRF token.
            r = await phone.PostAsync(path, body, tweak: q => { q.Headers.Remove("X-LanCamera-CSRF"); q.Headers.Add("X-LanCamera-CSRF", other.Csrf); });
            Assert.Equal(HttpStatusCode.Forbidden, r.Status);
            // Foreign origin, missing origin, other port, http scheme.
            foreach (var origin in new[] { "https://evil.example", "null", phone.Origin.Replace("https:", "http:", StringComparison.Ordinal), "https://127.0.0.1:1" })
            {
                r = await phone.PostAsync(path, body, origin: origin);
                Assert.Equal(HttpStatusCode.Forbidden, r.Status);
            }
            r = await phone.PostAsync(path, body, tweak: q => q.Headers.Remove("Origin"));
            Assert.Equal(HttpStatusCode.Forbidden, r.Status);
            // Fetch metadata says cross-site.
            r = await phone.PostAsync(path, body, tweak: q => q.Headers.Add("Sec-Fetch-Site", "cross-site"));
            Assert.Equal(HttpStatusCode.Forbidden, r.Status);
            // Form-style body (no JSON).
            r = await phone.PostAsync(path, body, tweak: q => Harness.AddTextHeaders(q, "text/plain"));
            Assert.NotEqual(HttpStatusCode.OK, r.Status);
        }

        // deviceId of another PC (wrong target) or missing.
        foreach (var dev in new[] { "node-2", null })
        {
            foreach (var (path, body) in new (string, object)[]
            {
                ("/api/select", new { expectedStateVersion = before.StateVersion, requestId = Harness.NewId(), deviceId = dev, input = TestTarget.B.ToString() }),
                ("/api/recall", new { expectedStateVersion = before.StateVersion, requestId = Harness.NewId(), deviceId = dev, sceneId = "s2" }),
                ("/api/take", new { requestId = Harness.NewId(), deviceId = dev, expectedStateVersion = before.StateVersion }),
                ("/api/cut", new { requestId = Harness.NewId(), deviceId = dev, expectedStateVersion = before.StateVersion }),
                ("/api/logout", new { deviceId = dev }),
            })
            {
                var r = await phone.PostAsync(path, body);
                Assert.Equal(HttpStatusCode.Conflict, r.Status);
                Assert.Equal("WrongTarget", r.Body.Status());
            }
        }

        // A foreign Host header (DNS rebinding) is refused outright.
        using (var req = phone.Request(HttpMethod.Get, "/api/state"))
        {
            req.Headers.Host = "evil.example:" + phone.Base.Port;
            using var res = await phone.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        var after = target.Switcher.Snapshot();
        Assert.Equal(before.StateVersion, after.StateVersion);
        Assert.Equal(before.ProgramVersion, after.ProgramVersion);
        Assert.Equal(before.PreviewVersion, after.PreviewVersion);
        Assert.Equal(2, host.Devices.Count);
        Assert.Equal(HttpStatusCode.OK, (await phone.GetStateAsync()).Status);
    }

    [Fact]
    public async Task Get_requests_never_change_state()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        await phone.PostAsync("/api/select", new { expectedStateVersion = target.Switcher.Snapshot().StateVersion, requestId = Harness.NewId(), deviceId = target.DeviceId, input = TestTarget.B.ToString() });
        var before = target.Switcher.Snapshot();

        var gets = new[] { "/", "/index.html", "/app.js", "/app.css", "/api/state", "/api/pair", "/api/select", "/api/lens", "/api/recall", "/api/take", "/api/cut", "/api/logout", "/api/nope" };
        foreach (var path in gets)
        {
            foreach (var query in new[] { "", "?requestId=" + Harness.NewId() + "&deviceId=node-1&input=pc-b/cam1&sceneId=s2&expectedStateVersion=" + before.StateVersion })
            {
                using var req = phone.Request(HttpMethod.Get, path + query);
                req.Headers.Add("X-LanCamera-CSRF", phone.Csrf);
                req.Headers.Add("Origin", phone.Origin);
                using var res = await phone.Http.SendAsync(req);
                if (path.StartsWith("/api/", StringComparison.Ordinal) && path != "/api/state")
                    Assert.True(res.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound, path + " " + res.StatusCode);
            }
        }
        // The event stream is a GET too.
        using (var req = phone.Request(HttpMethod.Get, "/api/events"))
        using (var res = await phone.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            await using var s = await res.Content.ReadAsStreamAsync();
            Assert.True(await s.ReadAsync(new byte[1024]) > 0);
        }
        // HEAD / PUT / DELETE on command endpoints are refused as well.
        foreach (var m in new[] { HttpMethod.Head, HttpMethod.Put, HttpMethod.Delete })
        {
            using var req = phone.Request(m, "/api/take");
            using var res = await phone.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, res.StatusCode);
        }

        var after = target.Switcher.Snapshot();
        Assert.Equal(before.StateVersion, after.StateVersion);
        Assert.Equal(before.ProgramVersion, after.ProgramVersion);
        Assert.Single(host.Devices);
    }

    [Fact]
    public async Task Desktop_and_remote_operations_run_concurrently_and_stay_consistent()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        var sw = target.Switcher;
        var errors = new ConcurrentQueue<Exception>();
        using var stop = new CancellationTokenSource();

        var sampler = Task.Run(() =>
        {
            long last = 0, lastProgram = 0;
            while (!stop.IsCancellationRequested)
            {
                var s = sw.Snapshot();
                if (s.StateVersion < last || s.ProgramVersion < lastProgram) errors.Enqueue(new InvalidOperationException("version went backwards"));
                last = s.StateVersion;
                lastProgram = s.ProgramVersion;
            }
        });
        var desktop = Task.Run(() =>
        {
            var inputs = new[] { TestTarget.A, TestTarget.B, TestTarget.C };
            for (var i = 0; i < 300; i++)
            {
                try
                {
                    sw.Execute(new SelectCameraCommand(Guid.NewGuid().ToString(), CommandSource.Desktop, inputs[i % 3]));
                    sw.Execute(new TakeCommand(Guid.NewGuid().ToString(), CommandSource.Hotkey));
                    if (i % 10 == 0) target.RaiseChanged();
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }
        });
        var remote = Enumerable.Range(0, 4).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < 25; i++)
            {
                try
                {
                    var (_, st) = await phone.GetStateAsync();
                    var v = st.GetProperty("stateVersion").GetInt64();
                    var r1 = await phone.PostAsync("/api/recall", new { expectedStateVersion = v, requestId = Harness.NewId(), deviceId = target.DeviceId, sceneId = "s" + (1 + (i + w) % 3) });
                    var r2 = await phone.PostAsync(i % 2 == 0 ? "/api/take" : "/api/cut", new { requestId = Harness.NewId(), deviceId = target.DeviceId, expectedStateVersion = v });
                    foreach (var r in new[] { r1, r2 })
                    {
                        if (r.Status is not (HttpStatusCode.OK or HttpStatusCode.Conflict)) errors.Enqueue(new InvalidOperationException("unexpected " + r.Status));
                        if (r.Status == HttpStatusCode.Conflict && r.Body.Status() is not ("StaleVersion" or "Busy")) errors.Enqueue(new InvalidOperationException("unexpected " + r.Body.Status()));
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }
        })).ToArray();

        await Task.WhenAll([desktop, .. remote]);
        await stop.CancelAsync();
        await sampler;
        Assert.Empty(errors);
        // Server still answers after the storm.
        Assert.Equal(HttpStatusCode.OK, (await phone.GetStateAsync()).Status);
    }

    [Fact]
    public async Task Event_stream_reports_state_changes()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        using var req = phone.Request(HttpMethod.Get, "/api/events");
        using var res = await phone.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await res.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal("event: state", await reader.ReadLineAsync(cts.Token));
        await reader.ReadLineAsync(cts.Token);
        await reader.ReadLineAsync(cts.Token);
        // Change from the "desktop" side; the phone gets notified.
        var r = target.Switcher.Execute(new SelectCameraCommand(Guid.NewGuid().ToString(), CommandSource.Desktop, TestTarget.C));
        Assert.Equal("event: state", await reader.ReadLineAsync(cts.Token));
        Assert.Contains("\"stateVersion\":" + r.StateVersion, await reader.ReadLineAsync(cts.Token), StringComparison.Ordinal);
    }
}

public sealed class RemotePairingAndStorageTests
{
    [Fact]
    public async Task Failed_permission_writes_leave_the_registration_visible_and_retryable()
    {
        using var dir = new TempDir();
        await using var host = await Harness.StartAsync(new TestTarget(dir.Path), dir.Path);
        using var phone = new Phone(host);
        using var response = await phone.PairAsync(host.OpenPairing(TimeSpan.FromMinutes(1)).Code);
        response.EnsureSuccessStatusCode();
        var device = Assert.Single(host.Devices);
        var roles = device.Roles ^ BrowserRoles.Control;
        using (File.Open(Path.Combine(dir.Path, "remote-browsers.bin.tmp"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => host.SetRoles(device.Id, roles));
            Assert.Equal(device.Roles, Assert.Single(host.Devices).Roles);
            Assert.ThrowsAny<IOException>(() => host.Revoke(device.Id));
            Assert.Equal(device.Id, Assert.Single(host.Devices).Id);
        }
        Assert.True(host.SetRoles(device.Id, roles));
        Assert.True(host.Revoke(device.Id));
        Assert.Empty(host.Devices);
    }

    [Fact]
    public async Task Pairing_code_expires_is_single_use_and_dies_after_five_failures()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = new Phone(host);

        // Expired.
        var code = host.OpenPairing(TimeSpan.FromMilliseconds(300));
        await Task.Delay(600);
        using (var res = await phone.PairAsync(code.Code)) Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);

        // Single use.
        code = host.OpenPairing(TimeSpan.FromMinutes(1));
        Assert.Matches("^[0-9]{6}$", code.Code);
        using (var res = await phone.PairAsync(code.Code)) Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var second = new Phone(host);
        using (var res = await second.PairAsync(code.Code)) Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Single(host.Devices);

        // Five wrong guesses kill the code, even the right one afterwards fails.
        code = host.OpenPairing(TimeSpan.FromMinutes(1));
        var wrong = code.Code == "123456" ? "654321" : "123456";
        for (var i = 0; i < 5; i++)
        {
            using var res = await second.PairAsync(i == 0 ? code.Code + "0" : wrong);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }
        using (var res = await second.PairAsync(code.Code)) Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Single(host.Devices);

        // Four failures still allow the right code.
        code = host.OpenPairing(TimeSpan.FromMinutes(1));
        wrong = code.Code == "123456" ? "654321" : "123456";
        for (var i = 0; i < 4; i++) (await second.PairAsync(wrong)).Dispose();
        using (var res = await second.PairAsync(code.Code)) Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(2, host.Devices.Count);

        // The one below 「＋」 is only scanned: too long to guess, and closed without touching a newer one.
        code = host.OpenPairing(TimeSpan.FromMinutes(1), scanOnly: true);
        Assert.Matches("^[A-Za-z0-9_-]{22}$", code.Code);
        Assert.True(host.IsPairingOpen(code));
        using (var scanner = new Phone(host))
        using (var res = await scanner.PairAsync(code.Code)) Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.False(host.IsPairingOpen(code));
        Assert.True(host.Revoke(host.Devices.OrderBy(d => d.RegisteredAt).Last().Id));
        var newer = host.OpenPairing(TimeSpan.FromMinutes(1));
        host.ClosePairing(code);
        Assert.True(host.IsPairingOpen(newer));
        host.ClosePairing(newer);
        Assert.False(host.IsPairingOpen(newer));

        // Pairing also requires the server's own Origin.
        code = host.OpenPairing(TimeSpan.FromMinutes(1));
        using var third = new Phone(host) { Origin = "https://evil.example" };
        using (var res = await third.PairAsync(code.Code)) Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal(2, host.Devices.Count);
    }

    [Fact]
    public async Task Certificate_and_browsers_survive_restart_and_files_hold_no_plaintext_token()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        string fingerprint, cookie, deviceId;
        await using (var host = await Harness.StartAsync(target, dir.Path))
        {
            fingerprint = host.CertificateFingerprint;
            Assert.Matches("^[0-9A-F]{64}$", fingerprint);
            using var phone = await Harness.PairedPhoneAsync(host);
            cookie = phone.Cookie!;
            deviceId = Assert.Single(host.Devices).Id;
        }
        var token = cookie[(cookie.IndexOf('=', StringComparison.Ordinal) + 1)..];
        var tokenHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        foreach (var file in Directory.GetFiles(dir.Path, "remote-*"))
        {
            var bytes = await File.ReadAllBytesAsync(file);
            var latin = Encoding.Latin1.GetString(bytes);
            Assert.DoesNotContain(token, latin, StringComparison.Ordinal);
            Assert.DoesNotContain(tokenHash, latin, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("BEGIN", latin, StringComparison.Ordinal);
            Assert.DoesNotContain("試験端末", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        }

        await using (var host = await Harness.StartAsync(target, dir.Path))
        {
            Assert.Equal(fingerprint, host.CertificateFingerprint);
            Assert.Equal(deviceId, Assert.Single(host.Devices).Id);
            using var phone = new Phone(host) { Cookie = cookie };
            Assert.Equal(HttpStatusCode.OK, (await phone.GetStateAsync()).Status);
            Assert.True(host.Revoke(deviceId));
        }
        await using (var host = await Harness.StartAsync(target, dir.Path))
        {
            Assert.Empty(host.Devices);
            using var phone = new Phone(host) { Cookie = cookie };
            Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetStateAsync()).Status);
        }
    }

    [Fact]
    public async Task Insecure_http_profile_is_refused_off_127_0_0_1()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        // Refused before anything is bound, so no external listener is ever opened.
        foreach (var addr in new[] { IPAddress.Any, IPAddress.IPv6Any, IPAddress.IPv6Loopback, IPAddress.Parse("192.168.0.10") })
        {
            await using var host = new RemoteControlHost(target, new RemoteServerOptions { DataDirectory = dir.Path, BindAddress = addr, AllowInsecureLoopbackHttp = true });
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
            Assert.Null(host.Url);
        }
    }

    [Fact]
    public async Task Insecure_loopback_profile_serves_the_page_and_api()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = new RemoteControlHost(target, new RemoteServerOptions { DataDirectory = dir.Path, AllowInsecureLoopbackHttp = true });
        await host.StartAsync();
        Assert.Equal("http", host.Url!.Scheme);
        Assert.Equal("127.0.0.1", host.Url.Host);
        using var phone = await Harness.PairedPhoneAsync(host);
        Assert.StartsWith(RemoteControlHost.InsecureCookieName + "=", phone.LastSetCookie, StringComparison.Ordinal);
        using var res = await phone.Http.GetAsync("/");
        var html = await res.Content.ReadAsStringAsync();
        Assert.Contains("ブラウザー操作 - LanCamera - v0.1.19", html, StringComparison.Ordinal);
        Assert.Contains("default-src 'none'", res.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Page_assets_have_no_external_resources_or_native_dialogs()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = new Phone(host);
        foreach (var path in new[] { "/", "/app.js", "/delivery.js", "/app.css" })
        {
            using var res = await phone.Http.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var text = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain("http://", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://", text, StringComparison.OrdinalIgnoreCase);
            foreach (var dialog in new[] { "alert(", "confirm(", "prompt(" })
                Assert.DoesNotContain(dialog, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Log_output_contains_no_codes_tokens_or_cookies()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        var log = new ListLogger();
        await using var host = new RemoteControlHost(target, new RemoteServerOptions { DataDirectory = dir.Path, Logger = log });
        await host.StartAsync();
        using var phone = new Phone(host);
        var code = host.OpenPairing(TimeSpan.FromMinutes(1));
        (await phone.PairAsync("999999" == code.Code ? "111111" : "999999")).Dispose();
        (await phone.PairAsync(code.Code)).Dispose();
        await phone.GetStateAsync();
        await phone.PostAsync("/api/select", new { expectedStateVersion = target.Switcher.Snapshot().StateVersion, requestId = Harness.NewId(), deviceId = target.DeviceId, input = TestTarget.B.ToString() });
        var all = string.Join("\n", log.Lines);
        Assert.Contains("select", all, StringComparison.Ordinal);
        Assert.DoesNotContain(code.Code, all, StringComparison.Ordinal);
        var cookie = phone.Cookie!;
        var token = cookie[(cookie.IndexOf('=', StringComparison.Ordinal) + 1)..];
        Assert.DoesNotContain(token, all, StringComparison.Ordinal);
        Assert.DoesNotContain(phone.Csrf!, all, StringComparison.Ordinal);
    }
}

internal sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Lines.Enqueue(formatter(state, exception));
}
