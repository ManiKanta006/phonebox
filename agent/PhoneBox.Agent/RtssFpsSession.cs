namespace PhoneBox.Agent;

public enum RtssSessionState
{
    Idle,
    Measuring,
    Paused,
}

/// <summary>Compact status summary exposed on /api/info.</summary>
public sealed record RtssInfoSnapshot(
    string Status,
    string Message,
    string State,
    double? Fps,
    string? App);

/// <summary>Full in-memory RTSS snapshot sent to the Games widget in /api/state.</summary>
public sealed record RtssSnapshot(
    string Status,
    string Message,
    string State,
    double? Fps,
    double? FrameTimeMs,
    double? Avg,
    double? Low1,
    double? Low01,
    double? Max,
    string? App,
    uint? ProcessId,
    int Samples,
    double MeasuredSec,
    IReadOnlyList<double> Hist,
    long UpdatedAt);

/// <summary>
/// In-memory FPS measurement session for the Games widget's RTSS source (#1779).
/// Keeps a rolling 60-second chart history and computes average, 1% low, 0.1% low, and max
/// strictly over measured stretches (paused and idle intervals are excluded).
/// </summary>
internal sealed class RtssFpsSession(Func<uint, bool>? isRunning = null)
{
    internal const int HistoryLength = 60;
    internal const int MaxMeasuredSamples = 36_000; // 10 hours at 1 Hz

    private readonly Func<uint, bool> _isRunning = isRunning ?? IsRunning;
    private readonly Lock _lock = new();
    private readonly List<double> _measured = [];
    private readonly Queue<double> _hist = new(HistoryLength);

    private RtssStatus _status = RtssStatus.NotInstalled;
    private RtssSessionState _state = RtssSessionState.Idle;
    private double? _fps;
    private double? _frameTimeMs;
    private string? _app;
    private uint? _pid;
    private string? _sessionApp;
    private uint? _sessionPid;
    private uint? _lastTime1Ms;
    private double _measuredSec;
    private long _updatedAt;

    public void Record(RtssReading reading, double elapsedSec = 1.0, long? nowMs = null)
    {
        lock (_lock)
        {
            var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // A game that only stopped drawing (a loading screen, Alt+Tab) and one that was closed look the same in RTSS's
            // memory, where an old entry can stay behind: whether the measured game's process still runs tells them apart.
            var gameRuns = reading.Status is RtssStatus.NoGame or RtssStatus.GameNotDetected
                && _sessionPid is { } pid && _isRunning(pid);
            if (gameRuns) reading = reading with { Status = RtssStatus.GameNotDetected };
            _status = reading.Status;
            _updatedAt = now;

            if (reading.Status == RtssStatus.Ok && reading.Fps is { } fps && double.IsFinite(fps) && fps > 0)
            {
                // Switching to a different game/process resets the previous game's session cleanly.
                var hadSessionGame = _sessionPid is not null || !string.IsNullOrEmpty(_sessionApp);
                var sameGame = reading.ProcessId == _sessionPid
                    && string.Equals(reading.App, _sessionApp, StringComparison.OrdinalIgnoreCase);
                if (hadSessionGame && !sameGame)
                    ResetSession(clearApp: true);

                var duplicate = reading.Time1Ms is { } t1
                    && _lastTime1Ms is { } prev
                    && t1 == prev
                    && reading.ProcessId == _sessionPid;

                _sessionApp = reading.App;
                _sessionPid = reading.ProcessId;
                _app = reading.App;
                _pid = reading.ProcessId;
                _fps = fps;
                _frameTimeMs = reading.FrameTimeMs ?? Math.Round(1000.0 / fps, 1);

                // Never count the exact same dwTime1 reading twice across polls.
                if (duplicate) return;
                if (reading.Time1Ms is { } freshT1) _lastTime1Ms = freshT1;

                // Keep the 60-second chart moving with live samples while not paused.
                if (_state != RtssSessionState.Paused)
                {
                    if (_hist.Count >= HistoryLength) _hist.Dequeue();
                    _hist.Enqueue(fps);
                }

                // Only measured stretches contribute to Avg / 1% low / 0.1% low / Max / MeasuredSec.
                if (_state == RtssSessionState.Measuring)
                {
                    if (_measured.Count >= MaxMeasuredSamples) _measured.RemoveAt(0);
                    _measured.Add(fps);
                    if (elapsedSec > 0 && double.IsFinite(elapsedSec))
                        _measuredSec += elapsedSec;
                }
            }
            else
            {
                // Keep accumulated session stats (avg / lows / max / hist / measuredSec) and the retained game
                // label until the user taps New or a different actively drawing (Ok) process starts.
                // Never overwrite _app/_pid with a non-drawing process so stats stay paired with their game.
                _fps = null;
                _frameTimeMs = null;
                if (_state == RtssSessionState.Measuring && !gameRuns) // it goes on by itself once the game draws again
                    _state = RtssSessionState.Idle;
                var hasSession = _sessionPid is not null || !string.IsNullOrEmpty(_sessionApp);
                if (reading.Status == RtssStatus.GameNotDetected)
                {
                    if (hasSession)
                    {
                        _app = _sessionApp;
                        _pid = _sessionPid;
                    }
                    else
                    {
                        _app = reading.App;
                        _pid = reading.ProcessId;
                    }
                }
                else
                {
                    _app = null;
                    _pid = null;
                }
            }
        }
    }

