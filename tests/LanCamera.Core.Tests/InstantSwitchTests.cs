using System.Text;
using LanCamera.Core;

namespace LanCamera.Core.Tests;

public class InstantSwitchTests
{
    private static readonly InputRef A = new("A", "cam-1");
    private static readonly InputRef B = new("B", "cam-1");
    private static readonly InputRef C = new("C", "cam-1");
    private static readonly InputRef D = new("D", "cam-1");
    private static readonly InputRef E = new("E", "cam-1");
    private static int _id;

    private sealed class Rig
    {
        public readonly HashSet<InputRef> Ready = [A, B, C, D, E];
        public readonly ManualTime Time = new();
        public readonly SceneStore Store = new(Path.Combine(Path.GetTempPath(), "lcm-instant-" + Guid.NewGuid().ToString("N"), "scenes.json"));
        public readonly Switcher Sw;

        public Rig(bool instant = true)
        {
            Sw = new Switcher(Switcher.EmptyScene with { Transition = Transition.DefaultFade }, Store, Ready.Contains, Time) { Instant = instant };
        }

        public CommandResult Do(Func<string, SwitcherCommand> make) => Sw.Execute(make("r" + Interlocked.Increment(ref _id)));
        public CommandResult Use(InputRef i, bool on = true, bool auto = false) => Do(r => new UseInputCommand(r, CommandSource.Desktop, i, on, auto));

        /// <summary>Runs the render clock like the compositor does.</summary>
        public SwitcherSnapshot Run(double ms)
        {
            for (double t = 0; t < ms; t += 33)
            {
                Time.Advance(TimeSpan.FromMilliseconds(33));
                Sw.Tick();
            }
            return Sw.Snapshot();
        }

        public InputRef[] Program => [.. Sw.Snapshot().Program.Inputs];
    }

    [Theory]
    [InlineData(16 / 9.0, 0, 0, 1, 1)]        // same shape: fills
    [InlineData(4 / 3.0, 0.125, 0, 0.75, 1)]  // 4:3 camera: bars left and right
    [InlineData(9 / 16.0, 0.3418, 0, 0.3164, 1)] // phone held upright
    [InlineData(32 / 9.0, 0, 0.25, 1, 0.5)]
    public void Pictures_keep_their_shape_inside_a_cell(double shape, double x, double y, double w, double h)
    {
        var r = RectF.Full.FitPicture(shape, 16 / 9.0);
        Assert.Equal(x, r.X, 3);
        Assert.Equal(y, r.Y, 3);
        Assert.Equal(w, r.W, 3);
        Assert.Equal(h, r.H, 3);
    }

    [Fact]
    public void Used_cameras_reach_program_without_a_take_in_order_and_layout_follows_the_count()
    {
        var rig = new Rig();
        (InputRef Input, LayoutKind Kind)[] steps = [(C, LayoutKind.Single), (A, LayoutKind.SplitLeftRight), (B, LayoutKind.Grid2x2), (D, LayoutKind.Grid2x2)];
        foreach (var (input, kind) in steps)
        {
            Assert.True(rig.Use(input).Ok);
            Assert.Equal(kind, rig.Run(700).Program.Layout);
        }
        Assert.Equal([C, A, B, D], rig.Program);
        rig.Use(A, on: false);
        rig.Run(700);
        Assert.Equal([C, B, D], rig.Program);
        foreach (var i in new[] { B, C, D }) rig.Use(i, on: false);
        rig.Run(1500); // one fade may already be running
        Assert.Empty(rig.Program);
    }

