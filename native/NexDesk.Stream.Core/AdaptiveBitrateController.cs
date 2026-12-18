using System;

namespace NexDesk.Stream.Core;

/// <summary>
/// One cumulative telemetry sample fed to <see cref="AdaptiveBitrateController"/>. Frame/shard/
/// underrun counters are cumulative session totals (the controller differences consecutive
/// samples); <see cref="RttUs"/> is the latest measured round-trip time in microseconds
/// (0 = no fresh RTT measurement yet). <see cref="NowMs"/> is a monotonic millisecond clock.
/// </summary>
public readonly struct AbrSample
{
    public long NowMs { get; init; }
    public long RttUs { get; init; }
    public long CompletedFrames { get; init; }
    public long DroppedFrames { get; init; }
    public long TotalVideoShards { get; init; }
    public long RecoveredFecShards { get; init; }
    public long AudioUnderruns { get; init; }
}

/// <summary>Congestion-control action selected by <see cref="AdaptiveBitrateController"/>.</summary>
public enum AbrAction
{
    None = 0,
    Decrease = 1,
    Increase = 2,
}

/// <summary>Tuning knobs for <see cref="AdaptiveBitrateController"/>.</summary>
public sealed class AdaptiveBitrateOptions
{
    public const int DefaultMinBitrateKbps = 1000;
    public const int DefaultMaxBitrateKbps = 20000;
    public const long DefaultDecreaseCooldownMs = 400;
    public const long DefaultStableHoldMs = 1500;
    public const double DefaultDecreaseFactor = 0.72;
    public const double DefaultIncreaseFactor = 1.08;
    public const int DefaultIncreaseMinStepKbps = 250;
    public const double DefaultFecRecoveryDecreaseThreshold = 0.08;
    public const double DefaultFecRecoveryStableThreshold = 0.02;
    public const double DefaultQueueDelayDecreaseMs = 25.0;
    public const double DefaultQueueDelayStableMs = 8.0;
    public const double DefaultFeedbackMinChangeRatio = 0.08;
    public const long DefaultWindowMs = 250;
    public const double DefaultRttSmoothingFactor = 0.25;
    public const long DefaultMinRttAgingIntervalMs = 10000;
    public const double DefaultMinRttAgingFactor = 0.1;

    /// <summary>Lower bitrate floor in kbps (default 1000).</summary>
    public int MinBitrateKbps { get; init; } = DefaultMinBitrateKbps;

    /// <summary>Upper bitrate ceiling in kbps (default 20000).</summary>
    public int MaxBitrateKbps { get; init; } = DefaultMaxBitrateKbps;

    /// <summary>Minimum spacing between congestion-triggered decreases (default 400 ms).</summary>
    public long DecreaseCooldownMs { get; init; } = DefaultDecreaseCooldownMs;

    /// <summary>Continuous clean period required before each additive/multiplicative probe (default 1500 ms).</summary>
    public long StableHoldMs { get; init; } = DefaultStableHoldMs;

    /// <summary>Multiplicative backoff factor on congestion (default 0.72).</summary>
    public double DecreaseFactor { get; init; } = DefaultDecreaseFactor;

    /// <summary>Multiplicative increase factor on stable probing (default 1.08).</summary>
    public double IncreaseFactor { get; init; } = DefaultIncreaseFactor;

    /// <summary>Minimum additive step per probe in kbps (default 250).</summary>
    public int IncreaseMinStepKbps { get; init; } = DefaultIncreaseMinStepKbps;

    /// <summary>FEC recovery ratio above which congestion is declared (default 0.08).</summary>
    public double FecRecoveryDecreaseThreshold { get; init; } = DefaultFecRecoveryDecreaseThreshold;

    /// <summary>FEC recovery ratio that must stay below this for a window to count as stable (default 0.02).</summary>
    public double FecRecoveryStableThreshold { get; init; } = DefaultFecRecoveryStableThreshold;

    /// <summary>Queue delay in ms above which congestion is declared (default 25 ms).</summary>
    public double QueueDelayDecreaseMs { get; init; } = DefaultQueueDelayDecreaseMs;

    /// <summary>Queue delay in ms below which a window counts as stable (default 8 ms).</summary>
    public double QueueDelayStableMs { get; init; } = DefaultQueueDelayStableMs;

