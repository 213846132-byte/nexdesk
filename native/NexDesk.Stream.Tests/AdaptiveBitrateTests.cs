using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using NexDesk.Stream.Viewer;
using Xunit;
using Xunit.Abstractions;
using HostVideoCodec = NexDesk.Stream.Host.VideoCodecKind;

namespace NexDesk.Stream.Tests;

/// <summary>
/// WP-07 M3 adaptive bitrate controller tests: deterministic 4-phase AIMD curve, hysteresis,
/// cooldown/floor/bound behavior, RTT baseline aging, plus a real Host↔weak-network-relay↔Viewer
/// AES-256-GCM joint regression that proves ABR lowers and then restores the hardware encoder rate.
/// </summary>
public sealed class AdaptiveBitrateTests
{
    private readonly ITestOutputHelper _output;

    public AdaptiveBitrateTests(ITestOutputHelper output) => _output = output;

    private static readonly byte[] SessionKey =
    {
        0x4E, 0x58, 0x53, 0x54, 0x52, 0x45, 0x41, 0x4D, 0x2D, 0x41, 0x42, 0x52, 0x37, 0x21, 0x5A, 0xA5,
        0x3C, 0x96, 0x69, 0xF0, 0x0F, 0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A, 0xF1, 0xDE, 0x42, 0x24, 0x11,
    };

    private const uint SessionId = 0x41425237; // "ABR7"

    private static string F(double value, string format = "F2") => value.ToString(format, CultureInfo.InvariantCulture);