    [Fact]
    public void A_camera_away_for_long_gives_its_room_and_comes_back_into_its_place()
    {
        var rig = new Rig();
        foreach (var i in new[] { A, B, C }) rig.Use(i);
        rig.Run(1500);
        rig.Ready.Remove(B);
        Assert.Equal([A, B, C], rig.Run(9000).Shown.Inputs); // a short break changes nothing
        var without = rig.Run(1500);
        Assert.Equal([A, C], without.Shown.Inputs);
        Assert.Equal(LayoutKind.SplitLeftRight, without.Shown.Layout);
        Assert.Equal([A, B, C], without.Program.Inputs); // still chosen: numbers stay, its video is still asked for
        Assert.Equal([A, B, C], without.Preview.Inputs);
        rig.Ready.Remove(A);
        Assert.Equal(RectF.Full, rig.Run(11000).Shown.Layers.Single().Dest);
        rig.Ready.Remove(C);
        Assert.Equal([A, B, C], rig.Run(11000).Shown.Inputs); // nothing to give the room to
        rig.Ready.Add(B);
        Assert.Equal([B], rig.Run(50).Shown.Inputs);
        rig.Ready.UnionWith([A, C]);
        var back = rig.Run(50);
        Assert.Equal([A, B, C], back.Shown.Inputs);
        Assert.Same(back.Program, back.Shown);
    }

    [Fact]
    public void Cancel_restores_program_only_in_studio_and_rejects_stale_requests()
    {
        var rig = new Rig(false);
        rig.Use(A);
        rig.Do(r => new TakeCommand(r, CommandSource.Remote, Transition.Cut));
        var original = rig.Sw.Snapshot();
        rig.Use(B);
        Assert.Equal(CommandStatus.StaleVersion, rig.Do(r => new CancelPreviewCommand(r, CommandSource.Remote)
            { ExpectedStateVersion = original.StateVersion }).Status);
        Assert.True(rig.Do(r => new CancelPreviewCommand(r, CommandSource.Remote)).Ok);
        Assert.Equal(original.Program, rig.Sw.Snapshot().Preview);
        Assert.Equal(original.ProgramVersion, rig.Sw.Snapshot().ProgramVersion);
        rig.Sw.Instant = true;
        Assert.False(rig.Do(r => new CancelPreviewCommand(r, CommandSource.Remote)).Ok);
    }

    [Fact]
    public void Flapping_input_must_stabilize_but_a_normal_return_is_immediate()
    {
        var rig = new Rig();
        rig.Use(A);
        rig.Use(B);
        rig.Run(1000);
        rig.Ready.Remove(B);
        Assert.Equal([A], rig.Run(11000).Shown.Inputs);
        rig.Ready.Add(B);
        Assert.Equal([A, B], rig.Run(50).Shown.Inputs);
        rig.Ready.Remove(B);
        Assert.Equal([A], rig.Run(50).Shown.Inputs);
        for (var n = 0; n < 3; n++)
        {
            rig.Ready.Add(B);
            var snap = rig.Run(1100);
            Assert.Equal([A], snap.Shown.Inputs);
            Assert.Equal([B], snap.Recovering);
            Assert.Equal([A, B], snap.Program.Inputs);
            rig.Ready.Remove(B);
            Assert.Empty(rig.Run(300).Recovering);
        }
        rig.Ready.Add(B);
        Assert.Equal([A, B], rig.Run(1600).Shown.Inputs);
        Assert.Empty(rig.Run(6500).Recovering);
        rig.Ready.Remove(B);
        Assert.Equal([A, B], rig.Run(500).Shown.Inputs);
    }

    [Fact]
    public void Flapping_cannot_blank_the_only_input_or_revive_a_removed_one()
    {
        var rig = new Rig();
        rig.Use(A);
        rig.Run(1200);
        for (var n = 0; n < 2; n++)
        {
            rig.Ready.Remove(A);
            rig.Run(2000);
            rig.Ready.Add(A);
            Assert.Equal([A], rig.Run(100).Shown.Inputs);
        }
        rig.Use(A, false);
        Assert.Empty(rig.Run(2200).Program.Inputs);
        Assert.Empty(rig.Sw.Snapshot().Recovering);
    }

    [Fact]
    public void Leaving_out_a_camera_keeps_the_crop_of_the_others_and_a_chosen_layout()
    {
        var rig = new Rig();
        rig.Do(r => new SetLayoutCommand(r, CommandSource.Desktop, LayoutKind.MainPlusSub));
        foreach (var i in new[] { A, B, C }) rig.Use(i);
        rig.Do(r => new AdjustInputCommand(r, CommandSource.Desktop, C, new RectF(0, 0, 0.5f, 0.5f), null));
        rig.Run(1500);
        rig.Ready.Remove(A);
        var s = rig.Run(11000).Shown;
        Assert.Equal(LayoutKind.MainPlusSub, s.Layout);
        Assert.Equal([B, C], s.Inputs);
        Assert.Equal(0.75f, s.Layers[0].Dest.W);
        Assert.Equal(0.5f, s.Layers[1].Source.W);
    }

