using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

[CollectionDefinition("Charge guard report", DisableParallelization = true)]
public sealed class ChargeGuardReportCollection;

// ChargeGuard's battery report is one for the process: the tests that check it run one at a time
[Collection("Charge guard report")]
public sealed class ChargeRecoveryTests
{
    private static bool Recovering(ChargeGuard g) =>
        (bool)typeof(ChargeGuard).GetField("_recovering", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(g)!;

    private static async Task Until(Func<bool> ok)
    {
        for (var i = 0; i < 200 && !ok(); i++) await Task.Delay(25);
        Assert.True(ok());
    }

    [Fact]
    public async Task APowerLeftOffByTheLastRunIsSwitchedOnAtTheNextStart()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        Assert.True(f.OffNoted);
        // the agent crashed here: a new run, on the same settings folder
        var next = f.NewGuard();
        await next.StartAsync(CancellationToken.None);
        await Until(() => f.Power("switch.a") && !f.OffNoted); // the plug is on before the guard reads Home Assistant's answer
        Assert.Equal(["off:switch.a", "on:switch.a"], f.Calls);
        await next.StopAsync(CancellationToken.None);
        Assert.Equal(2, f.Calls.Length); // nothing more at the stop: it is on
    }

    [Fact]
    public async Task AStopSwitchesThePowerBackOn()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        await f.Guard.StopAsync(CancellationToken.None);
        Assert.True(f.Power("switch.a"));
        Assert.False(f.OffNoted);
    }

    [Fact]
    public async Task TheRestoreGoesToThePlugThatWasSwitchedOffAndNeverToAnother()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        f.Configure("switch.b", enabled: false); // care off and another plug chosen, then a restart
        var next = f.NewGuard();
        await next.StartAsync(CancellationToken.None);
        await Until(() => f.Power("switch.a"));
        await next.StopAsync(CancellationToken.None);
        Assert.Equal(["off:switch.a", "on:switch.a"], f.Calls); // switch.b was never touched
    }

    [Fact]
    public async Task APlugBatteryCareDidNotSwitchOffIsNeverTouched()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        var next = f.NewGuard();
        await next.StartAsync(CancellationToken.None);
        await Task.Delay(300);
        await next.StopAsync(CancellationToken.None);
        await f.Guard.StopAsync(CancellationToken.None);
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task AStopThatCannotSwitchItOnKeepsTheNoteForTheNextStart()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        var stopping = f.NewGuard(stopLimit: TimeSpan.FromSeconds(4));
        f.FailNextOn();
        var started = Environment.TickCount64;
        await stopping.StopAsync(CancellationToken.None); // the plug answers 500
        Assert.True(Environment.TickCount64 - started < 6_000);
        Assert.False(f.Power("switch.a"));
        Assert.True(f.OffNoted);
        var next = f.NewGuard();
        await next.StartAsync(CancellationToken.None);
        await Until(() => f.Power("switch.a") && !f.OffNoted);
        await next.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AStopWhoseOnOutlastsTheLimitReturnsInTimeAndKeepsTheNote()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        var stopping = f.NewGuard(stopLimit: TimeSpan.FromMilliseconds(500));
        f.HoldOn = true; // Home Assistant takes its time to answer
        var started = Environment.TickCount64;
        await stopping.StopAsync(CancellationToken.None);
        Assert.InRange(Environment.TickCount64 - started, 0, 3_000);
        Assert.True(f.OffNoted); // the next start switches it on, unless the late answer says it is on
        // the late restore still holds the gate, so nothing switches meanwhile; it lets go once the answer came
        var gate = (SemaphoreSlim)typeof(ChargeGuard).GetField("_switchGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(stopping)!;
        Assert.Equal(0, gate.CurrentCount);
        f.ReleaseOn.TrySetResult();
        await Until(() => gate.CurrentCount == 1);
        Assert.False(f.OffNoted); // the answer said on: the note goes
    }

    [Fact]
    public async Task AStartRestoreThatFailsIsAskedAgainAtTheNextCheckWhateverTheBatterySays()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        var next = f.NewGuard();
        f.FailNextOn();
        await next.StartAsync(CancellationToken.None);
        await Until(() => f.Calls.Length == 2); // the start asked, and the plug said no
        await Until(() => Recovering(next));      // and the start is done with it
        var report = typeof(ChargeGuard).GetField("_report", BindingFlags.NonPublic | BindingFlags.Static)!;
        try
        {
            // a fresh reading between the levels, unplugged: nothing battery care would act on by itself
            ChargeGuard.Report(60, plugged: false, temp: null);
            await f.CheckOf(next);
            Assert.True(f.Power("switch.a"));
            Assert.False(f.OffNoted);
            Assert.Equal(["off:switch.a", "on:switch.a", "on:switch.a"], f.Calls);
        }
        finally
        {
            report.SetValue(null, null);
            await next.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AnOnAfterAFailedStartRestoreEndsTheRecovery_ALaterOffIsANewOne()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        var next = f.NewGuard();
        f.FailNextOn();
        await next.StartAsync(CancellationToken.None);
        await Until(() => f.Calls.Length == 2);
        await Until(() => Recovering(next));
        Assert.Null(await next.Switch(f.Settings, "on"));  // a test from the settings: on
        Assert.Null(await next.Switch(f.Settings, "off")); // and off again: battery care's own off now
        var report = typeof(ChargeGuard).GetField("_report", BindingFlags.NonPublic | BindingFlags.Static)!;
        try
        {
            ChargeGuard.Report(60, plugged: false, temp: null);
            await f.CheckOf(next);
            Assert.False(f.Power("switch.a")); // not taken for the last run's: left off
            Assert.Equal("off:switch.a", f.Calls[^1]);
        }
        finally
        {
            report.SetValue(null, null);
            await next.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ANoteThatCanNotBeReadAtTheStartIsRestoredOnceItCan_BeforeBatteryCare()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        f.Configure("switch.b", enabled: true); // another plug chosen since
        var note = Path.Combine(f.Dir, "config.json.charge-off.json");
        var next = f.NewGuard();
        var report = typeof(ChargeGuard).GetField("_report", BindingFlags.NonPublic | BindingFlags.Static)!;
        try
        {
            using (File.Open(note, FileMode.Open, FileAccess.Read, FileShare.None)) // held: unreadable at the start
            {
                if (!OperatingSystem.IsWindows()) return; // a lock that reads fail exists only there
                await next.StartAsync(CancellationToken.None);
                await Until(() => Recovering(next));
                ChargeGuard.Report(10, plugged: false, temp: null); // low: battery care alone would switch switch.b on
                await f.CheckOf(next); // still held: nothing at all, on no plug
                Assert.Equal(["off:switch.a"], f.Calls);
            }
            await f.CheckOf(next); // readable now: the one that was switched off, before battery care
            Assert.True(f.Power("switch.a"));
            Assert.False(f.OffNoted);
            Assert.Equal(["off:switch.a", "on:switch.a"], f.Calls);
        }
        finally
        {
            report.SetValue(null, null);
            await next.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AnOffTestWhileTheNoteIsHeldIsRefused_TheNoteIsNeverReplaced()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        f.Configure("switch.b", enabled: true);
        var note = Path.Combine(f.Dir, "config.json.charge-off.json");
        var before = File.ReadAllText(note);
        using (File.Open(note, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            if (!OperatingSystem.IsWindows()) return; // a lock that reads fail exists only there
            Assert.Contains("can't be read now", await f.NewGuard().Switch(f.Settings, "off")); // after a restart: only the note knows
        }
        Assert.Equal(["off:switch.a"], f.Calls);
        Assert.Equal(before, File.ReadAllText(note)); // still switch.a's
    }

    [Fact]
    public async Task ANoteThatNamesNoSwitchIsTakenAsDamaged()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        // the right server, but no entity: it could never be switched on, and battery care would wait for it for good
        File.WriteAllText(Path.Combine(f.Dir, "config.json.charge-off.json"),
            JsonSerializer.Serialize(new { Method = "ha", Entity = (string?)null, Url = f.Endpoint, OnShortcut = (string?)null }));
        var next = f.NewGuard();
        await next.StartAsync(CancellationToken.None);
        await Until(() => !f.OffNoted);
        Assert.False(Recovering(next)); // battery care is not held up by it
        await next.StopAsync(CancellationToken.None);
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task ADamagedNoteIsRemovedAndBatteryCareGoesOn()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        File.WriteAllText(Path.Combine(f.Dir, "config.json.charge-off.json"), "{not json");
        var next = f.NewGuard();
        await next.StartAsync(CancellationToken.None);
        await Until(() => !f.OffNoted);
        Assert.False(Recovering(next));
        await next.StopAsync(CancellationToken.None);
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task ANoteWhoseServerChangedIsGivenUpWithoutSendingAnything()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        await using var other = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        f.Configure("switch.a", enabled: true, endpoint: other.Endpoint, token: "other-only");
        var next = f.NewGuard();
        await next.StartAsync(CancellationToken.None);
        await Until(() => !f.OffNoted);
        await next.StopAsync(CancellationToken.None);
        Assert.Equal(["off:switch.a"], f.Calls); // the old server got nothing, and no empty credential
        Assert.Empty(other.Calls);
    }

    [Fact]
    public async Task AFailedNoteMeansNoOff()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Directory.CreateDirectory(Path.Combine(f.Dir, "config.json.charge-off.json.tmp")); // the note can't be written
        Assert.Contains("not switched off", await f.Guard.Switch(f.Settings, "off"));
        Assert.Empty(f.Calls);
    }

    [Theory]
    [InlineData("", "no Home Assistant switch set")]
    [InlineData("switch.a", null)]
    public async Task DisablingRecoversOnlyWhenOffWasSubmitted(string entity, string? expectedError)
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure(entity, enabled: true);
        Assert.Equal(expectedError, await f.Guard.Switch(f.Settings, "off"));
        f.Configure(entity, enabled: false);
        await f.Check();
        var status = JsonSerializer.SerializeToElement(f.Guard.Status());
        Assert.Equal(expectedError is null ? "on" : null, status.GetProperty("power").GetString());
        Assert.Equal(expectedError, status.GetProperty("error").GetString());
        Assert.Equal(expectedError is null ? ["off:switch.a", "on:switch.a"] : [], f.Calls);
    }

    [Fact]
    public async Task DisablingAfterASettingsChangeRestoresTheOriginalPlug()
    {
        await using var f = new ChargeRecoveryFixture();
        f.Configure("switch.a", enabled: true);
        var off = f.Guard.Switch(f.Settings, "off");
        await f.OffEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        f.Configure("switch.b", enabled: false);
        f.ReleaseOff.TrySetResult();
        Assert.Null(await off.WaitAsync(TimeSpan.FromSeconds(5)));
        await f.Check();
        Assert.True(f.Power("switch.a"));
        Assert.Equal(["off:switch.a", "on:switch.a"], f.Calls);
    }

    [Fact]
    public async Task RecoveryUsesTheOriginalServerAndCredential()
    {
        await using var origin = new ChargeRecoveryFixture(gateOff: false);
        await using var replacement = new ChargeRecoveryFixture(gateOff: false);
        origin.Configure("switch.a", enabled: true);
        Assert.Null(await origin.Guard.Switch(origin.Settings, "off"));
        origin.Configure("switch.a", enabled: false, endpoint: replacement.Endpoint, token: "replacement-only");
        await origin.Check();
        Assert.True(origin.Power("switch.a"));
        Assert.Empty(replacement.Calls);
        Assert.Equal(["Bearer fixture-only", "Bearer fixture-only"], origin.Authorizations);
    }

    [Fact]
    public async Task AFailedRestoreStaysPendingAndBlocksAnotherOffTarget()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        f.Configure("switch.b", enabled: true);
        f.FailNextOn();
        Assert.NotNull(await f.Guard.Switch(f.Settings, "off"));
        Assert.False(f.Power("switch.a"));
        Assert.True(f.Power("switch.b"));
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        Assert.True(f.Power("switch.a"));
        Assert.False(f.Power("switch.b"));
        f.Configure("switch.b", enabled: false);
        await f.Check();
        Assert.True(f.Power("switch.b"));
    }

    [Fact]
    public async Task ARejectedLocalAddressDoesNotInventAnOffTarget()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true, endpoint: "invalid");
        Assert.NotNull(await f.Guard.Switch(f.Settings, "off"));
        Assert.Empty(f.Calls);
        f.Configure("switch.b", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        Assert.Equal(["off:switch.b"], f.Calls);
    }

    [Fact]
    public async Task AnAmbiguousOffResponseStillRequiresRecovery()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false) { FailOffResponse = true };
        f.Configure("switch.a", enabled: true);
        Assert.NotNull(await f.Guard.Switch(f.Settings, "off"));
        f.Configure("switch.b", enabled: false);
        await f.Check();
        Assert.True(f.Power("switch.a"));
        Assert.Equal(["off:switch.a", "on:switch.a"], f.Calls);
    }

    [Fact]
    public async Task AQueuedCheckRecoversTheOffWhoseResponseCompletesAfterReplacement()
    {
        await using var f = new ChargeRecoveryFixture();
        f.Configure("switch.a", enabled: true);
        var off = f.Guard.Switch(f.Settings, "off");
        await f.OffEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        f.Configure("switch.b", enabled: false);
        var check = f.Check();
        f.ReleaseOff.TrySetResult();
        Assert.Null(await off.WaitAsync(TimeSpan.FromSeconds(5)));
        await check;
        Assert.True(f.Power("switch.a"));
        Assert.Equal(["off:switch.a", "on:switch.a"], f.Calls);
    }

    [Fact]
    public async Task ConcurrentOffTargetsRecoverTheOldSupplyBeforeTakingAnother()
    {
        await using var f = new ChargeRecoveryFixture();
        f.Configure("switch.a", enabled: true);
        var first = f.Guard.Switch(f.Settings, "off");
        await f.OffEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        f.Configure("switch.b", enabled: true);
        var second = f.Guard.Switch(f.Settings, "off");
        f.ReleaseOff.TrySetResult();
        Assert.Null(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(f.Power("switch.a"));
        Assert.False(f.Power("switch.b"));
        Assert.Equal(["off:switch.a", "on:switch.a", "off:switch.b"], f.Calls);
    }

    [Fact]
    public async Task RotatedCredentialsCanRestoreTheSameSupply()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        f.Configure("switch.a", enabled: false, token: "rotated-fixture-only");
        await f.Check();
        Assert.True(f.Power("switch.a"));
        Assert.Equal("Bearer rotated-fixture-only", f.Authorizations.Last());
        var before = f.Calls.Length;
        await f.Check();
        Assert.Equal(before, f.Calls.Length);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RemovingTheConnectionTokenDoesNotLeaveTheOwnedSupplyOff(bool enabled, bool manual)
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false) { RequiredAuthorization = "Bearer fixture-only" };
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        Assert.False(f.Power("switch.a"));

        f.Configure("switch.a", enabled, token: "");
        if (manual) Assert.Null(await f.Guard.Switch(f.Settings, "on"));
        else await f.Check();

        Assert.Equal(["off:switch.a", "on:switch.a"], f.Calls);
        Assert.True(f.Power("switch.a"));
        Assert.Equal(["Bearer fixture-only", "Bearer fixture-only"], f.Authorizations);
    }

    [Theory]
    [InlineData(60_000, null, null)]
    [InlineData(60_000, "off", "on")]
    [InlineData(0, null, "off")]
    [InlineData(-60_000, "off", null)]
    [InlineData(-600_000, null, "off")]
    [InlineData(-600_001, "off", "on")]
    public void AReportFromBeforeAClockRollbackCannotDisableTheSupply(long offset, string? last, string? expected)
    {
        const long now = 2_000_000;
        var c = new ChargeConfig { Min = 50, Max = 80 };
        var reading = new PhoneBatteryReport(95, true, null, now + offset);
        Assert.Equal(expected, ChargeGuard.Decide(c, reading, now, last, now - 10_000));
    }

    [Fact]
    public async Task RecoveryDoesNotCarryTheOldSupplyStateIntoTheReplacement()
    {
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        f.Configure("switch.b", enabled: false);
        await f.Check();
        f.Configure("switch.b", enabled: true);
        var status = JsonSerializer.SerializeToElement(f.Guard.Status());
        const long now = 1_000_000_000;
        Assert.Equal("on", ChargeGuard.Decide(f.Settings, new PhoneBatteryReport(10, false, null, now),
            now, status.GetProperty("power").GetString(), now));
    }
}