    /// <summary>Minimum relative change vs. the last sent bitrate that warrants a new feedback (default 0.08).</summary>
    public double FeedbackMinChangeRatio { get; init; } = DefaultFeedbackMinChangeRatio;

    /// <summary>Length of one statistics accumulation window in ms (default 250 ms).</summary>
    public long WindowMs { get; init; } = DefaultWindowMs;

    /// <summary>EWMA weight of the newest RTT sample (default 0.25).</summary>
    public double RttSmoothingFactor { get; init; } = DefaultRttSmoothingFactor;

    /// <summary>How often the sliding minimum RTT ages upwards to survive route changes (default 10000 ms).</summary>
    public long MinRttAgingIntervalMs { get; init; } = DefaultMinRttAgingIntervalMs;

    /// <summary>Fraction of the queue-delay gap the minimum RTT drifts up by per aging interval (default 0.1).</summary>
    public double MinRttAgingFactor { get; init; } = DefaultMinRttAgingFactor;

    /// <summary>Treat Ch3 audio underruns as congestion evidence (default true).</summary>
    public bool AudioUnderrunsTriggerDecrease { get; init; } = true;

    internal void Validate()
    {
        if (MinBitrateKbps < 1 || MaxBitrateKbps < MinBitrateKbps || MaxBitrateKbps > 100000)
            throw new ArgumentOutOfRangeException(nameof(MinBitrateKbps), "Bitrate bounds must satisfy 1 <= MinBitrateKbps <= MaxBitrateKbps <= 100000.");
        if (DecreaseCooldownMs < 0)
            throw new ArgumentOutOfRangeException(nameof(DecreaseCooldownMs), "DecreaseCooldownMs must not be negative.");
        if (StableHoldMs < 0)
            throw new ArgumentOutOfRangeException(nameof(StableHoldMs), "StableHoldMs must not be negative.");
        if (!(DecreaseFactor > 0.0) || DecreaseFactor >= 1.0)
            throw new ArgumentOutOfRangeException(nameof(DecreaseFactor), "DecreaseFactor must be in (0, 1).");
        if (!(IncreaseFactor > 1.0))
            throw new ArgumentOutOfRangeException(nameof(IncreaseFactor), "IncreaseFactor must be greater than 1.");
        if (IncreaseMinStepKbps < 1)
            throw new ArgumentOutOfRangeException(nameof(IncreaseMinStepKbps), "IncreaseMinStepKbps must be positive.");
        if (!(FecRecoveryDecreaseThreshold > 0.0) || !(FecRecoveryStableThreshold >= 0.0) || FecRecoveryStableThreshold > FecRecoveryDecreaseThreshold)
            throw new ArgumentOutOfRangeException(nameof(FecRecoveryStableThreshold), "FEC thresholds must satisfy 0 <= stable <= decrease.");
        if (!(QueueDelayDecreaseMs > 0.0) || QueueDelayStableMs < 0.0 || QueueDelayStableMs > QueueDelayDecreaseMs)
            throw new ArgumentOutOfRangeException(nameof(QueueDelayStableMs), "Queue delay thresholds must satisfy 0 <= stable <= decrease.");
        if (!(FeedbackMinChangeRatio > 0.0) || FeedbackMinChangeRatio > 1.0)
            throw new ArgumentOutOfRangeException(nameof(FeedbackMinChangeRatio), "FeedbackMinChangeRatio must be in (0, 1].");
        if (WindowMs < 1)
            throw new ArgumentOutOfRangeException(nameof(WindowMs), "WindowMs must be positive.");
        if (!(RttSmoothingFactor > 0.0) || RttSmoothingFactor > 1.0)
            throw new ArgumentOutOfRangeException(nameof(RttSmoothingFactor), "RttSmoothingFactor must be in (0, 1].");
        if (MinRttAgingIntervalMs < 1 || !(MinRttAgingFactor >= 0.0) || MinRttAgingFactor > 1.0)
            throw new ArgumentOutOfRangeException(nameof(MinRttAgingFactor), "Min RTT aging settings are invalid.");
    }
}