    [Fact]
    public void Arrivals_only_fill_free_places_and_a_manual_fifth_replaces_the_oldest()
    {
        var rig = new Rig();
        foreach (var i in new[] { A, B, C, D }) Assert.True(rig.Use(i, auto: true).Ok);
        Assert.Equal(CommandStatus.Invalid, rig.Use(E, auto: true).Status);
        Assert.Equal([A, B, C, D], rig.Sw.Snapshot().Preview.Inputs);
        Assert.True(rig.Use(E).Ok);
        Assert.Equal([B, C, D, E], rig.Sw.Snapshot().Preview.Inputs);
        // A layout the user chose is not widened by an arrival.
        rig.Do(r => new SetLayoutCommand(r, CommandSource.Desktop, LayoutKind.Single));
        Assert.Equal(CommandStatus.Invalid, rig.Use(A, auto: true).Status);
    }

    [Fact]
    public void Narrow_layout_keeps_the_other_cameras_for_a_wider_one()
    {
        var rig = new Rig();
        foreach (var i in new[] { A, B, C }) rig.Use(i);
        rig.Do(r => new SetLayoutCommand(r, CommandSource.Desktop, LayoutKind.Single));
        Assert.Equal([A], rig.Sw.Snapshot().Preview.Inputs);
        rig.Do(r => new AdjustInputCommand(r, CommandSource.Desktop, A, new RectF(0, 0, 0.5f, 0.5f), null));
        rig.Do(r => new SetLayoutCommand(r, CommandSource.Desktop, null));
        Assert.Equal([A, B, C], rig.Sw.Snapshot().Preview.Inputs);
        Assert.True(rig.Sw.Snapshot().AutoLayout);
    }

    [Fact]
    public void Reordering_swaps_the_pictures_but_not_the_places()
    {
        var rig = new Rig();
        var crop = new RectF(0, 0, 0.5f, 0.5f);
        foreach (var i in new[] { A, B, C }) rig.Use(i);
        rig.Do(r => new AdjustInputCommand(r, CommandSource.Desktop, A, crop, null));
        rig.Do(r => new SetLayoutCommand(r, CommandSource.Desktop, LayoutKind.PictureInPicture)); // C waits aside
        var places = rig.Sw.Snapshot().Preview.Layers.Select(l => (l.Dest, l.Border)).ToList();
        rig.Do(r => new ReorderInputsCommand(r, CommandSource.Desktop, [C, B, D, A]));
        var after = rig.Sw.Snapshot().Preview;
        Assert.Equal([B, A], after.Inputs); // the waiting one does not push in
        Assert.Equal(places, after.Layers.Select(l => (l.Dest, l.Border)));
        Assert.Equal([RectF.Full, crop], after.Layers.Select(l => l.Source)); // the cut goes with its camera
        Assert.Equal(LayoutKind.PictureInPicture, after.Layout);
        Assert.Equal([B, A], rig.Run(1500).Program.Inputs);

        var version = rig.Sw.Snapshot().StateVersion;
        rig.Do(r => new ReorderInputsCommand(r, CommandSource.Desktop, [B, D, A])); // nothing used changes places
        Assert.Equal(version, rig.Sw.Snapshot().StateVersion);
        rig.Do(r => new SetLayoutCommand(r, CommandSource.Desktop, null));
        Assert.Equal([B, A, C], rig.Sw.Snapshot().Preview.Inputs);
    }