    public RtssSnapshot Measure()
    {
        lock (_lock)
        {
            _state = RtssSessionState.Measuring;
            return BuildSnapshot();
        }
    }

    public RtssSnapshot Pause()
    {
        lock (_lock)
        {
            if (_state == RtssSessionState.Measuring)
                _state = RtssSessionState.Paused;
            return BuildSnapshot();
        }
    }

    public RtssSnapshot New()
    {
        lock (_lock)
        {
            ResetSession(clearApp: false);
            return BuildSnapshot();
        }
    }

    public RtssSnapshot Deactivate()
    {
        lock (_lock)
        {
            if (_state == RtssSessionState.Measuring)
                _state = RtssSessionState.Idle;
            return BuildSnapshot();
        }
    }

    private void ResetSession(bool clearApp)
    {
        _measured.Clear();
        _hist.Clear();
        _measuredSec = 0;
        _state = RtssSessionState.Idle;
        _fps = null;
        _frameTimeMs = null;
        _lastTime1Ms = null;
        if (clearApp)
        {
            _app = null;
            _pid = null;
            _sessionApp = null;
            _sessionPid = null;
        }
    }

    public RtssSnapshot Snapshot()
    {
        lock (_lock) return BuildSnapshot();
    }

    public RtssInfoSnapshot Info()
    {
        lock (_lock)
        {
            return new RtssInfoSnapshot(
                RtssSensors.Code(_status),
                RtssSensors.Message(_status),
                StateCode(_state),
                _fps,
                _app);
        }
    }

    private RtssSnapshot BuildSnapshot()
    {
        var (avg, low1, low01, max) = ComputeStats(_measured);
        return new RtssSnapshot(
            Status: RtssSensors.Code(_status),
            Message: RtssSensors.Message(_status),
            State: StateCode(_state),
            Fps: _fps,
            FrameTimeMs: _frameTimeMs,
            Avg: avg,
            Low1: low1,
            Low01: low01,
            Max: max,
            App: _app,
            ProcessId: _pid,
            Samples: _measured.Count,
            MeasuredSec: Math.Round(_measuredSec, 1),
            Hist: [.. _hist],
            UpdatedAt: _updatedAt);
    }

    private static bool IsRunning(uint pid)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById((int)pid); return true; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
    }

    private static string StateCode(RtssSessionState state) => state switch
    {
        RtssSessionState.Measuring => "measuring",
        RtssSessionState.Paused => "paused",
        _ => "idle",
    };

    internal static (double? Avg, double? Low1, double? Low01, double? Max) ComputeStats(IReadOnlyList<double> samples)
    {
        if (samples.Count == 0) return (null, null, null, null);
        var sorted = samples.Where(v => double.IsFinite(v) && v > 0).Order().ToArray();
        if (sorted.Length == 0) return (null, null, null, null);

        var avg = Math.Round(sorted.Average(), 1);
        var max = Math.Round(sorted[^1], 1);

        var n1 = Math.Max(1, (int)Math.Ceiling(sorted.Length * 0.01));
        double sum1 = 0;
        for (var i = 0; i < n1; i++) sum1 += sorted[i];
        var low1 = Math.Round(sum1 / n1, 1);

        var n01 = Math.Max(1, (int)Math.Ceiling(sorted.Length * 0.001));
        double sum01 = 0;
        for (var i = 0; i < n01; i++) sum01 += sorted[i];
        var low01 = Math.Round(sum01 / n01, 1);

        return (avg, low1, low01, max);
    }
}

/// <summary>
/// Background monitor that reads RTSS shared memory once a second ONLY while an enabled page has
/// a Games widget configured with <c>source: "rtss"</c> and a panel is actively reading state.
/// </summary>
public sealed class RtssMonitor(ConfigStore config, SystemMonitor systemMonitor) : BackgroundService
{
    private readonly RtssFpsSession _session = new();

    public static bool WidgetShown(AgentConfig cfg) =>
        cfg.Widgets(enabledPagesOnly: true).Any(w => w.Type == "games" && w.Str("source") == "rtss");

    public static string ActiveSource(AgentConfig cfg) => WidgetShown(cfg) ? "rtss" : "collector";

    public RtssSnapshot Snapshot() => _session.Snapshot();

    public RtssInfoSnapshot Info() => _session.Info();

    public RtssSnapshot Measure() => WidgetShown(config.Get()) ? _session.Measure() : _session.Snapshot();

    public RtssSnapshot Pause() => _session.Pause();

    public RtssSnapshot New() => _session.New();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            _session.Record(new RtssReading(RtssStatus.NotInstalled), 0);
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var shown = WidgetShown(config.Get());
                if (!shown)
                {
                    _session.Deactivate();
                }
                else if (systemMonitor.PanelReading)
                {
                    _session.Record(RtssSensors.Read(), 1.0);
                }
            }
            catch
            {
                // keep loop alive
            }

            try
            {
                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }
}