// The fake applies off(A), then holds its response until the settings replacement is complete.
// Only the production guard/config/HTTP path runs; no phone reports or user services are modified.
public sealed class ChargeRecoveryFixture : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-charge-recovery-" + Guid.NewGuid().ToString("N"));
    private readonly HttpListener _server = TestPorts.Listen();
    private readonly ConfigStore _store;
    private readonly Task _serve;
    private readonly Dictionary<string, bool> _power = new() { ["switch.a"] = true, ["switch.b"] = true };
    private readonly List<string> _calls = [];
    private readonly List<string> _authorizations = [];
    private int _failOn;
    public volatile bool FailOffResponse;
    public string? RequiredAuthorization { get; init; }
    private readonly System.Threading.Timer _pushTimer;
    private readonly PushStore _push;
    private readonly List<ChargeGuard> _more = [];

    /// <summary>Another agent run on the same settings folder: a restart.</summary>
    public ChargeGuard NewGuard(TimeSpan? stopLimit = null)
    {
        var g = new ChargeGuard(_store, new HomeAssistant(_store, NullLogger<HomeAssistant>.Instance), _push, _audio, NullLogger<ChargeGuard>.Instance)
        { StopRestoreLimit = stopLimit ?? TimeSpan.FromSeconds(4) };
        _more.Add(g);
        return g;
    }

    public bool OffNoted => File.Exists(Path.Combine(_dir, "config.json.charge-off.json"));
    public string Dir => _dir;
    public volatile bool HoldOn;
    public readonly TaskCompletionSource ReleaseOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AudioControl _audio = new();
    public readonly TaskCompletionSource OffEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource ReleaseOff = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ChargeGuard Guard { get; }
    public string Endpoint => _server.Prefixes.Single().TrimEnd('/');
    public ChargeConfig Settings => _store.Get().Charge;
    public string[] Calls { get { lock (_calls) return _calls.ToArray(); } }
    public string[] Authorizations { get { lock (_authorizations) return _authorizations.ToArray(); } }
    public bool Power(string id) { lock (_power) return _power.GetValueOrDefault(id, true); }
    public void FailNextOn() => Interlocked.Exchange(ref _failOn, 1);

    public ChargeRecoveryFixture(bool gateOff = true, ILogger<ChargeGuard>? log = null)
    {
        Directory.CreateDirectory(_dir);
        _store = new ConfigStore(Path.Combine(_dir, "config.json"));
        var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "data.json"));
        _push = push;
        _pushTimer = (System.Threading.Timer)typeof(PushStore).GetField("_saveTimer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(push)!;
        Guard = new ChargeGuard(_store, new HomeAssistant(_store, NullLogger<HomeAssistant>.Instance), push, _audio, log ?? NullLogger<ChargeGuard>.Instance);
        if (!gateOff) ReleaseOff.TrySetResult();
        _serve = Serve();
    }

    public void Configure(string entity, bool enabled, string? endpoint = null, string token = "fixture-only")
    {
        var error = _store.Save(JsonSerializer.Serialize(new {
            homeAssistant = new { url = endpoint ?? Endpoint, token },
            charge = new { enabled, method = "ha", entity },
        }));
        if (error is not null) throw new Exception(error);
    }

    /// <param name="shortcuts">The keys, as JSON.</param>
    public void ConfigureShortcuts(string shortcuts, string on, string off)
    {
        // written as the file, like an older version left it: Save refuses a battery care key that acts on the computer
        var json = "{\"shortcuts\":" + shortcuts + ",\"charge\":" + JsonSerializer.Serialize(new { enabled = true, method = "shortcuts", onShortcut = on, offShortcut = off }) + "}";
        File.WriteAllText(Path.Combine(_dir, "config.json"), json);
    }

    public Task Check() => CheckOf(Guard);

    public Task CheckOf(ChargeGuard guard) => ((Task)typeof(ChargeGuard).GetMethod("Check", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(guard, null)!)
        .WaitAsync(TimeSpan.FromSeconds(8));

    private async Task Serve()
    {
        while (_server.IsListening)
        {
            HttpListenerContext context;
            try { context = await _server.GetContextAsync(); }
            catch (HttpListenerException) { return; }
            catch (ObjectDisposedException) { return; }
            using var reader = new StreamReader(context.Request.InputStream);
            using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
            var id = body.RootElement.GetProperty("entity_id").GetString()!;
            var on = context.Request.Url!.AbsolutePath.EndsWith("turn_on", StringComparison.Ordinal);
            lock (_calls) _calls.Add((on ? "on:" : "off:") + id);
            var authorization = context.Request.Headers["Authorization"] ?? "";
            lock (_authorizations) _authorizations.Add(authorization);
            if (RequiredAuthorization is { } required && authorization != required)
            {
                context.Response.StatusCode = 401;
                context.Response.Close();
                continue;
            }
            var fail = on && Volatile.Read(ref _failOn) > 0;
            if (fail) Interlocked.Decrement(ref _failOn);
            if (!fail) lock (_power) _power[id] = on;
            if (!on) { OffEntered.TrySetResult(); await ReleaseOff.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
            if (on && HoldOn) { try { await ReleaseOn.Task.WaitAsync(TimeSpan.FromSeconds(8)); } catch (TimeoutException) { } }
            context.Response.StatusCode = fail || (!on && FailOffResponse) ? 500 : 200;
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("[]"));
            context.Response.Close();
        }
    }

    public async ValueTask DisposeAsync()
    {
        ReleaseOff.TrySetResult();
        ReleaseOn.TrySetResult();
        _server.Close();
        await _serve.WaitAsync(TimeSpan.FromSeconds(5));
        await _pushTimer.DisposeAsync();
        Guard.Dispose();
        foreach (var g in _more) g.Dispose();
        Directory.Delete(_dir, recursive: true);
    }
}