    [Fact]
    public void Program_is_kept_until_video_arrives_then_shows_what_is_there()
    {
        var rig = new Rig();
        rig.Use(A);
        rig.Run(700);
        rig.Ready.Remove(B);
        rig.Do(r => new SelectCameraCommand(r, CommandSource.Remote, B));
        rig.Run(20_000);
        Assert.Equal([A], rig.Program); // nothing to show yet: never black
        Assert.True(rig.Sw.Snapshot().Pending);
        rig.Ready.Add(B);
        rig.Run(700);
        Assert.Equal([B], rig.Program);

        rig.Ready.Remove(C);
        rig.Use(C);
        rig.Run(2500);
        Assert.Equal([B], rig.Program); // waits for the set to complete
        rig.Run(1500);
        Assert.Equal([B, C], rig.Program); // then goes on with a waiting slot, and does not fall back
        rig.Run(10_000);
        Assert.Equal([B, C], rig.Program);
    }

    [Fact]
    public void Change_during_a_fade_is_applied_after_it()
    {
        var rig = new Rig();
        rig.Use(A);
        rig.Run(700);
        rig.Do(r => new SelectCameraCommand(r, CommandSource.Remote, B));
        rig.Run(100);
        rig.Do(r => new SelectCameraCommand(r, CommandSource.Remote, C));
        rig.Run(1300);
        Assert.Equal([C], rig.Program);
    }

    [Fact]
    public void Target_lost_during_a_fade_keeps_program_and_retries()
    {
        var rig = new Rig();
        rig.Use(A);
        rig.Run(700);
        rig.Do(r => new SelectCameraCommand(r, CommandSource.Remote, B));
        rig.Run(200);
        rig.Ready.Remove(B);
        rig.Run(5000);
        Assert.Equal([A], rig.Program);
        rig.Ready.Add(B);
        rig.Run(700);
        Assert.Equal([B], rig.Program);
    }

    [Fact]
    public void Crop_glides_without_a_fade_and_survives_switching()
    {
        var rig = new Rig();
        rig.Use(A);
        rig.Run(700);
        var crop = new RectF(0.5f, 0.25f, 0.5f, 0.5f);
        rig.Do(r => new AdjustInputCommand(r, CommandSource.Remote, A, crop, null));
        var mid = rig.Run(130);
        Assert.Null(mid.TransitionTarget);
        Assert.InRange(mid.Program.Layers[0].Source.W, 0.51f, 0.99f);
        Assert.Equal(crop, rig.Run(400).Program.Layers[0].Source);
        rig.Do(r => new SelectCameraCommand(r, CommandSource.Remote, B));
        rig.Do(r => new AdjustInputCommand(r, CommandSource.Remote, C, crop, new ColorAdjust(Brightness: 0.2f))); // not placed yet
        rig.Run(700);
        Assert.Equal(RectF.Full, rig.Sw.Snapshot().Program.Layers[0].Source);
        rig.Use(C);
        rig.Use(A);
        var layers = rig.Run(1500).Program.Layers;
        Assert.Equal([RectF.Full, crop, crop], layers.Select(l => l.Source));
        Assert.Equal(0.2f, layers[1].Adjust.Brightness);
    }