/// <summary>Result of one <see cref="AdaptiveBitrateController.Observe"/> call.</summary>
public readonly struct AbrDecision
{
    /// <summary>Current target bitrate after applying this sample's decision, clamped to [Min, Max].</summary>
    public int TargetBitrateKbps { get; init; }

    /// <summary>Last target bitrate recommended to be sent in a BitrateFeedbackMessage.</summary>
    public int LastSuggestedBitrateKbps { get; init; }

    /// <summary>
    /// True when the target changed at least <see cref="AdaptiveBitrateOptions.FeedbackMinChangeRatio"/>
    /// relative to <see cref="LastSuggestedBitrateKbps"/> (before this call) or newly reached a
    /// bitrate bound. Callers send Ch0 BitrateFeedback only when this is true.
    /// </summary>
    public bool ShouldSendFeedback { get; init; }

    public AbrAction Action { get; init; }

    /// <summary>True when this window contained a congestion signal (drop/FEC recovery/queue delay/audio underrun).</summary>
    public bool Congested { get; init; }

    /// <summary>True when this window satisfied all steady-state clean conditions.</summary>
    public bool Stable { get; init; }

    public long SmoothedRttUs { get; init; }
    public long MinRttUs { get; init; }

    /// <summary><c>(SmoothedRttUs - MinRttUs) / 1000.0</c>, clamped at 0.</summary>
    public double QueueDelayMs { get; init; }

    /// <summary>Window FEC recovery ratio: recovered shards / total video shards.</summary>
    public double FecRecoveryRatio { get; init; }

    /// <summary>Estimated window loss rate in per-myriad units (0..10000).</summary>
    public int LossPerMyriad { get; init; }

    public long WindowCompletedFrames { get; init; }
    public long WindowDroppedFrames { get; init; }
    public long WindowTotalShards { get; init; }
    public long WindowRecoveredShards { get; init; }
    public long WindowAudioUnderruns { get; init; }
}

/// <summary>
/// Pure, deterministic AIMD + queue-delay-gradient adaptive bitrate controller (M3 ABR):
/// <list type="bullet">
/// <item>Tracks an EWMA-smoothed RTT and a sliding minimum RTT baseline (with slow aging so a
/// route change that permanently raises RTT does not stay stuck in "congested" forever), deriving
/// <c>QueueDelayMs = (SmoothedRttUs - MinRttUs) / 1000.0</c>.</item>
/// <item>Fast multiplicative backoff (x0.72, clamped &gt;= MinBitrateKbps, default 1000) when the
/// window sees dropped frames, FEC recovery ratio &gt; 8%, queue delay &gt; 25 ms or audio underruns,
/// subject to a 400 ms decrease cooldown.</item>
/// <item>Slow probing recovery (x1.08 or at least +250 kbps, clamped &lt;= MaxBitrateKbps) after
/// 1500 ms of continuous stability (no frame drops, FEC recovery &lt; 2%, queue delay &lt; 8 ms).</item>
/// <item>Feedback hysteresis: a new BitrateFeedbackMessage is only suggested when the target
/// moved at least 8% from the last suggested value or newly hit a bitrate bound.</item>
/// </list>
/// Thread-safe; otherwise free of side effects and I/O so it can be unit-tested deterministically.
/// </summary>
public sealed class AdaptiveBitrateController
{
    private const double RatioEpsilon = 1e-9;

    private readonly object _gate = new object();
    private readonly AdaptiveBitrateOptions _options;

    private int _targetKbps;
    private int _lastSuggestedKbps;

    private bool _hasSample;
    private long _lastSampleMs;
    private long _prevCompletedFrames;
    private long _prevDroppedFrames;
    private long _prevTotalShards;
    private long _prevRecoveredShards;
    private long _prevAudioUnderruns;

    // Current accumulation window.
    private long _windowStartMs;
    private long _winCompletedFrames;
    private long _winDroppedFrames;
    private long _winTotalShards;
    private long _winRecoveredShards;
    private long _winAudioUnderruns;

    // RTT tracking.
    private bool _hasRttBaseline;
    private long _smoothedRttUs;
    private long _minRttUs;
    private long _lastMinRttAgingMs;

    // Cooldown / stability state.
    private bool _hasDecreased;
    private long _lastDecreaseMs;
    private bool _isStable;
    private long _stableSinceMs;
    // Recent real media activity (frames completed or video shards observed). Kept across
    // zero-delta samples inside the same active burst, so redundant telemetry callbacks cannot
    // reset the stability hold, while a genuinely idle stream ages out after one WindowMs.
    private bool _hasMediaActivity;
    private long _lastMediaActivityMs;

