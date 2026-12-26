using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LanCamera.Runtime.Native;

namespace LanCamera.Cli;

/// <summary>
/// lancam lab — runs logical terminals A/B/C as separate `lancam node --test` processes on loopback,
/// pairs them, drives scenarios and measures the program output via the barcode meter.
/// Nothing leaves the PC: test profiles bind 127.0.0.1, never broadcast, and the broker (if used) is local.
/// </summary>
internal static class Lab
{
    public static async Task<int> RunAsync(string[] a)
    {
        var root = Path.GetFullPath(Opt(a, "--out") ?? Path.Combine(".artifacts", "v0.1.13", "lab", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)));
        var scenario = Opt(a, "--scenario") ?? "all";
        var seconds = int.Parse(Opt(a, "--seconds") ?? "10", CultureInfo.InvariantCulture);
        var res = Opt(a, "--res") ?? "1920:1080:30";
        Directory.CreateDirectory(root);
        var report = new JsonObject { ["started"] = DateTimeOffset.Now.ToString("O"), ["scenario"] = scenario, ["machine"] = Environment.ProcessorCount + " cpus" };
        var self = Environment.ProcessPath!;
        await using var lab = new LabRun(self, root);
        // One run stays within a minute: the soak measures 40 seconds at most, every impairment 4 seconds unless told otherwise.
        if (scenario is "impair" or "soak")
            return await NetworkScenariosAsync(lab, root, res, scenario, Opt(a, "--seconds") is null ? (scenario == "soak" ? 40 : 4) : Math.Clamp(seconds, 1, 40)).ConfigureAwait(false);
        if (scenario == "remote-demo") return await RemoteDemoAsync(lab, root, res, int.Parse(Opt(a, "--minutes") ?? "10", CultureInfo.InvariantCulture), Opt(a, "--remote-port") ?? "5181").ConfigureAwait(false);
        try
        {
            var A = await lab.StartNode("A", "sender", [$"--test-source", $"{res}:A1", "--test-source", $"{res}:A2", "--output", "none"]).ConfigureAwait(false);
            var B = await lab.StartNode("B", "both", ["--test-source", $"{res}:B1", "--output", ChanB]).ConfigureAwait(false);
            var C = await lab.StartNode("C", "receiver", ["--output", ChanC]).ConfigureAwait(false);
            await LabRun.Pair(B, A).ConfigureAwait(false);
            await LabRun.Pair(C, A).ConfigureAwait(false);
            await LabRun.Pair(C, B).ConfigureAwait(false);
            await LabRun.WaitConnected(B, 1).ConfigureAwait(false);
            await LabRun.WaitConnected(C, 2).ConfigureAwait(false);

            var a1 = A.Input("test-1");
            var a2 = A.Input("test-2");
            var b1 = B.Input("test-1");

            // --- S1: B shows A1|A2 side by side; measure first frame, latency, stability.
            using (var inspB = new VirtualCameraInspector(ChanB, 1920, 1080))
            {
                var t0 = Stopwatch.GetTimestamp();
                await B.Cmd(new JsonObject { ["cmd"] = "want", ["inputs"] = new JsonArray(a1, a2) }).ConfigureAwait(false);
                await B.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "SplitLeftRight", ["inputs"] = new JsonArray(a1, a2) }).ConfigureAwait(false);
                var take = await LabRun.TakeWhenReady(B, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                var tTake = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                var first = Measure.WaitForTags(inspB, [A.Tag(1), A.Tag(2)], [Left, Right], TimeSpan.FromSeconds(10));
                var steady = Measure.Run(inspB, [Left, Right], TimeSpan.FromSeconds(seconds));
                report["s1_split_A1_A2_on_B"] = new JsonObject
                {
                    ["takeStatus"] = take,
                    ["wantToTakeMs"] = Math.Round(tTake),
                    ["wantToFirstValidOutputMs"] = first < 0 ? null : Math.Round(tTake + first),
                    ["firstFrameAfterTakeMs"] = first < 0 ? null : Math.Round(first),
                    ["steady"] = steady,
                    ["statusB"] = await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false),
                    ["statusA"] = await A.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false),
                };
            }

            // --- S2: C composes A1 + B1 independently of B; B must not offer A's decoded video.
            using (var inspC = new VirtualCameraInspector(ChanC, 1920, 1080))
            {
                var statusC = await C.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                var offeredByB = statusC?["Peers"]?.AsArray().FirstOrDefault(p => p?["DeviceId"]?.GetValue<string>() == B.DeviceId)?["Inputs"]?.AsArray().Select(i => i?["Key"]?.GetValue<string>()).ToList() ?? [];
                await C.Cmd(new JsonObject { ["cmd"] = "want", ["inputs"] = new JsonArray(a1, b1) }).ConfigureAwait(false);
                await C.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "SplitLeftRight", ["inputs"] = new JsonArray(a1, b1) }).ConfigureAwait(false);
                var take = await LabRun.TakeWhenReady(C, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                var first = Measure.WaitForTags(inspC, [A.Tag(1), B.Tag(1)], [Left, Right], TimeSpan.FromSeconds(10));
                var steady = Measure.Run(inspC, [Left, Right], TimeSpan.FromSeconds(seconds));
                var statusA = await A.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                report["s2_C_composes_A1_B1"] = new JsonObject
                {
                    ["takeStatus"] = take,
                    ["firstFrameAfterTakeMs"] = first < 0 ? null : Math.Round(first),
                    ["inputsOfferedByB"] = new JsonArray([.. offeredByB.Select(k => (JsonNode?)k)]),
                    ["bOffersOnlyOwnSources"] = offeredByB.Count == 1 && offeredByB[0] == "test-1" &&
                        B.Tag(1) != A.Tag(1) && HasTags(steady, A.Tag(1), B.Tag(1)),
                    // A1 is subscribed by B and C: one capture, two separately keyed deliveries.
                    ["publicationsOnA"] = statusA?["Publications"]?.DeepClone(),
                    ["steady"] = steady,
                };
            }

            // --- S3: preview edit never touches program; NotReady keeps program.
            {
                var before = await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                // Program (A1|A2 from S1) is read frame by frame while preview is edited, saved and recalled
                // (review R1: comparing program IDs alone misses a cut with an unchanged ID).
                using var inspS3 = new VirtualCameraInspector(ChanB, 1920, 1080);
                Measure.WaitForTags(inspS3, [A.Tag(1), A.Tag(2)], [Left, Right], TimeSpan.FromSeconds(10));
                var during = Task.Run(() => Measure.Run(inspS3, [Left, Right], TimeSpan.FromSeconds(4)));
                await B.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "Single", ["inputs"] = new JsonArray(b1) }).ConfigureAwait(false);
                await B.Cmd(new JsonObject { ["cmd"] = "adjust", ["input"] = b1, ["brightness"] = 0.2 }).ConfigureAwait(false);
                await B.Cmd(new JsonObject { ["cmd"] = "save", ["sceneId"] = "s3-b1", ["name"] = "S3 B1" }).ConfigureAwait(false);
                await B.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "SplitLeftRight", ["inputs"] = new JsonArray(b1, a1) }).ConfigureAwait(false);
                await B.Cmd(new JsonObject { ["cmd"] = "recall", ["sceneId"] = "s3-b1" }).ConfigureAwait(false);
                var programDuringEdits = await during.ConfigureAwait(false);
                var mid = await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                var bogus = $"{A.DeviceId}/cam-000000000000";
                await B.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "Single", ["inputs"] = new JsonArray(bogus) }).ConfigureAwait(false);
                var notReady = await B.Cmd(new JsonObject { ["cmd"] = "take", ["requestId"] = "nr-1" }).ConfigureAwait(false);
                var after = await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                await B.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "Single", ["inputs"] = new JsonArray(b1) }).ConfigureAwait(false);
                var pv0 = await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                var dup1 = await B.Cmd(new JsonObject { ["cmd"] = "take", ["requestId"] = "dup-1" }).ConfigureAwait(false);
                var dup2 = await B.Cmd(new JsonObject { ["cmd"] = "take", ["requestId"] = "dup-1" }).ConfigureAwait(false);
                report["s3_preview_isolation"] = new JsonObject
                {
                    ["programBefore"] = before?["Program"]?.DeepClone(),
                    ["programAfterPreviewEdit"] = mid?["Program"]?.DeepClone(),
                    ["programOutputDuringEdits"] = programDuringEdits,
                    ["programFramesUntouched"] = Clean(programDuringEdits) && HasTags(programDuringEdits, A.Tag(1), A.Tag(2)),
                    ["notReadyTake"] = notReady,
                    ["programAfterNotReady"] = after?["Program"]?.DeepClone(),
                    ["duplicateTake1"] = dup1,
                    ["duplicateTake2"] = dup2,
                    ["stateVersionBeforeDup"] = pv0?["StateVersion"]?.DeepClone(),
                    ["programAfterDup"] = (await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false))?["Program"]?.DeepClone(),
                };
            }

            // --- S3b: unticking ("使用" off) the inputs on program must not cut program (review R1); they are
            // released only after they leave program.
            {
                await B.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "SplitLeftRight", ["inputs"] = new JsonArray(a1, b1) }).ConfigureAwait(false);
                await LabRun.TakeWhenReady(B, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                using var inspB = new VirtualCameraInspector(ChanB, 1920, 1080);
                Measure.WaitForTags(inspB, [A.Tag(1), B.Tag(1)], [Left, Right], TimeSpan.FromSeconds(10));
                await B.Cmd(new JsonObject { ["cmd"] = "want", ["inputs"] = new JsonArray() }).ConfigureAwait(false);
                var unticked = Measure.Run(inspB, [Left, Right], TimeSpan.FromSeconds(2));
                var whileOnAir = await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                await B.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "Single", ["inputs"] = new JsonArray(b1) }).ConfigureAwait(false);
                await LabRun.TakeWhenReady(B, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                await Task.Delay(500).ConfigureAwait(false);
                var afterLeave = await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                var active = Strings(afterLeave?["ActiveInputs"]);
                report["s3b_untick_on_air"] = new JsonObject
                {
                    ["outputAfterUntick"] = unticked,
                    ["programKept"] = Clean(unticked) && HasTags(unticked, A.Tag(1), B.Tag(1)),
                    ["activeWhileOnAir"] = whileOnAir?["ActiveInputs"]?.DeepClone(),
                    ["activeAfterLeavingProgram"] = afterLeave?["ActiveInputs"]?.DeepClone(),
                    ["releasedAfterLeavingProgram"] = !active.Contains(a1) && active.Contains(b1),
                };
            }

            // --- S4: sender A restarts; B keeps output (placeholder in A's slots) and recovers.
            await B.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "SplitLeftRight", ["inputs"] = new JsonArray(a1, b1) }).ConfigureAwait(false);
            await LabRun.TakeWhenReady(B, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            using (var inspB = new VirtualCameraInspector(ChanB, 1920, 1080))
            {
                Measure.WaitForTags(inspB, [A.Tag(1), B.Tag(1)], [Left, Right], TimeSpan.FromSeconds(10));
                var aPort = A.Control!.Split(':')[1];
                var killAt = Stopwatch.GetTimestamp();
                await A.Kill().ConfigureAwait(false);
                var during = Measure.Run(inspB, [Left, Right], TimeSpan.FromSeconds(3));
                A = await lab.StartNode("A", "sender", [$"--test-source", $"{res}:A1", "--test-source", $"{res}:A2", "--output", "none", "--control-port", aPort]).ConfigureAwait(false);
                var restartMs = Stopwatch.GetElapsedTime(killAt).TotalMilliseconds;
                var recovered = Measure.WaitForTags(inspB, [A.Tag(1), B.Tag(1)], [Left, Right], TimeSpan.FromSeconds(30));
                var steady = Measure.Run(inspB, [Left, Right], TimeSpan.FromSeconds(Math.Min(seconds, 5)));
                report["s4_sender_restart"] = new JsonObject
                {
                    ["outputDuringOutage"] = during,
                    ["senderBackAfterMs"] = Math.Round(restartMs),
                    ["recoveredAfterSenderBackMs"] = recovered < 0 ? null : Math.Round(recovered),
                    ["steadyAfterRecovery"] = steady,
                };
            }

            // --- S5: emergency stop on A ends delivery immediately, B shows placeholder; resume recovers.
            using (var inspB = new VirtualCameraInspector(ChanB, 1920, 1080))
            {
                await A.Cmd(new JsonObject { ["cmd"] = "stop-sending" }).ConfigureAwait(false);
                var stopped = Measure.Run(inspB, [Left, Right], TimeSpan.FromSeconds(3));
                var statusA = await A.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                await A.Cmd(new JsonObject { ["cmd"] = "resume-sending" }).ConfigureAwait(false);
                var back = Measure.WaitForTags(inspB, [A.Tag(1), B.Tag(1)], [Left, Right], TimeSpan.FromSeconds(30));
                report["s5_emergency_stop"] = new JsonObject
                {
                    ["outputWhileStopped"] = stopped,
                    ["publicationsOnAWhileStopped"] = statusA?["Publications"]?.DeepClone(),
                    ["capturingOnAWhileStopped"] = statusA?["Sources"]?.DeepClone(),
                    ["recoveredAfterResumeMs"] = back < 0 ? null : Math.Round(back),
                };
            }
            // --- S6: restart of a receiver. C had [A1, B1] on its output in S2. In the confirm mode the preview comes
            // back and program stays empty; in the instant mode the output itself comes back without any operation.
            {
                await C.Kill().ConfigureAwait(false);
                C = await lab.StartNode("C", "receiver", ["--output", ChanC]).ConfigureAwait(false);
                await Task.Delay(1500).ConfigureAwait(false);
                var confirm = await C.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                await C.Kill().ConfigureAwait(false);
                C = await lab.StartNode("C", "receiver", ["--output", ChanC, "--instant"]).ConfigureAwait(false);
                using var inspC = new VirtualCameraInspector(ChanC, 1920, 1080);
                var restored = Measure.WaitForTags(inspC, [A.Tag(1), B.Tag(1)], [Left, Right], TimeSpan.FromSeconds(15));
                var confirmActive = Strings(confirm?["ActiveInputs"]);
                report["s6_restart"] = new JsonObject
                {
                    ["confirmActiveInputs"] = confirm?["ActiveInputs"]?.DeepClone(),
                    ["confirmProgram"] = confirm?["Program"]?.DeepClone(),
                    ["confirmPreparesOnly"] = confirmActive.Contains(a1) && confirmActive.Contains(b1) && !(confirm?["Program"]?.ToJsonString() ?? "").Contains(a1, StringComparison.Ordinal),
                    ["instantOutputBackAfterMs"] = restored < 0 ? null : Math.Round(restored),
                };

                // --- S7: the instant mode: 使用, scene and fade reach the output with one operation each, without a bad frame.
                async Task<JsonObject> Step(JsonObject command, uint[] tags, Core.RectF[] regions)
                {
                    var answer = await C.Cmd(command).ConfigureAwait(false);
                    var ms = Measure.WaitForTags(inspC, tags, regions, TimeSpan.FromSeconds(10));
                    return new JsonObject { ["answer"] = answer?.DeepClone(), ["onOutputAfterMs"] = ms < 0 ? null : Math.Round(ms) };
                }
                var whole = Core.RectF.Full;
                var saved = await C.Cmd(new JsonObject { ["cmd"] = "save", ["sceneId"] = "s7-split", ["name"] = "S7" }).ConfigureAwait(false);
                var one = await Step(new JsonObject { ["cmd"] = "use", ["input"] = a1, ["on"] = false }, [B.Tag(1)], [whole]).ConfigureAwait(false);
                var scene = await Step(new JsonObject { ["cmd"] = "recall", ["sceneId"] = "s7-split" }, [A.Tag(1), B.Tag(1)], [Left, Right]).ConfigureAwait(false);
                var faded = await Step(new JsonObject { ["cmd"] = "preview", ["layout"] = "Single", ["inputs"] = new JsonArray(a1), ["fadeMs"] = 500 }, [A.Tag(1)], [whole]).ConfigureAwait(false);
                await Task.Delay(700).ConfigureAwait(false);
                var steady = Measure.Run(inspC, [whole], TimeSpan.FromSeconds(2));
                report["s7_instant"] = new JsonObject { ["save"] = saved, ["untick"] = one, ["scene"] = scene, ["fade"] = faded, ["steady"] = steady };
            }

            // "completed" alone only means every step ran (review §4): the verdict also needs the video checks.
            var checks = new JsonObject
            {
                ["s1_firstValidOutput"] = report["s1_split_A1_A2_on_B"]?["wantToFirstValidOutputMs"] is not null,
                ["s1_steadyClean"] = Clean(report["s1_split_A1_A2_on_B"]?["steady"]),
                ["s2_firstFrame"] = report["s2_C_composes_A1_B1"]?["firstFrameAfterTakeMs"] is not null,
                ["s2_steadyClean"] = Clean(report["s2_C_composes_A1_B1"]?["steady"]),
                ["s2_bOffersOnlyOwnSources"] = report["s2_C_composes_A1_B1"]?["bOffersOnlyOwnSources"]?.GetValue<bool>() == true,
                ["s3_programUnchangedByPreview"] = JsonNode.DeepEquals(report["s3_preview_isolation"]?["programBefore"], report["s3_preview_isolation"]?["programAfterPreviewEdit"])
                    && JsonNode.DeepEquals(report["s3_preview_isolation"]?["programBefore"], report["s3_preview_isolation"]?["programAfterNotReady"]),
                ["s3_programFramesUntouched"] = report["s3_preview_isolation"]?["programFramesUntouched"]?.GetValue<bool>() == true,
                ["s3b_programKept"] = report["s3b_untick_on_air"]?["programKept"]?.GetValue<bool>() == true,
                ["s3b_released"] = report["s3b_untick_on_air"]?["releasedAfterLeavingProgram"]?.GetValue<bool>() == true,
                ["s4_recovered"] = report["s4_sender_restart"]?["recoveredAfterSenderBackMs"] is not null,
                ["s4_steadyClean"] = Clean(report["s4_sender_restart"]?["steadyAfterRecovery"]),
                ["s5_recovered"] = report["s5_emergency_stop"]?["recoveredAfterResumeMs"] is not null,
                ["s6_confirmPreparesOnly"] = report["s6_restart"]?["confirmPreparesOnly"]?.GetValue<bool>() == true,
                ["s6_instantRestoresOutput"] = report["s6_restart"]?["instantOutputBackAfterMs"] is not null,
                ["s7_untick"] = report["s7_instant"]?["untick"]?["onOutputAfterMs"] is not null,
                ["s7_scene"] = report["s7_instant"]?["scene"]?["onOutputAfterMs"] is not null,
                ["s7_fade"] = report["s7_instant"]?["fade"]?["onOutputAfterMs"] is not null,
                ["s7_steadyClean"] = Clean(report["s7_instant"]?["steady"]),
            };
            report["checks"] = checks;
            report["result"] = checks.All(c => c.Value?.GetValue<bool>() == true) ? "completed" : "failed";
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException or JsonException or NativeMediaException)
        {
            report["result"] = "error";
            report["error"] = ex.GetType().Name + ": " + ex.Message;
        }
        report["finished"] = DateTimeOffset.Now.ToString("O");
        var path = Path.Combine(root, "lab-report.json");
        await File.WriteAllTextAsync(path, report.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })).ConfigureAwait(false);
        Console.WriteLine(path);
        return report["result"]?.GetValue<string>() == "completed" ? 0 : 3;
    }

    /// <summary>
    /// Runs A (sender) and B (receiver with the phone page on http://127.0.0.1:port, test profile only) for a
    /// manual/browser check. The pairing code goes to a file in the lab folder, never to stdout or logs.
    /// </summary>
    private static async Task<int> RemoteDemoAsync(LabRun lab, string root, string res, int minutes, string port)
    {
        var A = await lab.StartNode("A", "sender", ["--test-source", $"{res}:A1", "--test-source", $"{res}:A2", "--output", "none"]).ConfigureAwait(false);
        var B = await lab.StartNode("B", "both", ["--test-source", $"{res}:B1", "--output", ChanB, "--remote", "--remote-http", "--remote-port", port]).ConfigureAwait(false);
        await LabRun.Pair(B, A).ConfigureAwait(false);
        await LabRun.WaitConnected(B, 1).ConfigureAwait(false);
        await B.Cmd(new JsonObject { ["cmd"] = "want", ["inputs"] = new JsonArray(A.Input("test-1"), A.Input("test-2"), B.Input("test-1")) }).ConfigureAwait(false);
        await B.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "SplitLeftRight", ["inputs"] = new JsonArray(A.Input("test-1"), A.Input("test-2")), ["name"] = "A1＋A2" }).ConfigureAwait(false);
        await B.Cmd(new JsonObject { ["cmd"] = "save", ["sceneId"] = "s-a1a2", ["name"] = "A1＋A2" }).ConfigureAwait(false);
        await B.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "PictureInPicture", ["inputs"] = new JsonArray(B.Input("test-1"), A.Input("test-1")), ["name"] = "B1＋小窓A1" }).ConfigureAwait(false);
        await B.Cmd(new JsonObject { ["cmd"] = "save", ["sceneId"] = "s-b1pip", ["name"] = "B1＋小窓A1" }).ConfigureAwait(false);
        await LabRun.TakeWhenReady(B, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        var pair = await B.Cmd(new JsonObject { ["cmd"] = "remote-pair", ["seconds"] = minutes * 60 }).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(root, "remote-pairing-code.txt"), pair?["code"]?.GetValue<string>()).ConfigureAwait(false);
        Console.WriteLine($"remote page: {pair?["url"]}  (pairing code in {Path.Combine(root, "remote-pairing-code.txt")})");
        var stop = Path.Combine(root, "stop");
        var until = DateTime.UtcNow.AddMinutes(minutes);
        while (DateTime.UtcNow < until && !File.Exists(stop)) await Task.Delay(500).ConfigureAwait(false);
        var status = await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(root, "remote-demo-status.json"), status?.ToJsonString()).ConfigureAwait(false);
        File.Delete(Path.Combine(root, "remote-pairing-code.txt"));
        return 0;
    }

    /// <summary>
    /// A (2 sources) → B (A1|A2 split) and A1 + B1 → C. "impair": loss/jitter/bottleneck/blackout applied to A's
    /// outgoing media, measured on B. "soak": measurements for --seconds (40 at most) with process resource usage.
    /// </summary>
    private static async Task<int> NetworkScenariosAsync(LabRun lab, string root, string res, string scenario, int seconds)
    {
        var A = await lab.StartNode("A", "sender", ["--test-source", $"{res}:A1", "--test-source", $"{res}:A2", "--output", "none"]).ConfigureAwait(false);
        var B = await lab.StartNode("B", "both", ["--test-source", $"{res}:B1", "--output", ChanB]).ConfigureAwait(false);
        var C = await lab.StartNode("C", "receiver", ["--output", ChanC]).ConfigureAwait(false);
        await LabRun.Pair(B, A).ConfigureAwait(false);
        await LabRun.Pair(C, A).ConfigureAwait(false);
        await LabRun.Pair(C, B).ConfigureAwait(false);
        await LabRun.WaitConnected(B, 1).ConfigureAwait(false);
        await LabRun.WaitConnected(C, 2).ConfigureAwait(false);
        await B.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "SplitLeftRight", ["inputs"] = new JsonArray(A.Input("test-1"), A.Input("test-2")) }).ConfigureAwait(false);
        await LabRun.TakeWhenReady(B, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        await C.Cmd(new JsonObject { ["cmd"] = "preview", ["layout"] = "SplitLeftRight", ["inputs"] = new JsonArray(A.Input("test-1"), B.Input("test-1")) }).ConfigureAwait(false);
        await LabRun.TakeWhenReady(C, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        using var inspB = new VirtualCameraInspector(ChanB, 1920, 1080);
        using var inspC = new VirtualCameraInspector(ChanC, 1920, 1080);
        if (Measure.WaitForTags(inspB, [A.Tag(1), A.Tag(2)], [Left, Right], TimeSpan.FromSeconds(10)) < 0 ||
            Measure.WaitForTags(inspC, [A.Tag(1), B.Tag(1)], [Left, Right], TimeSpan.FromSeconds(10)) < 0)
            throw new TimeoutException("試験用出力の送信元を確認できません");
        var report = new JsonObject { ["scenario"] = scenario, ["started"] = DateTimeOffset.Now.ToString("O") };
        if (scenario == "impair")
        {
            var cases = new (string Name, JsonObject Imp)[]
            {
                ("baseline", new JsonObject { ["off"] = true }),
                ("loss5_jitter10_a", new JsonObject { ["loss"] = 0.05, ["jitterMs"] = 10.0 }),
                ("loss1", new JsonObject { ["loss"] = 0.01 }),
                ("loss5_jitter10", new JsonObject { ["loss"] = 0.05, ["jitterMs"] = 10.0 }),
                ("loss10_jitter20", new JsonObject { ["loss"] = 0.10, ["jitterMs"] = 20.0, ["delayMs"] = 5.0 }),
                ("bottleneck6000", new JsonObject { ["kbps"] = 6000 }),
                ("bottleneck3000", new JsonObject { ["kbps"] = 3000 }),
            };
            var only = Environment.GetEnvironmentVariable("LCM_LAB_CASES")?.Split(',');
            foreach (var (name, imp) in cases)
            {
                if (only is not null && !only.Contains(name)) continue;
                imp["cmd"] = "impair";
                await A.Cmd(imp).ConfigureAwait(false);
                // Keep the historical steady window comparable, but also account
                // for every frame during the first two seconds of adaptation.
                var onset = Measure.Run(inspB, [Left, Right], TimeSpan.FromSeconds(2));
                var before = await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                var m = Measure.Run(inspB, [Left, Right], TimeSpan.FromSeconds(seconds));
                var after = await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                var statusA = await A.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
                report[name] = new JsonObject { ["onset"] = onset, ["output"] = m, ["remoteBefore"] = before?["Remote"]?.DeepClone(), ["remoteAfter"] = after?["Remote"]?.DeepClone(), ["publicationsA"] = statusA?["Publications"]?.DeepClone() };
            }
            // 2 s blackout, then recovery time to valid tags in both regions.
            await A.Cmd(new JsonObject { ["cmd"] = "impair", ["blackout"] = true }).ConfigureAwait(false);
            await Task.Delay(2000).ConfigureAwait(false);
            await A.Cmd(new JsonObject { ["cmd"] = "impair", ["off"] = true }).ConfigureAwait(false);
            var rec = Measure.WaitForFresh(inspB, [Left, Right], TimeSpan.FromSeconds(15));
            report["blackout2s_recoveryMs"] = rec < 0 ? null : Math.Round(rec);
            await A.Cmd(new JsonObject { ["cmd"] = "impair", ["off"] = true }).ConfigureAwait(false);
        }
        else
        {
            var log = Path.Combine(root, "soak.jsonl");
            var duration = TimeSpan.FromSeconds(seconds);
            var elapsed = Stopwatch.StartNew();
            var samples = 0;
            var cpu = new Runtime.SystemCpu();
            var continuityB = new Measure.Continuity();
            var continuityC = new Measure.Continuity();
            long wrongSourceWindows = 0;
            long unobserved = 0;
            while (elapsed.Elapsed < duration && !File.Exists(Path.Combine(root, "stop")))
            {
                // Carry the publication counter across samples, including log and resource collection time.
                var row = new JsonObject { ["t"] = DateTimeOffset.Now.ToString("O") };
                var mB = Task.Run(() => Measure.Run(inspB, [Left, Right], TimeSpan.FromSeconds(10), continuityB));
                var mC = Task.Run(() => Measure.Run(inspC, [Left, Right], TimeSpan.FromSeconds(10), continuityC));
                var pair = await Task.WhenAll(mB, mC).ConfigureAwait(false);
                row["B"] = pair[0];
                row["C"] = pair[1];
                var expected = HasTags(pair[0], A.Tag(1), A.Tag(2)) && HasTags(pair[1], A.Tag(1), B.Tag(1));
                row["expectedSources"] = expected;
                if (!expected) wrongSourceWindows++;
                unobserved += pair.Sum(m => m["unobservedOutputs"]!.GetValue<long>());
                foreach (var n in new[] { A, B, C }) row["proc" + n.Name] = await n.Cmd(new JsonObject { ["cmd"] = "process" }).ConfigureAwait(false);
                row["cpuTotalPercent"] = cpu.Sample();
                await File.AppendAllTextAsync(log, row.ToJsonString() + Environment.NewLine).ConfigureAwait(false);
                samples++;
            }
            report["samples"] = samples;
            report["unobservedOutputs"] = unobserved;
            report["unexpectedSourceWindows"] = wrongSourceWindows;
            report["durationReached"] = elapsed.Elapsed >= duration;
            report["elapsedSeconds"] = elapsed.Elapsed.TotalSeconds;
            report["statusB"] = await B.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
        }
        report["finished"] = DateTimeOffset.Now.ToString("O");
        await File.WriteAllTextAsync(Path.Combine(root, $"{scenario}-report.json"), report.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })).ConfigureAwait(false);
        Console.WriteLine(Path.Combine(root, $"{scenario}-report.json"));
        return 0;
    }

    /// <summary>No placeholder and no invalid region frame in a measurement.</summary>
    private static bool Clean(JsonNode? m) =>
        m is not null && Num(m["placeholderFrames"]) == 0 && Num(m["outputFrames"]) > 0 &&
        (m["regions"]?.AsArray().All(r => Num(r?["invalidOrPlaceholder"]) == 0) ?? false);

    private static double Num(JsonNode? n) =>
        n is null ? -1 : double.Parse(n.ToJsonString(), CultureInfo.InvariantCulture);

    /// <summary>Region i shows only tag i (the expected source in the expected place).</summary>
    private static bool HasTags(JsonNode? m, params uint[] tags)
    {
        var regions = m?["regions"]?.AsArray();
        if (regions is null || regions.Count < tags.Length) return false;
        for (var i = 0; i < tags.Length; i++)
        {
            var seen = regions[i]?["tags"]?.AsObject();
            if (seen is null || seen.Count != 1 || !seen.ContainsKey(tags[i].ToString("X4", CultureInfo.InvariantCulture))) return false;
        }
        return true;
    }

    private static List<string> Strings(JsonNode? n) => n?.AsArray().Select(x => x?.GetValue<string>() ?? "").ToList() ?? [];

    // Output channels are unique per lab run: two labs in the same logon session (parallel work) must never
    // share an inspection channel, or one would measure the other's video.
    private static readonly string RunId = Guid.NewGuid().ToString("N")[..8];
    private static readonly string ChanB = $"LanCamera.Lab.{RunId}.B";
    private static readonly string ChanC = $"LanCamera.Lab.{RunId}.C";

    private static readonly Core.RectF Left = new(0f, 0.25f, 0.5f, 0.5f);
    private static readonly Core.RectF Right = new(0.5f, 0.25f, 0.5f, 0.5f);

    private static string? Opt(string[] a, string name) => Array.IndexOf(a, name) is var i and >= 0 && i + 1 < a.Length ? a[i + 1] : null;
}