    [Fact]
    public void Confirm_mode_changes_program_only_by_take_with_the_same_commands()
    {
        var rig = new Rig(instant: false);
        rig.Use(A);
        rig.Do(r => new AdjustInputCommand(r, CommandSource.Remote, A, new RectF(0, 0, 0.5f, 0.5f), null));
        rig.Run(5000);
        Assert.Empty(rig.Program);
        Assert.True(rig.Do(r => new TakeCommand(r, CommandSource.Hotkey, Transition.Cut)).Ok);
        Assert.Equal([A], rig.Program);
        rig.Use(B);
        rig.Run(5000);
        Assert.Equal([A], rig.Program);
        rig.Sw.Instant = true; // switching the setting applies what the preview shows
        rig.Run(700);
        Assert.Equal([A, B], rig.Program);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Scenes_work_in_both_modes(bool instant)
    {
        var rig = new Rig(instant);
        rig.Store.Upsert(new Scene("s", "小窓", LayoutKind.PictureInPicture, Layouts.Build(LayoutKind.PictureInPicture, [B, C]), Transition.DefaultFade));
        rig.Use(A);
        rig.Run(700);
        Assert.True(rig.Do(r => new RecallSceneCommand(r, CommandSource.Hotkey, "s")).Ok);
        rig.Run(700);
        if (!instant)
        {
            Assert.Empty(rig.Program);
            rig.Do(r => new TakeCommand(r, CommandSource.Hotkey));
            rig.Run(700);
        }
        Assert.Equal([B, C], rig.Program);
        Assert.Equal(LayoutKind.PictureInPicture, rig.Sw.Snapshot().Program.Layout);
        Assert.False(rig.Sw.Snapshot().AutoLayout);
    }

    [Fact]
    public void State_is_restored_with_order_layout_and_crops_and_forgotten_inputs_leave()
    {
        var rig = new Rig();
        rig.Use(B);
        rig.Use(A);
        rig.Do(r => new AdjustInputCommand(r, CommandSource.Desktop, C, new RectF(0, 0, 0.25f, 0.25f), null));
        var saved = rig.Sw.Export();
        var next = new Rig();
        next.Sw.Restore(saved);
        next.Run(700);
        Assert.Equal([B, A], next.Program);
        Assert.Equal(0.25f, next.Sw.LookOf(C).Source.W);
        next.Sw.Forget(i => i.DeviceId is "A" or "C");
        next.Run(700);
        Assert.Equal([B], next.Program);
        Assert.Equal(RectF.Full, next.Sw.LookOf(C).Source);
    }
}

public class QrCodeTests
{
    [Theory]
    [InlineData("A")]
    [InlineData("https://192.168.21.9:47602/#c=123456")]
    [InlineData("https://192.168.100.200:47602/#c=123456&登録用の長い文字列で版を上げて複数ブロックにする試験")]
    public void Independent_reader_gets_the_same_text(string text) => Assert.Equal(text, Read(QrCode.Encode(text)));

    [Fact]
    public void Every_supported_version_reads_back()
    {
        var versions = new HashSet<int>();
        for (var n = 1; n <= 213; n += 4)
        {
            var text = new string('x', n);
            var qr = QrCode.Encode(text);
            versions.Add(qr.Version);
            Assert.Equal(text, Read(qr));
        }
        Assert.Equal(10, versions.Count);
        Assert.Throws<ArgumentException>(() => QrCode.Encode(new string('x', 300)));
    }