    // Cached telemetry for cheap snapshots.
    private double _queueDelayMs;
    private double _fecRecoveryRatio;
    private int _lossPerMyriad;

    public AdaptiveBitrateController(int initialBitrateKbps, AdaptiveBitrateOptions? options = null)
    {
        _options = options ?? new AdaptiveBitrateOptions();
        _options.Validate();
        if (initialBitrateKbps < 0)
            throw new ArgumentOutOfRangeException(nameof(initialBitrateKbps), "Initial bitrate must not be negative.");
        _targetKbps = Math.Clamp(initialBitrateKbps, _options.MinBitrateKbps, _options.MaxBitrateKbps);
        _lastSuggestedKbps = _targetKbps;
    }

    public AdaptiveBitrateOptions Options => _options;
    public int TargetBitrateKbps { get { lock (_gate) return _targetKbps; } }
    public int LastSuggestedBitrateKbps { get { lock (_gate) return _lastSuggestedKbps; } }
    public long SmoothedRttUs { get { lock (_gate) return _smoothedRttUs; } }
    public long MinRttUs { get { lock (_gate) return _minRttUs; } }
    public double QueueDelayMs { get { lock (_gate) return _queueDelayMs; } }
    public double FecRecoveryRatio { get { lock (_gate) return _fecRecoveryRatio; } }
    public int LossPerMyriad { get { lock (_gate) return _lossPerMyriad; } }

