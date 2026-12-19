namespace LanCamera.Transport.Tests;

public class BitrateControllerTests
{
    private static ReceiverReport Report(double loss, long receivedBps = 0, double jitterMs = 2) =>
        new(loss, 0, TimeSpan.FromMilliseconds(jitterMs), receivedBps, TimeSpan.FromMilliseconds(5), 0, 0, 0);

    [Fact]
    public void Loss_above_10_percent_reduces_until_the_floor()
    {
        var kbps = 6000;
        var trace = new List<int>();
        for (var i = 0; i < 40; i++)
        {
            var next = BitrateController.Next(kbps, Report(0.15), 8000);
            Assert.True(next < kbps || next == BitrateController.MinKbps);
            kbps = next;
            trace.Add(kbps);
        }
        Assert.Equal(BitrateController.MinKbps, kbps);
        Assert.Equal(5400, BitrateController.Next(6000, Report(0.12), 8000)); // at least -10 %
        Assert.Equal(5100, BitrateController.Next(6000, Report(0.30), 8000)); // 1 - loss/2
        Assert.Equal(3000, BitrateController.Next(6000, Report(1.0), 8000)); // at most halve per report
    }

    [Fact]
    public void Congestion_with_low_delivery_drops_below_received_rate()
    {
        Assert.Equal(2850, BitrateController.Next(6000, Report(0.12, receivedBps: 3_000_000), 8000));
    }

    [Fact]
    public void Clean_reports_increase_gently_up_to_the_cap()
    {
        var kbps = 1000;
        var steps = 0;
        while (kbps < 8000 && steps < 1000)
        {
            var next = BitrateController.Next(kbps, Report(0.0), 8000);
            Assert.True(next > kbps);
            Assert.True(next <= Math.Max(kbps * 1.061, kbps + 21), $"{kbps}->{next}");
            kbps = next;
            steps++;
        }
        Assert.Equal(8000, kbps);
        Assert.True(steps > 30, "at most ~6 % per report");
        Assert.Equal(8000, BitrateController.Next(8000, Report(0.0), 8000));
        Assert.Equal(5000, BitrateController.Next(9000, Report(0.01), 5000)); // max lowered
    }

    [Fact]
    public void Hysteresis_band_and_jitter_hold_the_rate()
    {
        Assert.Equal(4000, BitrateController.Next(4000, Report(0.02), 8000));
        Assert.Equal(4000, BitrateController.Next(4000, Report(0.05), 8000)); // random loss NACK repairs
        Assert.Equal(4000, BitrateController.Next(4000, Report(0.10), 8000));
        Assert.Equal(4000, BitrateController.Next(4000, Report(0.0, jitterMs: 50), 8000));
    }

    [Fact]
    public void Stateful_controller_does_not_oscillate_under_alternating_loss()
    {
        var state = BitrateState.Start(4000);
        var now = TimeSpan.Zero;
        var changes = 0;
        var previous = state.CurrentKbps;
        // Loss bursts of 15 % every 1.5 s with clean reports between: the stateless rule would saw-tooth every report.
        for (var i = 0; i < 80; i++)
        {
            now += TimeSpan.FromMilliseconds(250);
            var loss = i % 6 == 0 ? 0.15 : 0.0;
            state = BitrateController.Next(state, Report(loss), 8000, now);
            if (state.CurrentKbps != previous)
            {
                changes++;
                Assert.False(state.CurrentKbps > previous && loss > 0);
            }
            previous = state.CurrentKbps;
        }
        // Only the decreases change the rate: increases are held for 2 s after each decrease.
        Assert.True(changes <= 14, $"changes {changes}");
        Assert.True(state.CurrentKbps < 4000);

        // Long clean period after the last decrease: increases resume, every 4th report.
        var increases = 0;
        for (var i = 0; i < 40; i++)
        {
            now += TimeSpan.FromMilliseconds(250);
            var before = state.CurrentKbps;
            state = BitrateController.Next(state, Report(0), 8000, now);
            if (state.CurrentKbps > before)
            {
                increases++;
            }
        }
        Assert.InRange(increases, 8, 10);
    }
}