    [Fact]
    public void Format_information_matches_the_published_table()
    {
        // ISO/IEC 18004 table C.1, level M, masks 0..7.
        int[] table = [0x5412, 0x5125, 0x5E7C, 0x5B4B, 0x45F9, 0x40CE, 0x4F97, 0x4AA0];
        foreach (var text in new[] { "A", "BB", "CCC", "https://192.168.0.2:47602/#c=000000", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz" })
        {
            var qr = QrCode.Encode(text);
            Assert.Equal(table[qr.Mask], FormatBits(qr));
        }
    }

    private static int FormatBits(QrCode q)
    {
        // First copy, most significant bit first: along row 8 from the left, then up column 8.
        (int X, int Y)[] path = [(0, 8), (1, 8), (2, 8), (3, 8), (4, 8), (5, 8), (7, 8), (8, 8), (8, 7), (8, 5), (8, 4), (8, 3), (8, 2), (8, 1), (8, 0)];
        return path.Aggregate(0, (v, p) => v << 1 | (q[p.X, p.Y] ? 1 : 0));
    }

    // A reader written from the standard's description, sharing no code with the encoder: finds the mask from the
    // format bits, walks the modules, undoes the interleaving, checks every block with syndromes, parses byte mode.
    private static string Read(QrCode q)
    {
        var size = q.Size;
        var version = (size - 17) / 4;
        for (var i = 8; i < size - 8; i++) Assert.True(q[i, 6] == (i % 2 == 0) && q[6, i] == (i % 2 == 0));
        var mask = (FormatBits(q) ^ 0x5412) >> 10 & 7;
        int[][] centres = [[], [6, 18], [6, 22], [6, 26], [6, 30], [6, 34], [6, 22, 38], [6, 24, 42], [6, 26, 46], [6, 28, 50]];
        bool Reserved(int x, int y)
        {
            if (x == 6 || y == 6) return true;
            if ((x < 9 && y < 9) || (x >= size - 8 && y < 9) || (x < 9 && y >= size - 8)) return true;
            if (version >= 7 && ((x >= size - 11 && y < 6) || (y >= size - 11 && x < 6))) return true;
            foreach (var cx in centres[version - 1])
                foreach (var cy in centres[version - 1])
                {
                    if ((cx == 6 && cy == 6) || (cx == 6 && cy == size - 7) || (cx == size - 7 && cy == 6)) continue;
                    if (Math.Abs(x - cx) <= 2 && Math.Abs(y - cy) <= 2) return true;
                }
            return false;
        }
        bool Masked(int i, int j) => mask switch
        {
            0 => (i + j) % 2 == 0,
            1 => i % 2 == 0,
            2 => j % 3 == 0,
            3 => (i + j) % 3 == 0,
            4 => (i / 2 + j / 3) % 2 == 0,
            5 => i * j % 2 + i * j % 3 == 0,
            6 => (i * j % 2 + i * j % 3) % 2 == 0,
            _ => ((i + j) % 2 + i * j % 3) % 2 == 0,
        };
        var bits = new List<bool>();
        var up = true;
        for (var col = size - 1; col > 0; col -= 2, up = !up)
        {
            if (col == 6) col--;
            for (var n = 0; n < size; n++)
            {
                var y = up ? size - 1 - n : n;
                for (var x = col; x > col - 2; x--) if (!Reserved(x, y)) bits.Add(q[x, y] ^ Masked(y, x));
            }
        }
        var words = Enumerable.Range(0, bits.Count / 8).Select(i => (byte)Enumerable.Range(0, 8).Aggregate(0, (v, b) => v << 1 | (bits[i * 8 + b] ? 1 : 0))).ToArray();
        // Level M block structure from the standard's table 9: (blocks, data words) groups and error correction words.
        ((int N, int Data)[] Groups, int Ecc)[] table =
        [
            ([(1, 16)], 10), ([(1, 28)], 16), ([(1, 44)], 26), ([(2, 32)], 18), ([(2, 43)], 24),
            ([(4, 27)], 16), ([(4, 31)], 18), ([(2, 38), (2, 39)], 22), ([(3, 36), (2, 37)], 22), ([(4, 43), (1, 44)], 26),
        ];
        var (groups, ecc) = table[version - 1];
        var blocks = groups.SelectMany(g => Enumerable.Range(0, g.N).Select(_ => (g.Data, Words: new List<byte>()))).ToList();
        Assert.Equal(blocks.Sum(b => b.Data + ecc), words.Length);
        var at = 0;
        for (var i = 0; i < blocks.Max(b => b.Data); i++) foreach (var b in blocks) if (i < b.Data) b.Words.Add(words[at++]);
        for (var i = 0; i < ecc; i++) foreach (var b in blocks) b.Words.Add(words[at++]);
        var exp = new int[512];
        var log = new int[256];
        for (int i = 0, v = 1; i < 255; i++, v = (v << 1) >= 256 ? v << 1 ^ 0x11D : v << 1) { exp[i] = exp[i + 255] = v; log[v] = i; }
        foreach (var b in blocks)
            for (var root = 0; root < ecc; root++)
            {
                var sum = 0;
                foreach (var w in b.Words) sum = (sum == 0 ? 0 : exp[log[sum] + root]) ^ w;
                Assert.Equal(0, sum);
            }
        var data = blocks.SelectMany(b => b.Words.Take(b.Data)).ToArray();
        var stream = data.SelectMany(d => Enumerable.Range(0, 8).Select(i => d >> 7 - i & 1)).ToArray();
        var pos = 0;
        int Take(int n) { var v = 0; while (n-- > 0) v = v << 1 | stream[pos++]; return v; }
        Assert.Equal(4, Take(4));
        var length = Take(version < 10 ? 8 : 16);
        return Encoding.UTF8.GetString([.. Enumerable.Range(0, length).Select(_ => (byte)Take(8))]);
    }
}