    /// <summary>
    /// Feeds one cumulative telemetry sample and returns the deterministic ABR decision.
    /// </summary>
    public AbrDecision Observe(in AbrSample sample)
    {
        lock (_gate)
        {
            long nowMs = sample.NowMs;
            // Monotonic clock guard: an out-of-order/stale sample must never roll back state.
            if (_hasSample && nowMs < _lastSampleMs)
                return BuildStaleSampleDecision();
            _lastSampleMs = nowMs;

            if (!_hasSample)
            {
                _hasSample = true;
                _windowStartMs = nowMs;
                _prevCompletedFrames = sample.CompletedFrames;
                _prevDroppedFrames = sample.DroppedFrames;
                _prevTotalShards = sample.TotalVideoShards;
                _prevRecoveredShards = sample.RecoveredFecShards;
                _prevAudioUnderruns = sample.AudioUnderruns;
            }

            long dCompleted = AdvanceCounter(sample.CompletedFrames, ref _prevCompletedFrames);
            long dDropped = AdvanceCounter(sample.DroppedFrames, ref _prevDroppedFrames);
            long dShards = AdvanceCounter(sample.TotalVideoShards, ref _prevTotalShards);
            long dRecovered = AdvanceCounter(sample.RecoveredFecShards, ref _prevRecoveredShards);
            long dUnderruns = AdvanceCounter(sample.AudioUnderruns, ref _prevAudioUnderruns);

            _winCompletedFrames += dCompleted;
            _winDroppedFrames += dDropped;
            _winTotalShards += dShards;
            _winRecoveredShards += dRecovered;
            _winAudioUnderruns += dUnderruns;

            UpdateRtt(sample.RttUs, nowMs);

            double queueDelayMs = _hasRttBaseline ? Math.Max(0.0, (_smoothedRttUs - _minRttUs) / 1000.0) : 0.0;
            long windowCompleted = _winCompletedFrames;
            long windowDropped = _winDroppedFrames;
            long windowShards = _winTotalShards;
            long windowRecovered = _winRecoveredShards;
            long windowUnderruns = _winAudioUnderruns;
            double fecRatio = windowShards > 0 ? (double)windowRecovered / windowShards : 0.0;
            int lossPerMyriad = ComputeLossPerMyriad(windowRecovered, windowShards, windowDropped, windowCompleted);

            _queueDelayMs = queueDelayMs;
            _fecRecoveryRatio = fecRatio;
            _lossPerMyriad = lossPerMyriad;

            bool dropSignal = windowDropped > 0;
            bool fecSignal = fecRatio > _options.FecRecoveryDecreaseThreshold;
            bool queueSignal = queueDelayMs > _options.QueueDelayDecreaseMs;
            bool audioSignal = _options.AudioUnderrunsTriggerDecrease && windowUnderruns > 0;
            bool congested = dropSignal || fecSignal || queueSignal || audioSignal;

            bool stable = !congested
                && windowDropped == 0
                && fecRatio < _options.FecRecoveryStableThreshold
                && queueDelayMs < _options.QueueDelayStableMs
                && (!_options.AudioUnderrunsTriggerDecrease || windowUnderruns == 0);

            // Only real media activity with a valid RTT baseline advances the stability hold and
            // allows probing upward; long idle stretches (no frames or RTT stuck at 0) keep the
            // target unchanged and never emit redundant feedback.
            if (dCompleted > 0 || dShards > 0)
            {
                _hasMediaActivity = true;
                _lastMediaActivityMs = nowMs;
            }
            bool recentMediaActivity = _hasMediaActivity && nowMs - _lastMediaActivityMs <= _options.WindowMs;
            bool windowHasMediaActivity = windowCompleted > 0 || windowShards > 0;
            bool hasMediaActivity = windowHasMediaActivity || recentMediaActivity;
            bool probeEligible = stable && hasMediaActivity && _hasRttBaseline;

            AbrAction action = AbrAction.None;
            bool resetWindow = false;

            if (congested)
            {
                _isStable = false;
                bool cooldownElapsed = !_hasDecreased || nowMs - _lastDecreaseMs >= _options.DecreaseCooldownMs;
                if (cooldownElapsed)
                {
                    _hasDecreased = true;
                    _lastDecreaseMs = nowMs;
                    if (_targetKbps > _options.MinBitrateKbps)
                    {
                        // Epsilon absorbs binary floating-point noise (e.g. 8000 * 0.72 = 5759.999999999999).
                        int reduced = (int)Math.Floor(_targetKbps * _options.DecreaseFactor + 1e-6);
                        reduced = Math.Max(_options.MinBitrateKbps, Math.Min(_targetKbps, reduced));
                        if (reduced < _targetKbps)
                        {
                            _targetKbps = reduced;
                            action = AbrAction.Decrease;
                            resetWindow = true;
                        }
                    }
                }
            }
            else if (stable)
            {
                if (!probeEligible)
                {
                    _isStable = false;
                }
                else if (!_isStable)
                {
                    _isStable = true;
                    _stableSinceMs = nowMs;
                }
                else if (nowMs - _stableSinceMs >= _options.StableHoldMs)
                {
                    _stableSinceMs = nowMs;
                    if (_targetKbps < _options.MaxBitrateKbps)
                    {
                        // Epsilon keeps exact products integral (e.g. 8000 * 1.08 = 8640, not 8641).
                        int grew = (int)Math.Ceiling(_targetKbps * _options.IncreaseFactor - 1e-6);
                        grew = Math.Max(grew, _targetKbps + _options.IncreaseMinStepKbps);
                        grew = Math.Min(_options.MaxBitrateKbps, grew);
                        if (grew > _targetKbps)
                        {
                            _targetKbps = grew;
                            action = AbrAction.Increase;
                        }
                    }
                    resetWindow = true;
                }
            }
            else
            {
                _isStable = false;
            }

            if (!resetWindow && nowMs - _windowStartMs >= _options.WindowMs)
                resetWindow = true;
            if (resetWindow)
                ResetWindow(nowMs);

            bool shouldSend = false;
            int lastSuggestedBefore = _lastSuggestedKbps;
            bool atMin = _targetKbps <= _options.MinBitrateKbps;
            bool atMax = _targetKbps >= _options.MaxBitrateKbps;
            bool newlyAtBound = (atMin && lastSuggestedBefore != _targetKbps) || (atMax && lastSuggestedBefore != _targetKbps);
            double changeRatio = lastSuggestedBefore > 0
                ? Math.Abs(_targetKbps - lastSuggestedBefore) / (double)lastSuggestedBefore
                : 1.0;
            if (changeRatio + RatioEpsilon >= _options.FeedbackMinChangeRatio || newlyAtBound)
            {
                shouldSend = true;
                _lastSuggestedKbps = _targetKbps;
            }

            return new AbrDecision
            {
                TargetBitrateKbps = _targetKbps,
                LastSuggestedBitrateKbps = _lastSuggestedKbps,
                ShouldSendFeedback = shouldSend,
                Action = action,
                Congested = congested,
                Stable = stable,
                SmoothedRttUs = _hasRttBaseline ? _smoothedRttUs : 0,
                MinRttUs = _hasRttBaseline ? _minRttUs : 0,
                QueueDelayMs = queueDelayMs,
                FecRecoveryRatio = fecRatio,
                LossPerMyriad = lossPerMyriad,
                WindowCompletedFrames = windowCompleted,
                WindowDroppedFrames = windowDropped,
                WindowTotalShards = windowShards,
                WindowRecoveredShards = windowRecovered,
                WindowAudioUnderruns = windowUnderruns,
            };
        }
    }

