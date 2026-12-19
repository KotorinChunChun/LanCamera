using System.Net;
using LanCamera.Core;

namespace LanCamera.Remote;

/// <summary>
/// Manual check of the phone page (test profile): plain HTTP on 127.0.0.1 with a dummy target
/// (3 inputs, 3 scenes, all ready). The pairing code is written to <c>demo-pairing-code.txt</c> in
/// <paramref name="dataDir"/> instead of being printed.
/// </summary>
public static class RemoteDemo
{
    public static async Task RunAsync(string dataDir, int port, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataDir);
        Directory.CreateDirectory(dataDir);
        var target = DemoTarget.Create(dataDir);
        await using var host = new RemoteControlHost(target, new RemoteServerOptions
        {
            DataDirectory = dataDir,
            BindAddress = IPAddress.Loopback,
            Port = port,
            AllowInsecureLoopbackHttp = true,
        });
        await host.StartAsync(ct).ConfigureAwait(false);
        var codeFile = Path.Combine(dataDir, "demo-pairing-code.txt");
        await File.WriteAllTextAsync(codeFile, host.OpenPairing(TimeSpan.FromMinutes(30)).Code, ct).ConfigureAwait(false);
        Console.WriteLine($"LanCamera remote demo: {host.Url} (pairing code: {codeFile})");
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) target.Switcher.Tick();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            File.Delete(codeFile);
        }
    }

    internal sealed class DemoTarget : IRemoteControlTarget
    {
        private readonly RemoteInputInfo[] _inputs;
        private readonly SceneStore _store;

        private DemoTarget(Switcher switcher, SceneStore store, RemoteInputInfo[] inputs)
        {
            Switcher = switcher;
            _store = store;
            _inputs = inputs;
        }

        public string NodeName => "会議室PC（デモ）";
        public string DeviceId => "demo-node";
        public Switcher Switcher { get; }

        public event Action? Changed
        {
            add { }
            remove { }
        }

        public IReadOnlyList<RemoteInputInfo> Inputs() => _inputs;

        public IReadOnlyList<RemoteSceneInfo> Scenes() => [.. _store.Scenes.Select(s => new RemoteSceneInfo(s.Id, s.Name))];

        public static DemoTarget Create(string dataDir)
        {
            var a = new InputRef("pc-a", "cam1");
            var b = new InputRef("pc-a", "cam2");
            var c = new InputRef("pc-b", "cam1");
            var store = new SceneStore(Path.Combine(dataDir, "demo-scenes.json"));
            store.Upsert(new Scene("s-speaker", "発表者", LayoutKind.Single, Layouts.Build(LayoutKind.Single, [a]), Transition.DefaultFade));
            store.Upsert(new Scene("s-board", "ボード＋全体", LayoutKind.PictureInPicture, Layouts.Build(LayoutKind.PictureInPicture, [b, c]), Transition.DefaultFade));
            store.Upsert(new Scene("s-split", "左右分割", LayoutKind.SplitLeftRight, Layouts.Build(LayoutKind.SplitLeftRight, [a, b]), Transition.Cut));
            var program = store.Find("s-speaker")!;
            var switcher = new Switcher(program, store, _ => true);
            RemoteInputInfo[] inputs =
            [
                new(a.ToString(), "発表者カメラ", "受信中", true),
                new(b.ToString(), "ボード", "受信中", true),
                new(c.ToString(), "会場全体", "受信中", true),
            ];
            return new DemoTarget(switcher, store, inputs);
        }
    }
}