internal sealed class LabRun(string exe, string root) : IAsyncDisposable
{
    private readonly List<LabNode> _nodes = [];

    public async Task<LabNode> StartNode(string name, string role, string[] extra)
    {
        var dir = Path.Combine(root, name);
        var args = new List<string> { "node", "--data", dir, "--name", name, "--role", role, "--test", "--no-cameras" };
        args.AddRange(extra);
        var log = Path.Combine(root, name + ".events.log");
        for (var k = 2; File.Exists(log); k++) log = Path.Combine(root, $"{name}.{k}.events.log");
        var n = new LabNode(name, exe, args, log);
        await n.StartAsync().ConfigureAwait(false);
        _nodes.RemoveAll(x => x.Name == name);
        _nodes.Add(n);
        return n;
    }

    public static async Task Pair(LabNode initiator, LabNode responder)
    {
        var open = await responder.Cmd(new JsonObject { ["cmd"] = "pair-open", ["seconds"] = 60 }).ConfigureAwait(false);
        var pin = open!["pin"]!.GetValue<string>();
        var host = responder.Control!.Split(':')[0];
        var port = int.Parse(responder.Control!.Split(':')[1], CultureInfo.InvariantCulture);
        var peer = await initiator.Cmd(new JsonObject { ["cmd"] = "pair", ["host"] = host, ["port"] = port, ["pin"] = pin }).ConfigureAwait(false);
        await initiator.Cmd(new JsonObject { ["cmd"] = "receive", ["deviceId"] = peer!["DeviceId"]!.GetValue<string>() }).ConfigureAwait(false);
        var other = await initiator.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
        await responder.Cmd(new JsonObject { ["cmd"] = "receive", ["deviceId"] = other!["DeviceId"]!.GetValue<string>() }).ConfigureAwait(false);
    }

