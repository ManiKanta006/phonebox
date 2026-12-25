using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// RivaTuner Statistics Server shared memory (RTSSSharedMemoryV2) parsing, in-memory FPS session math,
/// and enabled-page demand gating (#1779).
/// </summary>
public sealed class RtssSensorsTests
{
    private const int Header = RtssSensors.HeaderLength;
    private const int EntrySize = RtssSensors.MinAppEntrySize;

    private sealed record App(uint Pid, string Name, uint Time0 = 0, uint Time1 = 0, uint Frames = 0, uint Flags = 0);

    private static byte[] Memory(params App[] apps) => Memory(RtssSensors.Signature, 0x00020014, apps);

    private static byte[] Memory(uint signature, uint version, params App[] apps)
    {
        var mem = new byte[Header + apps.Length * EntrySize];
        BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(0), signature);
        BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(4), version);
        BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(8), EntrySize);
        BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(12), Header);
        BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(16), (uint)apps.Length);
        for (var i = 0; i < apps.Length; i++)
        {
            var o = Header + i * EntrySize;
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(o), apps[i].Pid);
            Encoding.ASCII.GetBytes(apps[i].Name).CopyTo(mem, o + 4);
            var data = o + 4 + RtssSensors.NameLength;
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(data), apps[i].Flags);
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(data + 4), apps[i].Time0);
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(data + 8), apps[i].Time1);
            BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(data + 12), apps[i].Frames);
        }
        return mem;
    }

    [Fact]
    public void BinaryFixtureParsesActiveGameFps()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "rtss-v2-sample.bin");
        var bytes = File.ReadAllBytes(path);
        var reading = RtssSensors.Parse(bytes);

        Assert.Equal(RtssStatus.Ok, reading.Status);
        Assert.Equal("game.exe", reading.App);
        Assert.Equal(5678u, reading.ProcessId);
        Assert.Equal(120.0, reading.Fps);
        Assert.Equal(8.3, reading.FrameTimeMs);
    }

    [Fact]
    public void SelectsMostRecentActiveDrawingApp()
    {
        var mem = Memory(
            new App(100, @"C:\Games\Old.exe", Time0: 1000, Time1: 2000, Frames: 60),
            new App(200, @"C:\Games\New.exe", Time0: 5000, Time1: 6000, Frames: 144));

        var reading = RtssSensors.Parse(mem);
        Assert.Equal(RtssStatus.Ok, reading.Status);
        Assert.Equal("New.exe", reading.App);
        Assert.Equal(200u, reading.ProcessId);
        Assert.Equal(144.0, reading.Fps);
    }

    [Fact]
    public void ActiveAppWithoutFramesReportsGameNotDetected()
    {
        var mem = Memory(new App(300, @"C:\Games\NoFrames.exe", Time0: 1000, Time1: 1000, Frames: 0));
        var reading = RtssSensors.Parse(mem);

        Assert.Equal(RtssStatus.GameNotDetected, reading.Status);
        Assert.Equal("Game not detected", RtssSensors.Message(reading.Status));
        Assert.Equal("NoFrames.exe", reading.App);
        Assert.Null(reading.Fps);
    }

    [Fact]
    public void EmptyAppArrayReportsNoGame()
    {
        var mem = Memory(new App(0, ""));
        var reading = RtssSensors.Parse(mem);

        Assert.Equal(RtssStatus.NoGame, reading.Status);
        Assert.Equal("No game", RtssSensors.Message(reading.Status));
        Assert.Null(reading.Fps);
    }

    [Theory]
    [InlineData(0xDEADu, 0x00020014u)]                  // RTSS shutting down
    [InlineData(RtssSensors.Signature, 0x00010000u)]    // v1 layout
    [InlineData(RtssSensors.Signature, 0x00030000u)]    // future major version
    public void UnknownOrClosingMemoryReportsNotRunning(uint signature, uint version)
    {
        var mem = Memory(signature, version, new App(1, @"C:\Games\Test.exe", 0, 1000, 60));
        var reading = RtssSensors.Parse(mem);

        Assert.Equal(RtssStatus.NotRunning, reading.Status);
    }

    [Fact]
    public void MinorVersionOfSameLayoutIsRead()
    {
        var mem = Memory(RtssSensors.Signature, 0x00020015, new App(42, "/games/test", 100, 1100, 90));
        var reading = RtssSensors.Parse(mem);

        Assert.Equal(RtssStatus.Ok, reading.Status);
        Assert.Equal("test", reading.App);
        Assert.Equal(90.0, reading.Fps);
    }

    [Fact]
    public void HeaderLengthAndTruncatedBufferChecks()
    {
        var mem = Memory(new App(1, "a.exe", 0, 1000, 60), new App(2, "b.exe", 0, 1000, 120));
        Assert.Equal(mem.Length, RtssSensors.Length(mem.AsSpan(0, Header)));
        Assert.Null(RtssSensors.Length(mem.AsSpan(0, RtssSensors.MinHeaderLength - 1)));
        Assert.Equal(RtssStatus.NotRunning, RtssSensors.Parse(mem.AsSpan(0, mem.Length - 1)).Status);
        Assert.Equal(RtssStatus.NotRunning, RtssSensors.Parse(mem.AsSpan(0, 10)).Status);
    }

    [Theory]
    [InlineData(8, 100u)]             // entrySize too small
    [InlineData(12, 8u)]              // arrOffset inside header
    [InlineData(16, 1025u)]           // arrSize too large
    public void ImplausibleHeaderIsRejected(int field, uint value)
    {
        var mem = Memory(new App(1, "a.exe", 0, 1000, 60));
        BinaryPrimitives.WriteUInt32LittleEndian(mem.AsSpan(field), value);
        Assert.Null(RtssSensors.Length(mem));
        Assert.Equal(RtssStatus.NotRunning, RtssSensors.Parse(mem).Status);
    }

    [Fact]
    public void SessionExcludesPausedAndIdleIntervalsFromMeasuredStats()
    {
        var session = new RtssFpsSession();

        // Idle sample: updates live FPS and chart, NOT measured stats.
        session.Record(new RtssReading(RtssStatus.Ok, 10, "game.exe", 1), 1.0, 1000);
        var idleSnap = session.Snapshot();
        Assert.Equal("idle", idleSnap.State);
        Assert.Equal(0, idleSnap.Samples);
        Assert.Null(idleSnap.Avg);
        Assert.Single(idleSnap.Hist);

        // Start measuring: record 100 samples of 100 FPS.
        Assert.Equal("measuring", session.Measure().State);
        for (var i = 0; i < 100; i++)
            session.Record(new RtssReading(RtssStatus.Ok, 100, "game.exe", 1), 1.0, 2000 + i * 1000);

        // Pause: extreme low/high FPS during pause MUST NOT affect stats or measuredSec or chart.
        Assert.Equal("paused", session.Pause().State);
        session.Record(new RtssReading(RtssStatus.Ok, 5, "game.exe", 1), 1.0, 200_000);
        session.Record(new RtssReading(RtssStatus.Ok, 999, "game.exe", 1), 1.0, 201_000);

        var pausedSnap = session.Snapshot();
        Assert.Equal(100, pausedSnap.Samples);
        Assert.Equal(100.0, pausedSnap.MeasuredSec);
        Assert.Equal(100.0, pausedSnap.Avg);
        Assert.Equal(100.0, pausedSnap.Low1);
        Assert.Equal(100.0, pausedSnap.Low01);
        Assert.Equal(100.0, pausedSnap.Max);

        // Resume measuring: add 10 samples at 50 FPS -> now measured stats reflect 100@100 + 10@50.
        session.Measure();
        for (var i = 0; i < 10; i++)
            session.Record(new RtssReading(RtssStatus.Ok, 50, "game.exe", 1), 1.0, 300_000 + i * 1000);

        var resumedSnap = session.Snapshot();
        Assert.Equal(110, resumedSnap.Samples);
        Assert.Equal(110.0, resumedSnap.MeasuredSec);
        Assert.Equal(Math.Round((100.0 * 100 + 10.0 * 50) / 110.0, 1), resumedSnap.Avg);
        Assert.Equal(50.0, resumedSnap.Low1);
        Assert.Equal(50.0, resumedSnap.Low01);
        Assert.Equal(100.0, resumedSnap.Max);

        // New resets session cleanly.
        var reset = session.New();
        Assert.Equal("idle", reset.State);
        Assert.Equal(0, reset.Samples);
        Assert.Equal(0.0, reset.MeasuredSec);
        Assert.Empty(reset.Hist);
        Assert.Null(reset.Avg);
    }

    [Fact]
    public void SessionHistoryIsCappedAt60Seconds()
    {
        var session = new RtssFpsSession();
        for (var i = 1; i <= 75; i++)
            session.Record(new RtssReading(RtssStatus.Ok, i, "game.exe", 1), 1.0, i * 1000);

        var snap = session.Snapshot();
        Assert.Equal(RtssFpsSession.HistoryLength, snap.Hist.Count);
        Assert.Equal(16.0, snap.Hist[0]);
        Assert.Equal(75.0, snap.Hist[^1]);
    }

    [Fact]
    public void DemandGatingOnlyActivatesForEnabledGamesWidgetWithRtssSource()
    {
        var options = new Dictionary<string, JsonElement>();
        var cfg = new AgentConfig
        {
            Pages =
            [
                new PageConfig
                {
                    Id = "p1",
                    Title = "Main",
                    Enabled = true,
                    Widgets = [new WidgetConfig { Id = "w1", Type = "games", Options = options }],
                },
            ],
        };
        Assert.False(RtssMonitor.WidgetShown(cfg));
        Assert.Equal("collector", RtssMonitor.ActiveSource(cfg));

        cfg.Pages[0].Enabled = false;
        options["source"] = JsonSerializer.SerializeToElement("rtss");
        Assert.False(RtssMonitor.WidgetShown(cfg));
        Assert.Equal("collector", RtssMonitor.ActiveSource(cfg));

        cfg.Pages[0].Enabled = true;
        Assert.True(RtssMonitor.WidgetShown(cfg));
        Assert.Equal("rtss", RtssMonitor.ActiveSource(cfg));
    }

    [Theory]
    [InlineData(false)] // measuring -> no_game
    [InlineData(true)]  // paused -> no_game
    public void GameClosingResetsAllSessionValuesAndStateToIdle(bool pauseFirst)
    {
        var session = new RtssFpsSession();
        session.Measure();
        session.Record(new RtssReading(RtssStatus.Ok, 120, "Bioshock2HD.exe", 1111), 1.0, 1000);
        session.Record(new RtssReading(RtssStatus.Ok, 140, "Bioshock2HD.exe", 1111), 1.0, 2000);
        if (pauseFirst) session.Pause();

        session.Record(new RtssReading(RtssStatus.NoGame), 1.0, 3000);
        var snap = session.Snapshot();

        Assert.Equal("no_game", snap.Status);
        Assert.Equal("idle", snap.State);
        Assert.Null(snap.Fps);
        Assert.Null(snap.FrameTimeMs);
        Assert.Null(snap.Avg);
        Assert.Null(snap.Low1);
        Assert.Null(snap.Low01);
        Assert.Null(snap.Max);
        Assert.Null(snap.App);
        Assert.Null(snap.ProcessId);
        Assert.Equal(0, snap.Samples);
        Assert.Equal(0.0, snap.MeasuredSec);
        Assert.Empty(snap.Hist);
    }

    [Fact]
    public void SwitchingToDifferentGameResetsPreviousSessionValues()
    {
        var session = new RtssFpsSession();
        session.Measure();
        session.Record(new RtssReading(RtssStatus.Ok, 200, "GameA.exe", 1001), 1.0, 1000);
        session.Record(new RtssReading(RtssStatus.Ok, 220, "GameA.exe", 1001), 1.0, 2000);

        session.Record(new RtssReading(RtssStatus.Ok, 60, "GameB.exe", 2002), 1.0, 3000);
        var snap = session.Snapshot();

        Assert.Equal("ok", snap.Status);
        Assert.Equal("idle", snap.State);
        Assert.Equal("GameB.exe", snap.App);
        Assert.Equal(2002u, snap.ProcessId);
        Assert.Equal(60.0, snap.Fps);
        Assert.Equal(0, snap.Samples);
        Assert.Equal(0.0, snap.MeasuredSec);
        Assert.Null(snap.Avg);
        Assert.Single(snap.Hist);
        Assert.Equal(60.0, snap.Hist[0]);
    }

    [Fact]
    public void BriefGameNotDetectedDoesNotFlickerResetUntilGracePeriodExpires()
    {
        var session = new RtssFpsSession();
        session.Measure();
        session.Record(new RtssReading(RtssStatus.Ok, 100, "GameA.exe", 1001), 1.0, 1000);

        // Dropped frame 500 ms later: keep measured session intact.
        session.Record(new RtssReading(RtssStatus.GameNotDetected, App: "GameA.exe", ProcessId: 1001), 1.0, 1500);
        var mid = session.Snapshot();
        Assert.Equal("measuring", mid.State);
        Assert.Equal(1, mid.Samples);
        Assert.Single(mid.Hist);

        // Still missing after grace period (2000 ms): reset cleanly.
        session.Record(new RtssReading(RtssStatus.GameNotDetected, App: "GameA.exe", ProcessId: 1001), 1.0, 3600);
        var after = session.Snapshot();
        Assert.Equal("idle", after.State);
        Assert.Equal(0, after.Samples);
        Assert.Empty(after.Hist);
        Assert.Null(after.App);
        Assert.Null(after.ProcessId);
    }
}