    private static void WaitUntil(Func<bool> condition, int timeoutMs, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds >= timeoutMs)
                throw new Xunit.Sdk.XunitException($"{message} (timed out after {timeoutMs} ms)");
            Thread.Sleep(2);
        }
    }

    private static AbrSample Sample(
        long nowMs, long rttUs, long completed, long dropped, long shards, long recovered, long underruns)
        => new AbrSample
        {
            NowMs = nowMs,
            RttUs = rttUs,
            CompletedFrames = completed,
            DroppedFrames = dropped,
            TotalVideoShards = shards,
            RecoveredFecShards = recovered,
            AudioUnderruns = underruns,
        };

    // ------------------------------------------------------------------
    // Deterministic 4-phase chain: steady -> weak burst fast backoff -> floor -> clean recovery
    // ------------------------------------------------------------------

    [Fact]
    public void Aimd_FourPhaseNetworkCurve_IsDeterministic_And_DoesNotOscillate()
    {
        var options = new AdaptiveBitrateOptions
        {
            MinBitrateKbps = 1000,
            MaxBitrateKbps = 20000,
        };
        var controller = new AdaptiveBitrateController(8000, options);
        Assert.Equal(8000, controller.TargetBitrateKbps);
        Assert.Equal(8000, controller.LastSuggestedBitrateKbps);

        long completed = 0, dropped = 0, shards = 0, recovered = 0, underruns = 0;
        int previousLastSuggested = 8000;
        bool ok = true;
        int feedbackCount = 0;

        var decreases = new List<(long Ms, int From, int To)>();
        int currentTarget = 8000;
        long lastDecreaseMs = long.MinValue;
        int firstCleanTarget = -1;
        int peakWeakTarget = 0;
        int floorMinTarget = int.MaxValue;
        int recoveryRaiseCount = 0;
        long reachedMaxMs = -1;
        bool inRecovery = false;
        int previousRecoveryTarget = 0;

        var phaseMarks = new List<string>();
        var violations = new List<string>();
        void Violate(long at) { ok = false; if (violations.Count < 40) violations.Add($"{at}:line{new StackTrace(0, true).GetFrame(1)?.GetFileLineNumber()}"); }

        // 0..70000 ms in 100 ms ticks: phase 1 clean [0,3000], phase 2 weak [3100,5600],
        // phase 3 floor protection [5700,6800] (still weak), phase 4 clean [6900,70000].
        for (long t = 0; t <= 70000; t += 100)
        {
            completed += 6;
            shards += 100;
            long rttUs;
            if (t >= 3100 && t <= 6800)
            {
                rttUs = 85_000;
                recovered += 5; // 5% FEC recovery: above the 2% stable threshold, below the 8% backoff trigger
            }
            else
            {
                rttUs = 20_000;
            }

            var sample = Sample(t, rttUs, completed, dropped, shards, recovered, underruns);
            AbrDecision d = controller.Observe(in sample);

            // Feedback hysteresis invariant on every tick: send only on >= 8% change or a newly hit bound.
            if (d.ShouldSendFeedback)
            {
                feedbackCount++;
                double ratio = Math.Abs(d.TargetBitrateKbps - previousLastSuggested) / (double)previousLastSuggested;
                bool atBound = (d.TargetBitrateKbps == options.MinBitrateKbps || d.TargetBitrateKbps == options.MaxBitrateKbps)
                    && previousLastSuggested != d.TargetBitrateKbps;
                if (ratio + 1e-9 < options.FeedbackMinChangeRatio && !atBound)
                    Violate(t);
                if (d.LastSuggestedBitrateKbps != d.TargetBitrateKbps)
                    Violate(t);
                previousLastSuggested = d.LastSuggestedBitrateKbps;
            }
            else if (d.LastSuggestedBitrateKbps != previousLastSuggested)
            {
                Violate(t);
            }

            if (d.Action == AbrAction.Decrease)
            {
                int expected = Math.Max(options.MinBitrateKbps, (int)Math.Floor(currentTarget * options.DecreaseFactor + 1e-6));
                if (d.TargetBitrateKbps != expected)
                    Violate(t);
                if (lastDecreaseMs != long.MinValue && t - lastDecreaseMs < options.DecreaseCooldownMs - 1)
                    Violate(t); // no two decreases within the 400 ms cooldown
                decreases.Add((t, currentTarget, d.TargetBitrateKbps));
                lastDecreaseMs = t;
            }
            currentTarget = d.TargetBitrateKbps;

            // Phase 1 checks: the first sample has no media activity delta yet, so the stability
            // hold starts at t=100 and the first probe lands at t=1600.
            if (t == 1600)
            {
                if (d.TargetBitrateKbps != 8640 || d.Action != AbrAction.Increase || !d.ShouldSendFeedback)
                    Violate(t);
                phaseMarks.Add($"steady={d.TargetBitrateKbps}kbps@1600ms");
            }

            // Phase 2: first congestion trigger must come from queue delay gradient (RTT 85 ms vs 20 ms min).
            if (t == 3100)
            {
                if (d.Congested || d.QueueDelayMs >= 25.0) // EWMA has not crossed the threshold yet
                    Violate(t);
            }
            if (t == 3200)
            {
                if (!d.Congested || d.QueueDelayMs <= 25.0 || d.Action != AbrAction.Decrease || d.TargetBitrateKbps != 6220)
                    Violate(t);
                if (d.LossPerMyriad != 500) // 5 recovered / 100 shards in the window
                    Violate(t);
                phaseMarks.Add($"weakDown={d.TargetBitrateKbps}kbps@3200ms q={F(d.QueueDelayMs, "F1")}ms");
            }
            if (t >= 3200 && t <= 5600)
            {
                if (d.TargetBitrateKbps > peakWeakTarget)
                    peakWeakTarget = d.TargetBitrateKbps;
            }
            if (t == 5600)
            {
                if (d.TargetBitrateKbps != 1000 || d.Action != AbrAction.Decrease || !d.ShouldSendFeedback)
                    Violate(t);
                phaseMarks.Add($"floor=1000kbps@5600ms");
            }

            // Phase 3: already at MinBitrateKbps -> no further decrease, no feedback spam.
            if (t >= 5600 && t <= 6800)
            {
                if (d.TargetBitrateKbps < floorMinTarget)
                    floorMinTarget = d.TargetBitrateKbps;
                if (d.TargetBitrateKbps != 1000)
                    Violate(t);
                if (t > 5600 && d.ShouldSendFeedback)
                    Violate(t);
            }

            // Phase 4: clean network -> monotonic slow recovery up to Max with no oscillation.
            if (t >= 6900)
            {
                if (!inRecovery)
                {
                    inRecovery = true;
                    firstCleanTarget = d.TargetBitrateKbps;
                    previousRecoveryTarget = d.TargetBitrateKbps;
                }
                if (d.TargetBitrateKbps < previousRecoveryTarget)
                    Violate(t); // never decreases on a clean network
                if (d.Action == AbrAction.Increase)
                    recoveryRaiseCount++;
                previousRecoveryTarget = d.TargetBitrateKbps;
                if (reachedMaxMs < 0 && d.TargetBitrateKbps == options.MaxBitrateKbps)
                {
                    reachedMaxMs = t;
                    phaseMarks.Add($"max={d.TargetBitrateKbps}kbps@{t}ms");
                }
                if (reachedMaxMs >= 0 && t > reachedMaxMs + 200)
                {
                    if (d.TargetBitrateKbps != options.MaxBitrateKbps || d.Action != AbrAction.None || d.ShouldSendFeedback)
                        Violate(t); // saturates at the ceiling without flapping or redundant feedback
                }
            }
        }

        Assert.True(ok, "Deterministic ABR trace violated an invariant: " + string.Join(" ; ", violations));
        Assert.Equal(new[] { 3200L, 3600L, 4000L, 4400L, 4800L, 5200L, 5600L }, decreases.Select(x => x.Ms).ToArray());
        Assert.Equal(new[] { 8640, 6220, 4478, 3224, 2321, 1671, 1203, 1000 }, decreases.Select(x => x.To).Prepend(8640).ToArray());
        Assert.Equal(7, decreases.Count);
        Assert.Equal(6220, peakWeakTarget); // highest target observed inside the weak window (after the first backoff)
        Assert.Equal(1000, floorMinTarget);
        Assert.Equal(1000, firstCleanTarget);
        Assert.True(recoveryRaiseCount >= 25, $"Expected many slow proportional probes, got {recoveryRaiseCount}.");
        Assert.True(reachedMaxMs >= 55000 && reachedMaxMs <= 75000, $"Reached Max at unexpected time {reachedMaxMs} ms (counted {recoveryRaiseCount} raises).");
        Assert.Equal(options.MaxBitrateKbps, controller.TargetBitrateKbps);
        Assert.Equal(options.MaxBitrateKbps, controller.LastSuggestedBitrateKbps);
        Assert.Equal(1 + decreases.Count + recoveryRaiseCount, feedbackCount); // steady probe + every decrease + every recovery probe

        string trace = string.Join(", ", phaseMarks) +
            $" decreases=[{string.Join(" ", decreases.Select(x => $"{x.Ms}:{x.From}->{x.To}"))}]" +
            $" recoveryRaises={recoveryRaiseCount} feedback={feedbackCount} reachedMaxAt={reachedMaxMs}ms";
        _output.WriteLine("ABR deterministic 4-phase trace: " + trace);
        Metrics.Record("abr.unit.fourPhase", trace);
    }

    // ------------------------------------------------------------------
    // Trigger / cooldown / floor / hysteresis / aging details
    // ------------------------------------------------------------------

    [Fact]
    public void CongestionSignals_DropFecAudio_TriggerBackoff_WithCooldown()
    {
        // Dropped frames: drop fast, then cooldown suppresses a second decrease inside 400 ms.
        var dropController = new AdaptiveBitrateController(8000);
        dropController.Observe(Sample(0, 20_000, 0, 0, 0, 0, 0));
        AbrDecision first = dropController.Observe(Sample(100, 20_000, 10, 1, 200, 0, 0));
        Assert.True(first.Congested);
        Assert.Equal(AbrAction.Decrease, first.Action);
        Assert.Equal(5760, first.TargetBitrateKbps);
        Assert.True(first.ShouldSendFeedback);
        AbrDecision throttled = dropController.Observe(Sample(300, 20_000, 20, 2, 400, 0, 0));
        Assert.True(throttled.Congested);
        Assert.Equal(AbrAction.None, throttled.Action);
        Assert.Equal(5760, throttled.TargetBitrateKbps);
        Assert.False(throttled.ShouldSendFeedback);
        AbrDecision second = dropController.Observe(Sample(500, 20_000, 30, 3, 600, 0, 0));
        Assert.Equal(AbrAction.Decrease, second.Action);
        Assert.Equal(4147, second.TargetBitrateKbps); // floor(5760 * 0.72) = 4147
        Assert.True(second.ShouldSendFeedback);

        // FEC recovery ratio > 8% triggers backoff even without dropped frames.
        var fecController = new AdaptiveBitrateController(4000);
        fecController.Observe(Sample(0, 20_000, 0, 0, 0, 0, 0));
        AbrDecision fec = fecController.Observe(Sample(100, 20_000, 10, 0, 100, 9, 0));
        Assert.True(fec.Congested);
        Assert.Equal(0.09, fec.FecRecoveryRatio, 6);
        Assert.Equal(AbrAction.Decrease, fec.Action);
        Assert.Equal(2880, fec.TargetBitrateKbps);
        Assert.True(fec.ShouldSendFeedback);

        // Audio underruns are congestion evidence by default and can be disabled via options.
        var audioController = new AdaptiveBitrateController(4000);
        audioController.Observe(Sample(0, 20_000, 0, 0, 0, 0, 0));
        AbrDecision audio = audioController.Observe(Sample(100, 20_000, 10, 0, 100, 0, 1));
        Assert.True(audio.Congested);
        Assert.Equal(2880, audio.TargetBitrateKbps);
        Assert.Equal(1, audio.WindowAudioUnderruns);

        var noAudioOptions = new AdaptiveBitrateOptions { AudioUnderrunsTriggerDecrease = false };
        var noAudioController = new AdaptiveBitrateController(4000, noAudioOptions);
        noAudioController.Observe(Sample(0, 20_000, 0, 0, 0, 0, 0));
        AbrDecision noAudio = noAudioController.Observe(Sample(100, 20_000, 10, 0, 100, 0, 1));
        Assert.False(noAudio.Congested);
        Assert.Equal(4000, noAudio.TargetBitrateKbps);
    }

    [Fact]
    public void FeedbackHysteresis_Requires8PercentOrBoundary()
    {
        // 5% steps stay quiet until cumulative drift vs. last sent value reaches >= 8%.
        var options = new AdaptiveBitrateOptions { DecreaseFactor = 0.95, MinBitrateKbps = 1000, MaxBitrateKbps = 20000 };
        var controller = new AdaptiveBitrateController(8000, options);
        controller.Observe(Sample(0, 20_000, 0, 0, 0, 0, 0));
        AbrDecision d1 = controller.Observe(Sample(100, 20_000, 10, 1, 100, 0, 0));
        Assert.Equal(AbrAction.Decrease, d1.Action);
        Assert.Equal(7600, d1.TargetBitrateKbps);
        Assert.False(d1.ShouldSendFeedback); // 5% < 8%, not a bound
        Assert.Equal(8000, d1.LastSuggestedBitrateKbps);
        AbrDecision d2 = controller.Observe(Sample(500, 20_000, 20, 2, 200, 0, 0));
        Assert.Equal(7220, d2.TargetBitrateKbps); // floor(7600 * 0.95)
        Assert.True(d2.ShouldSendFeedback); // 780 / 8000 = 9.75% >= 8%
        Assert.Equal(7220, d2.LastSuggestedBitrateKbps);
        AbrDecision d3 = controller.Observe(Sample(900, 20_000, 30, 3, 300, 0, 0));
        Assert.Equal(6859, d3.TargetBitrateKbps); // floor(7220 * 0.95)
        Assert.False(d3.ShouldSendFeedback); // 361 / 7220 = 5% < 8%
        Assert.Equal(7220, d3.LastSuggestedBitrateKbps);

        // Hitting the lower bound sends even for a < 8% change (1020 -> 1000 is 1.96%).
        var minBoundOptions = new AdaptiveBitrateOptions { DecreaseFactor = 0.95, MinBitrateKbps = 1000, MaxBitrateKbps = 20000 };
        var minController = new AdaptiveBitrateController(1020, minBoundOptions);
        minController.Observe(Sample(0, 20_000, 0, 0, 0, 0, 0));
        AbrDecision minBound = minController.Observe(Sample(100, 20_000, 10, 1, 100, 0, 0));
        Assert.Equal(1000, minBound.TargetBitrateKbps);
        Assert.True(minBound.ShouldSendFeedback);
        Assert.Equal(1000, minBound.LastSuggestedBitrateKbps);

        // Hitting the upper bound sends even for a < 8% increase (8000 -> 8200 is 2.5%).
        // The first sample has no activity delta yet, so the 1500 ms hold completes at t=1600.
        var maxBoundOptions = new AdaptiveBitrateOptions { MinBitrateKbps = 1000, MaxBitrateKbps = 8200 };
        var maxController = new AdaptiveBitrateController(8000, maxBoundOptions);
        for (long t = 0; t <= 1600; t += 100)
        {
            long completed = (t / 100 + 1) * 6;
            AbrDecision d = maxController.Observe(Sample(t, 20_000, completed, 0, completed * 10, 0, 0));
            if (t < 1600)
            {
                Assert.Equal(8000, d.TargetBitrateKbps);
                Assert.False(d.ShouldSendFeedback);
            }
            else
            {
                Assert.Equal(AbrAction.Increase, d.Action);
                Assert.Equal(8200, d.TargetBitrateKbps);
                Assert.True(d.ShouldSendFeedback);
                Assert.Equal(8200, d.LastSuggestedBitrateKbps);
            }
        }

        // At the ceiling, further clean samples neither change the target nor spam feedback.
        for (long t = 1700; t <= 5000; t += 100)
        {
            long completed = (t / 100 + 1) * 6;
            AbrDecision d = maxController.Observe(Sample(t, 20_000, completed, 0, completed * 10, 0, 0));
            Assert.Equal(8200, d.TargetBitrateKbps);
            Assert.Equal(AbrAction.None, d.Action);
            Assert.False(d.ShouldSendFeedback);
        }
    }

    [Fact]
    public void MinRttAging_PreventsPermanentPhantomQueueDelay_AfterRttStep()
    {
        var options = new AdaptiveBitrateOptions
        {
            MinBitrateKbps = 1000,
            MaxBitrateKbps = 20000,
            MinRttAgingIntervalMs = 2000,
            MinRttAgingFactor = 0.5,
            DecreaseCooldownMs = 100_000, // isolate RTT baseline tracking from backoff
        };
        var controller = new AdaptiveBitrateController(8000, options);
        long completed = 0;
        // Establish 20 ms baseline.
        for (long t = 0; t <= 500; t += 100)
            controller.Observe(Sample(t, 20_000, completed += 6, 0, completed * 10, 0, 0));
        Assert.Equal(20_000, controller.MinRttUs);

        // Step RTT up to 200 ms and hold: queue delay is large at first...
        AbrDecision early = controller.Observe(Sample(1000, 200_000, completed += 6, 0, completed * 10, 0, 0));
        Assert.True(early.QueueDelayMs > 25.0, $"early queue delay {early.QueueDelayMs}");
        Assert.True(early.Congested);

        // ...then the slowly aging MinRttUs catches up so the phantom queue delay clears without drops.
        long t2 = 1000;
        AbrDecision late = early;
        for (int i = 0; i < 110; i++)
        {
            t2 += 100;
            late = controller.Observe(Sample(t2, 200_000, completed += 6, 0, completed * 10, 0, 0));
        }
        Assert.True(controller.MinRttUs > 185_000, $"MinRttUs did not age upward: {controller.MinRttUs}");
        Assert.True(late.QueueDelayMs < 25.0, $"Phantom queue delay stayed high: {F(late.QueueDelayMs)} ms");
        Assert.False(late.Congested);
        Assert.True(late.Stable);
    }

    [Fact]
    public void InvalidOptions_And_InitialClamp_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdaptiveBitrateController(8000, new AdaptiveBitrateOptions { MinBitrateKbps = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdaptiveBitrateController(8000, new AdaptiveBitrateOptions { MinBitrateKbps = 5000, MaxBitrateKbps = 4000 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdaptiveBitrateController(8000, new AdaptiveBitrateOptions { DecreaseFactor = 1.2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdaptiveBitrateController(8000, new AdaptiveBitrateOptions { StableHoldMs = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdaptiveBitrateController(-1));

        // Initial target is clamped into [Min, Max].
        var low = new AdaptiveBitrateController(200, new AdaptiveBitrateOptions { MinBitrateKbps = 1000, MaxBitrateKbps = 5000 });
        Assert.Equal(1000, low.TargetBitrateKbps);
        Assert.Equal(1000, low.LastSuggestedBitrateKbps);
        var high = new AdaptiveBitrateController(99999, new AdaptiveBitrateOptions { MinBitrateKbps = 1000, MaxBitrateKbps = 5000 });
        Assert.Equal(5000, high.TargetBitrateKbps);

        // SynchronizeTarget (manual feedback) clamps and resets the stability hold.
        var controller = new AdaptiveBitrateController(8000);
        for (long t = 0; t <= 1400; t += 100)
            controller.Observe(Sample(t, 20_000, (t / 100 + 1) * 6, 0, (t / 100 + 1) * 60, 0, 0));
        controller.SynchronizeTarget(6000);
        Assert.Equal(6000, controller.TargetBitrateKbps);
        Assert.Equal(6000, controller.LastSuggestedBitrateKbps);
        // The next probe needs another full 1500 ms of stable samples after the sync.
        AbrDecision d = controller.Observe(Sample(1500, 20_000, 100, 0, 1000, 0, 0));
        Assert.Equal(6000, d.TargetBitrateKbps);
        Assert.Equal(AbrAction.None, d.Action);
        AbrDecision d2 = controller.Observe(Sample(3000, 20_000, 200, 0, 2000, 0, 0));
        Assert.Equal(AbrAction.Increase, d2.Action);
        Assert.Equal(6480, d2.TargetBitrateKbps); // ceil(6000 * 1.08)
        Assert.True(d2.ShouldSendFeedback);
    }

    // ------------------------------------------------------------------
    // Host ↔ weak-network relay ↔ Viewer: AES-256-GCM + ABR joint regression
    // ------------------------------------------------------------------

    private sealed class NullHostInjector : IHostInputInjector
    {
        public bool Inject(ReadOnlySpan<InputEvent> events) => true;
        public void ReleaseAll() { }
        public int HeldInputCount => 0;
        public void Dispose() { }
    }

    [Fact]
    [Trait("Category", "HardwareGpu")]
    public void EndToEnd_EncryptedSession_OverWeakNetworkRelay_ABRDecreaseFloorAndRecover()
    {
        const int width = 640;
        const int height = 360;
        const int fps = 60;
        const int initialKbps = 2000;
        const int minKbps = 1000;
        const int maxKbps = 2000;

        OffscreenCaptureSource? source = new OffscreenCaptureSource(new OffscreenPatternOptions
        {
            Width = width,
            Height = height,
            Fps = fps,
            Bitrate = initialKbps * 1000,
            Codec = HostVideoCodec.H264,
        });
        NativeStreamHost? host = new NativeStreamHost(source, new NullHostInjector(), udpPort: 0);
        WeakNetworkRelay? relay = null;
        NativeStreamViewerClient? client = null;
        try
        {
            host.RegisterSession(SessionId, SessionKey, new HostSessionOptions { SecurityMode = SessionSecurityMode.Aes256Gcm });
            host.Start();
            Assert.True(host.IsHardwareEncoder, "Expected hardware encoder for the ABR regression.");
            Assert.Equal(initialKbps, host.TargetBitrateKbps);

            relay = new WeakNetworkRelay(host.Port);
            client = new NativeStreamViewerClient(
                new IPEndPoint(IPAddress.Loopback, relay.RelayPort), SessionId, SessionKey,
                new ViewerClientOptions
                {
                    Width = width,
                    Height = height,
                    Fps = fps,
                    TargetBitrateKbps = initialKbps,
                    PingIntervalMs = 100,
                    FrameMaxAgeMs = 25.0,
                    SecurityMode = SessionSecurityMode.Aes256Gcm,
                    EnableAbr = true,
                    MinBitrateKbps = minKbps,
                    MaxBitrateKbps = maxKbps,
                    AbrIntervalMs = 100,
                });
            int frames = 0;
            client.OnVideoFrame = (ReadOnlySpan<byte> data, bool isKey, bool isHevc, uint ts, uint frameId) =>
                Interlocked.Increment(ref frames);

            client.Connect(TimeSpan.FromSeconds(10));
            Assert.True(client.Connected);
            Assert.True(client.IsEncrypted);
            Assert.True(client.AbrEnabled);
            Assert.Equal(SessionSecurityMode.Aes256Gcm, client.SecurityMode);
            Assert.Equal(initialKbps, client.CurrentTargetBitrateKbps);
            ViewerStats initialStats = client.GetStats();
            Assert.True(initialStats.IsEncrypted);
            Assert.Equal(initialKbps, initialStats.CurrentTargetBitrateKbps);

            WaitUntil(() => Volatile.Read(ref frames) >= 12, 5000, "Encrypted stream did not deliver initial frames.");
            WaitUntil(() => client.PongsReceived >= 2, 3000, "Pong RTT probing did not start.");

            var trace = new List<string>();
            var totalWatch = Stopwatch.StartNew();
            string Snapshot(string phase) =>
                $"phase={phase} t={totalWatch.ElapsedMilliseconds}ms clientTarget={client.CurrentTargetBitrateKbps} " +
                $"hostTarget={host.TargetBitrateKbps} encoderBps={source.Capturer.Encoder.TargetBitrate} rttMs={F(client.RttMs, "F1")} " +
                $"lossPerMyriad={client.EstimatedLossPerMyriad} frames={client.CompletedFrames} dropped={client.DroppedFrames} " +
                $"recoveredShards={client.RecoveredShards} fb={client.BitrateFeedbackSent} hostFb={host.BitrateFeedbacks} " +
                $"encPkts={relay.EncryptedPacketsSeen} plainPkts={relay.PlaintextPacketsSeen} " +
                $"relayDrop={relay.DroppedHostToClient}/{relay.DroppedClientToHost}";

            // Phase 1 (clean): encrypted baseline, no packet loss and no plaintext datagrams on the relay.
            trace.Add(Snapshot("clean-baseline"));
            Assert.Equal(0, relay.PlaintextPacketsSeen);
            Assert.True(relay.EncryptedPacketsSeen > 0);
            long feedbackBeforeWeak = client.BitrateFeedbackSent;

            // Phase 2 (weak): 4% random loss + 30..65 ms one-way delay (35 ms jitter) both directions.
            relay.SetWeak(true);
            var weakWatch = Stopwatch.StartNew();
            int minClientTarget = client.CurrentTargetBitrateKbps;
            int maxLossDuringWeak = 0;
            bool reachedFloor = false;
            long lastTraceMs = -1000;
            while (weakWatch.ElapsedMilliseconds < 7000)
            {
                Thread.Sleep(50);
                int target = client.CurrentTargetBitrateKbps;
                if (target < minClientTarget)
                    minClientTarget = target;
                if (client.EstimatedLossPerMyriad > maxLossDuringWeak)
                    maxLossDuringWeak = client.EstimatedLossPerMyriad;
                if (weakWatch.ElapsedMilliseconds - lastTraceMs >= 350)
                {
                    lastTraceMs = weakWatch.ElapsedMilliseconds;
                    trace.Add(Snapshot("weak"));
                }
                if (target <= minKbps && host.TargetBitrateKbps <= minKbps)
                {
                    reachedFloor = true;
                    break;
                }
            }
            Assert.True(reachedFloor,
                $"ABR did not decrease to the {minKbps} kbps floor under weak network. minClientTarget={minClientTarget} hostTarget={host.TargetBitrateKbps} trace:\n" +
                string.Join("\n", trace));
            WaitUntil(() => source.Capturer.Encoder.TargetBitrate <= minKbps * 1000, 3000,
                "Hardware encoder actual bitrate did not drop to the requested floor.");
            Assert.Equal(minKbps * 1000, source.Capturer.Encoder.TargetBitrate);
            Assert.True(client.BitrateFeedbackSent > feedbackBeforeWeak);
            Assert.True(host.BitrateFeedbacks > 0);
            Assert.True(host.BitrateApplications > 0);
            Assert.True(host.LastBitrateApplied);
            Assert.Equal(minKbps, client.CurrentTargetBitrateKbps);
            Assert.Equal(minKbps, host.TargetBitrateKbps);
            Assert.True(relay.DroppedHostToClient + relay.DroppedClientToHost > 0, "Weak relay did not drop any datagrams.");
            Assert.True(client.RecoveredShards + client.DroppedFrames > 0,
                $"Weak network produced no observable loss: recovered={client.RecoveredShards} dropped={client.DroppedFrames}");
            Assert.True(maxLossDuringWeak > 0, "EstimatedLossPerMyriad never rose during the weak phase.");
            long weakFeedbackCount = client.BitrateFeedbackSent;
            trace.Add(Snapshot("weak-floor"));

            // Phase 3 (floor protection): stay weak, must hold the floor without feedback spam.
            for (int i = 0; i < 8; i++)
            {
                Thread.Sleep(75);
                Assert.Equal(minKbps, client.CurrentTargetBitrateKbps);
                Assert.Equal(minKbps, host.TargetBitrateKbps);
            }
            Assert.Equal(weakFeedbackCount, client.BitrateFeedbackSent);
            trace.Add(Snapshot("weak-floor-hold"));

            // Still encrypted wire-only traffic: no plaintext fallback under congestion.
            Assert.Equal(0, relay.PlaintextPacketsSeen);

            // Phase 4 (clean): relay restores zero loss / zero added delay; ABR probes back up to Max.
            relay.SetWeak(false);
            var recoverWatch = Stopwatch.StartNew();
            bool recovered = false;
            int maxClientTargetSeen = client.CurrentTargetBitrateKbps;
            lastTraceMs = -1000;
            while (recoverWatch.ElapsedMilliseconds < 20000)
            {
                Thread.Sleep(100);
                int target = client.CurrentTargetBitrateKbps;
                if (target > maxClientTargetSeen)
                    maxClientTargetSeen = target;
                if (recoverWatch.ElapsedMilliseconds - lastTraceMs >= 700)
                {
                    lastTraceMs = recoverWatch.ElapsedMilliseconds;
                    trace.Add(Snapshot("clean-recover"));
                }
                if (target >= maxKbps && host.TargetBitrateKbps >= maxKbps)
                {
                    recovered = true;
                    break;
                }
            }
            Assert.True(recovered,
                $"ABR did not recover to {maxKbps} kbps after the network became clean. maxClientTarget={maxClientTargetSeen} hostTarget={host.TargetBitrateKbps} trace:\n" +
                string.Join("\n", trace));
            WaitUntil(() => source.Capturer.Encoder.TargetBitrate >= maxKbps * 1000, 3000,
                "Hardware encoder actual bitrate did not recover to the requested target.");
            Assert.Equal(maxKbps * 1000, source.Capturer.Encoder.TargetBitrate);
            Assert.Equal(maxKbps, client.CurrentTargetBitrateKbps);
            Assert.Equal(maxKbps, host.TargetBitrateKbps);
            Assert.Equal(0, relay.PlaintextPacketsSeen);
            trace.Add(Snapshot("clean-recovered"));

            // Steady at ceiling: no redundant feedback and encrypted frames keep flowing.
            long fbAtRecovery = client.BitrateFeedbackSent;
            long framesAtRecovery = Volatile.Read(ref frames);
            Thread.Sleep(600);
            Assert.Equal(fbAtRecovery, client.BitrateFeedbackSent);
            Assert.Equal(maxKbps, client.CurrentTargetBitrateKbps);
            Assert.True(Volatile.Read(ref frames) > framesAtRecovery, "Frames stopped flowing after recovery.");
            Assert.True(client.CompletedFrames >= 60, $"Too few completed frames: {client.CompletedFrames}");
            Assert.True(client.KeyframeRequests >= 1 || client.DroppedFrames == 0, "Expected loss to be handled during the weak phase.");

            ViewerStats finalStats = client.GetStats();
            Assert.True(finalStats.IsEncrypted);
            Assert.Equal(maxKbps, finalStats.CurrentTargetBitrateKbps);
            Assert.True(finalStats.CompletedFrames >= 60);

            long relayForwarded = relay.ForwardedHostToClient + relay.ForwardedClientToHost;
            long relayDropped = relay.DroppedHostToClient + relay.DroppedClientToHost;
            double observedDropRate = relayDropped / (double)Math.Max(1, relayDropped + relayForwarded);

            string summary = string.Join("\n", trace);
            _output.WriteLine("ABR + AES-GCM weak-network E2E trace:\n" + summary);
            Metrics.Record("abr.e2e.initialKbps", initialKbps.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.weakFloorKbps", minClientTarget.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.weakMaxLossPerMyriad", maxLossDuringWeak.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.recoveredKbps", maxClientTargetSeen.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.encoderTargetAtFloorBps", (minKbps * 1000).ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.relayDropped", relayDropped.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.relayForwarded", relayForwarded.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.relayObservedDropRate", observedDropRate.ToString("P2", CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.encryptedPacketsSeen", relay.EncryptedPacketsSeen.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.plaintextPacketsSeen", relay.PlaintextPacketsSeen.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.clientFeedbacks", client.BitrateFeedbackSent.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.hostFeedbacks", host.BitrateFeedbacks.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.completedFrames", client.CompletedFrames.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("abr.e2e.trace", string.Join(" | ", trace));
        }
        finally
        {
            try { client?.Dispose(); } catch { }
            try { relay?.Dispose(); } catch { }
            try { host?.Dispose(); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // Programmable weak-network UDP relay: clean <-> (4% loss + 30..65 ms delay) in both directions
    // ------------------------------------------------------------------

    private sealed class WeakNetworkRelay : IDisposable
    {
        private sealed class DelayedDatagram
        {
            public long DueTicks;
            public byte[] Data = Array.Empty<byte>();
            public int Length;
        }

        public const double WeakDropRate = 0.04;
        public const double WeakBaseDelayMs = 30.0;
        public const double WeakJitterMs = 35.0;

        private readonly Socket _downstream; // viewer faces this endpoint
        private readonly Socket _upstream;   // relay faces the host with this socket
        private readonly IPEndPoint _hostEndPoint;
        private readonly Thread _clientToHostThread;
        private readonly Thread _hostToClientThread;
        private readonly Thread _senderThread;
        private readonly object _queueGate = new object();
        private readonly List<DelayedDatagram> _queue = new List<DelayedDatagram>(256);
        private readonly object _rngGate = new object();
        private readonly Random _random = new Random(20261219);
        private readonly ManualResetEventSlim _stop = new ManualResetEventSlim(false);
        private volatile IPEndPoint? _clientEndpoint;
        private int _weak;
        private int _disposed;

        private long _droppedHostToClient;
        private long _droppedClientToHost;
        private long _forwardedHostToClient;
        private long _forwardedClientToHost;
        private long _encryptedPacketsSeen;
        private long _plaintextPacketsSeen;

        public WeakNetworkRelay(int hostPort)
        {
            _hostEndPoint = new IPEndPoint(IPAddress.Loopback, hostPort);

            _downstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _downstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _downstream.ReceiveBufferSize = 512 * 1024;
            _downstream.SendBufferSize = 512 * 1024;
            RelayPort = ((IPEndPoint)_downstream.LocalEndPoint!).Port;

            _upstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _upstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _upstream.ReceiveBufferSize = 512 * 1024;
            _upstream.SendBufferSize = 512 * 1024;

            _clientToHostThread = new Thread(ClientToHostLoop) { IsBackground = true, Name = "NexDesk.Test.WeakRelay.C2H" };
            _hostToClientThread = new Thread(HostToClientLoop) { IsBackground = true, Name = "NexDesk.Test.WeakRelay.H2C" };
            _senderThread = new Thread(SenderLoop) { IsBackground = true, Name = "NexDesk.Test.WeakRelay.Delay" };
            _clientToHostThread.Start();
            _hostToClientThread.Start();
            _senderThread.Start();
        }

        public int RelayPort { get; }
        public bool IsWeak => Volatile.Read(ref _weak) != 0;
        public long DroppedHostToClient => Interlocked.Read(ref _droppedHostToClient);
        public long DroppedClientToHost => Interlocked.Read(ref _droppedClientToHost);
        public long ForwardedHostToClient => Interlocked.Read(ref _forwardedHostToClient);
        public long ForwardedClientToHost => Interlocked.Read(ref _forwardedClientToHost);
        public long EncryptedPacketsSeen => Interlocked.Read(ref _encryptedPacketsSeen);
        public long PlaintextPacketsSeen => Interlocked.Read(ref _plaintextPacketsSeen);

        public void SetWeak(bool weak)
        {
            Volatile.Write(ref _weak, weak ? 1 : 0);
            if (!weak)
                FlushDelayedQueue();
        }

        private double NextRandom()
        {
            lock (_rngGate)
                return _random.NextDouble();
        }

        private void ObserveEncrypted(byte[] buffer, int length)
        {
            if (length >= 5 && (buffer[4] & PacketFlags.Encrypted) != 0)
                Interlocked.Increment(ref _encryptedPacketsSeen);
            else
                Interlocked.Increment(ref _plaintextPacketsSeen);
        }

        private void ClientToHostLoop()
        {
            var buffer = new byte[2048];
            EndPoint remote = new IPEndPoint(IPAddress.Loopback, 0);
            while (!_stop.IsSet)
            {
                int received;
                try
                {
                    received = _downstream.ReceiveFrom(buffer, ref remote);
                }
                catch (SocketException)
                {
                    if (_stop.IsSet) break;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                if (received <= 0)
                    continue;
                var from = (IPEndPoint)remote;
                _clientEndpoint = new IPEndPoint(from.Address, from.Port);
                ObserveEncrypted(buffer, received);
                if (IsWeak && NextRandom() < WeakDropRate)
                {
                    Interlocked.Increment(ref _droppedClientToHost);
                    continue;
                }
                try
                {
                    _upstream.SendTo(buffer, 0, received, SocketFlags.None, _hostEndPoint);
                    Interlocked.Increment(ref _forwardedClientToHost);
                }
                catch (SocketException)
                {
                    // Socket closed during teardown.
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }

        private void HostToClientLoop()
        {
            var buffer = new byte[2048];
            EndPoint remote = new IPEndPoint(IPAddress.Loopback, 0);
            while (!_stop.IsSet)
            {
                int received;
                try
                {
                    received = _upstream.ReceiveFrom(buffer, ref remote);
                }
                catch (SocketException)
                {
                    if (_stop.IsSet) break;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                if (received <= 0)
                    continue;
                ObserveEncrypted(buffer, received);
                IPEndPoint? client = _clientEndpoint;
                if (client is null)
                    continue;

                if (IsWeak)
                {
                    if (NextRandom() < WeakDropRate)
                    {
                        Interlocked.Increment(ref _droppedHostToClient);
                        continue;
                    }
                    // One-way delay = 30 ms base + U(0, 35 ms) jitter: RTT rises by ~47 ms and jitter
                    // reorders shards across the 25 ms frame age budget.
                    double delayMs = WeakBaseDelayMs + NextRandom() * WeakJitterMs;
                    long dueTicks = Stopwatch.GetTimestamp() + (long)(delayMs * Stopwatch.Frequency / 1000.0);
                    var copy = new byte[received];
                    Buffer.BlockCopy(buffer, 0, copy, 0, received);
                    var item = new DelayedDatagram { DueTicks = dueTicks, Data = copy, Length = received };
                    lock (_queueGate)
                    {
                        int index = _queue.Count;
                        while (index > 0 && _queue[index - 1].DueTicks > dueTicks)
                            index--;
                        _queue.Insert(index, item);
                    }
                }
                else
                {
                    try
                    {
                        _downstream.SendTo(buffer, 0, received, SocketFlags.None, client);
                        Interlocked.Increment(ref _forwardedHostToClient);
                    }
                    catch (SocketException)
                    {
                        // Transient send failure.
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                }
            }
        }

        private void SenderLoop()
        {
            while (!_stop.IsSet)
            {
                DelayedDatagram? due = null;
                lock (_queueGate)
                {
                    if (_queue.Count > 0 && _queue[0].DueTicks <= Stopwatch.GetTimestamp())
                    {
                        due = _queue[0];
                        _queue.RemoveAt(0);
                    }
                }
                if (due is not null)
                {
                    IPEndPoint? client = _clientEndpoint;
                    if (client is not null)
                    {
                        try
                        {
                            _downstream.SendTo(due.Data, 0, due.Length, SocketFlags.None, client);
                            Interlocked.Increment(ref _forwardedHostToClient);
                        }
                        catch (SocketException)
                        {
                            // Drop on transient send failure.
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }
                    }
                    continue;
                }
                _stop.Wait(1);
            }
        }

        private void FlushDelayedQueue()
        {
            List<DelayedDatagram>? pending = null;
            lock (_queueGate)
            {
                if (_queue.Count > 0)
                {
                    pending = new List<DelayedDatagram>(_queue);
                    _queue.Clear();
                }
            }
            IPEndPoint? client = _clientEndpoint;
            if (pending is null || client is null)
                return;
            foreach (DelayedDatagram datagram in pending)
            {
                try
                {
                    _downstream.SendTo(datagram.Data, 0, datagram.Length, SocketFlags.None, client);
                    Interlocked.Increment(ref _forwardedHostToClient);
                }
                catch (SocketException)
                {
                    // Best-effort flush on phase switch.
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _stop.Set();
            try { _downstream.Close(); } catch { }
            try { _upstream.Close(); } catch { }
            try { _clientToHostThread.Join(1000); } catch { }
            try { _hostToClientThread.Join(1000); } catch { }
            try { _senderThread.Join(1000); } catch { }
            try { _downstream.Dispose(); } catch { }
            try { _upstream.Dispose(); } catch { }
            _stop.Dispose();
        }
    }
}