    public static async Task WaitUntil(Func<Task<bool>> cond, TimeSpan timeout, string what)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (await cond().ConfigureAwait(false)) return;
            await Task.Delay(100).ConfigureAwait(false);
        }
        throw new TimeoutException(what);
    }

    public static Task WaitConnected(LabNode n, int count) => WaitUntil(async () =>
    {
        var s = await n.Cmd(new JsonObject { ["cmd"] = "status" }).ConfigureAwait(false);
        return s?["Peers"]?.AsArray().Count(p => p?["Connected"]?.GetValue<bool>() == true) >= count;
    }, TimeSpan.FromSeconds(20), $"{n.Name} connected to {count} peers");

    /// <summary>Retries Take while inputs are not ready (first frame not decoded yet).</summary>
    public static async Task<JsonNode?> TakeWhenReady(LabNode n, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        JsonNode? r = null;
        while (sw.Elapsed < timeout)
        {
            r = await n.Cmd(new JsonObject { ["cmd"] = "cut" }).ConfigureAwait(false);
            if (r?["status"]?.GetValue<string>() == "Done") return r;
            await Task.Delay(20).ConfigureAwait(false);
        }
        return r;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var n in _nodes) await n.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class LabNode(string name, string exe, List<string> args, string logPath) : IAsyncDisposable
{
    private Process? _p;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly TaskCompletionSource<JsonNode> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StreamWriter? _log;
    private int _next;

    public string Name { get; } = name;
    public string DeviceId { get; private set; } = "";
    public string? Control { get; private set; }

    public string Input(string key) => $"{DeviceId}/{key}";
    public uint Tag(int index) => (uint)((Convert.ToUInt16(DeviceId[..4], 16) & 0xFF00) | index);

    public async Task StartAsync()
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var x in args) psi.ArgumentList.Add(x);
        _log = new StreamWriter(logPath, append: true, Encoding.UTF8) { AutoFlush = true };
        _p = Process.Start(psi) ?? throw new InvalidOperationException("node start failed");
        _p.OutputDataReceived += (_, e) => OnLine(e.Data);
        _p.ErrorDataReceived += (_, e) => { if (e.Data is not null) _log.WriteLine("stderr " + e.Data); };
        _p.BeginOutputReadLine();
        _p.BeginErrorReadLine();
        var done = await Task.WhenAny(_started.Task, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
        if (done != _started.Task) throw new TimeoutException($"{Name} did not start");
        var s = _started.Task.Result;
        DeviceId = s[nameof(DeviceId)]!.GetValue<string>();
        Control = s[nameof(Control)]?.GetValue<string>();
    }

    private void OnLine(string? line)
    {
        if (line is null) return;
        JsonNode? n;
        try { n = JsonNode.Parse(line); }
        catch (JsonException) { _log?.WriteLine("raw " + line); return; }
        var evt = n?["event"]?.GetValue<string>();
        // pair-open (PIN) and remote-pair (phone code) results carry secrets: never write them to the lab log.
        var secret = line.Contains("\"pin\"", StringComparison.OrdinalIgnoreCase) || line.Contains("\"code\"", StringComparison.OrdinalIgnoreCase);
        _log?.WriteLine(secret ? "{\"event\":\"result\",\"redacted\":true}" : line);
        if (evt == "started") _started.TrySetResult(n!);
        else if (evt == "result" && n?["Id"]?.GetValue<string>() is { } id && _pending.TryRemove(id, out var tcs)) tcs.TrySetResult(n["Result"]?.DeepClone());
        else if (evt == "error")
        {
            foreach (var k in _pending.Keys) if (_pending.TryRemove(k, out var t)) t.TrySetException(new InvalidOperationException($"{Name}: {n?["Message"]}"));
        }
    }

    public async Task<JsonNode?> Cmd(JsonObject cmd)
    {
        var id = Interlocked.Increment(ref _next).ToString(CultureInfo.InvariantCulture);
        cmd["id"] = id;
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        await _p!.StandardInput.WriteLineAsync(cmd.ToJsonString()).ConfigureAwait(false);
        await _p.StandardInput.FlushAsync().ConfigureAwait(false);
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
        if (done != tcs.Task) throw new TimeoutException($"{Name}: {cmd["cmd"]} timed out");
        return await tcs.Task.ConfigureAwait(false);
    }

    public Task Kill()
    {
        try { _p?.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        return _p?.WaitForExitAsync() ?? Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_p is { HasExited: false })
        {
            try
            {
                await _p.StandardInput.WriteLineAsync("{\"cmd\":\"quit\"}").ConfigureAwait(false);
                await _p.StandardInput.FlushAsync().ConfigureAwait(false);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
            {
                await Kill().ConfigureAwait(false);
            }
        }
        _p?.Dispose();
        _log?.Dispose();
    }
}