    /// <summary>
    /// Synchronizes the controller with a bitrate that was sent manually (not by ABR), e.g. a HUD
    /// or CLI BitrateFeedback, so the next automatic probe builds on it and the stability hold
    /// restarts. The value is clamped to [MinBitrateKbps, MaxBitrateKbps].
    /// </summary>
    public void SynchronizeTarget(int bitrateKbps)
    {
        lock (_gate)
        {
            int clamped = Math.Clamp(bitrateKbps, _options.MinBitrateKbps, _options.MaxBitrateKbps);
            _targetKbps = clamped;
            _lastSuggestedKbps = clamped;
            _isStable = false;
        }
    }

    private void UpdateRtt(long rttUs, long nowMs)
    {
        if (rttUs <= 0)
            return;
        if (!_hasRttBaseline)
        {
            _hasRttBaseline = true;
            _smoothedRttUs = rttUs;
            _minRttUs = rttUs;
            _lastMinRttAgingMs = nowMs;
            return;
        }

        double alpha = _options.RttSmoothingFactor;
        long smoothed = (long)Math.Round(_smoothedRttUs * (1.0 - alpha) + rttUs * alpha);
        if (smoothed < 1)
            smoothed = 1;
        _smoothedRttUs = smoothed;

        if (rttUs < _minRttUs)
            _minRttUs = rttUs;

        if (_options.MinRttAgingIntervalMs > 0 && nowMs - _lastMinRttAgingMs >= _options.MinRttAgingIntervalMs)
        {
            _lastMinRttAgingMs = nowMs;
            if (_smoothedRttUs > _minRttUs)
            {
                long step = (long)Math.Round((_smoothedRttUs - _minRttUs) * _options.MinRttAgingFactor);
                if (step < 1)
                    step = 1;
                _minRttUs = Math.Min(_smoothedRttUs, _minRttUs + step);
            }
        }
    }

    private void ResetWindow(long nowMs)
    {
        _windowStartMs = nowMs;
        _winCompletedFrames = 0;
        _winDroppedFrames = 0;
        _winTotalShards = 0;
        _winRecoveredShards = 0;
        _winAudioUnderruns = 0;
    }

    // A stale/out-of-order cumulative counter is never treated as a fresh reset total (which would
    // amplify it into fake load); it contributes a zero increment and keeps the previous baseline.
    private static long AdvanceCounter(long current, ref long previous)
    {
        if (current < previous)
            return 0;
        long delta = current - previous;
        previous = current;
        return delta;
    }

    private AbrDecision BuildStaleSampleDecision()
        => new AbrDecision
        {
            TargetBitrateKbps = _targetKbps,
            LastSuggestedBitrateKbps = _lastSuggestedKbps,
            ShouldSendFeedback = false,
            Action = AbrAction.None,
            Congested = false,
            Stable = false,
            SmoothedRttUs = _hasRttBaseline ? _smoothedRttUs : 0,
            MinRttUs = _hasRttBaseline ? _minRttUs : 0,
            QueueDelayMs = _queueDelayMs,
            FecRecoveryRatio = _fecRecoveryRatio,
            LossPerMyriad = _lossPerMyriad,
            WindowCompletedFrames = _winCompletedFrames,
            WindowDroppedFrames = _winDroppedFrames,
            WindowTotalShards = _winTotalShards,
            WindowRecoveredShards = _winRecoveredShards,
            WindowAudioUnderruns = _winAudioUnderruns,
        };

    private static int ComputeLossPerMyriad(long recovered, long shards, long dropped, long completed)
    {
        double loss = shards > 0 ? (double)recovered / shards : 0.0;
        long frames = completed + dropped;
        if (dropped > 0 && frames > 0)
        {
            double frameLoss = (double)dropped / frames;
            if (frameLoss > loss)
                loss = frameLoss;
        }
        if (double.IsNaN(loss) || loss < 0.0)
            loss = 0.0;
        if (loss > 1.0)
            loss = 1.0;
        return (int)Math.Round(loss * 10000.0);
    }
}