internal static class Measure
{
    /// <summary>Waits until every region shows its expected source tag; returns elapsed ms or -1.</summary>
    public static double WaitForTags(VirtualCameraInspector insp, uint[] tags, Core.RectF[] regions, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            using var f = insp.Read(500, out _);
            if (f is null) { Thread.Sleep(2); continue; }
            var ok = true;
            for (var i = 0; i < regions.Length && ok; i++)
            {
                var m = f.ReadMeter(regions[i]);
                ok = m.Valid && m.SourceTag == tags[i];
            }
            if (ok) return sw.Elapsed.TotalMilliseconds;
        }
        return -1;
    }

    /// <summary>Waits until every region shows a valid, newly captured frame (latency under 500 ms).</summary>
    public static double WaitForFresh(VirtualCameraInspector insp, Core.RectF[] regions, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            using var f = insp.Read(500, out _);
            if (f is null) { Thread.Sleep(2); continue; }
            var now = MediaLibrary.Now100ns();
            if (regions.All(r => f.ReadMeter(r) is { Valid: true } m && (now - m.Capture100ns) < 5_000_000)) return sw.Elapsed.TotalMilliseconds;
        }
        return -1;
    }

    internal sealed class Continuity
    {
        public long LastOutput { get; set; }
        public long LastTime { get; set; }
    }

    public static JsonObject Run(VirtualCameraInspector insp, Core.RectF[] regions, TimeSpan duration, Continuity? history = null)
    {
        var sw = Stopwatch.StartNew();
        long frames = 0, placeholder = 0, maxGapMs = 0;
        history ??= new Continuity();
        var lastFrame = history.LastTime == 0 ? Stopwatch.GetTimestamp() : history.LastTime;
        long unobserved = 0;
        var stats = regions.Select(_ => new RegionAcc()).ToArray();
        while (sw.Elapsed < duration)
        {
            using var f = insp.Read(500, out _);
            if (f is null) { Thread.Sleep(1); continue; }
            var now = Stopwatch.GetTimestamp();
            maxGapMs = Math.Max(maxGapMs, (long)Stopwatch.GetElapsedTime(lastFrame, now).TotalMilliseconds);
            lastFrame = now;
            history.LastTime = now;
            var output = insp.OutputSequence;
            if (history.LastOutput > 0) unobserved += Math.Max(0, output - history.LastOutput - 1);
            history.LastOutput = output;
            frames++;
            if (f.IsPlaceholder) placeholder++;
            var t = MediaLibrary.Now100ns();
            for (var i = 0; i < regions.Length; i++) stats[i].Add(f.ReadMeter(regions[i]), t);
        }
        var o = new JsonObject
        {
            ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 2),
            ["outputFrames"] = frames,
            ["unobservedOutputs"] = unobserved,
            ["outputFps"] = Math.Round(frames / sw.Elapsed.TotalSeconds, 2),
            ["placeholderFrames"] = placeholder,
            ["maxOutputGapMs"] = Math.Max(maxGapMs, (long)Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds),
        };
        var arr = new JsonArray();
        foreach (var s in stats) arr.Add(s.ToJson());
        o["regions"] = arr;
        return o;
    }

    private sealed class RegionAcc
    {
        private readonly List<double> _lat = [];
        private readonly Dictionary<uint, long> _tags = [];
        private long _valid, _invalid, _repeats, _skipped, _last = -1, _newFrames;
        private long _over200, _run, _maxRun;

        public void Add(MeterReading m, long now)
        {
            if (!m.Valid) { _invalid++; return; }
            _valid++;
            _tags[m.SourceTag] = _tags.GetValueOrDefault(m.SourceTag) + 1;
            if (now - m.Capture100ns > 2_000_000) _over200++;
            if (m.Sequence == _last) { _repeats++; _maxRun = Math.Max(_maxRun, ++_run); return; }
            _run = 0;
            if (_last >= 0 && m.Sequence > _last + 1) _skipped += m.Sequence - _last - 1;
            _last = m.Sequence;
            _newFrames++;
            _lat.Add((now - m.Capture100ns) / 10_000.0);
        }

        public JsonObject ToJson()
        {
            var s = _lat.Order().ToArray();
            double? P(double q) => s.Length == 0 ? null : Math.Round(s[Math.Min(s.Length - 1, (int)(s.Length * q))], 1);
            var tags = new JsonObject();
            foreach (var kv in _tags) tags[kv.Key.ToString("X4", CultureInfo.InvariantCulture)] = kv.Value;
            return new JsonObject
            {
                ["valid"] = _valid,
                ["invalidOrPlaceholder"] = _invalid,
                ["newSourceFrames"] = _newFrames,
                ["repeats"] = _repeats,
                ["maxConsecutiveRepeats"] = _maxRun,
                ["framesOlderThan200ms"] = _over200,
                ["skippedSourceFrames"] = _skipped,
                ["tags"] = tags,
                ["latencyMsP50"] = P(0.5),
                ["latencyMsP95"] = P(0.95),
                ["latencyMsP99"] = P(0.99),
                ["latencyMsMax"] = s.Length == 0 ? null : Math.Round(s[^1], 1),
            };
        }
    }
}
