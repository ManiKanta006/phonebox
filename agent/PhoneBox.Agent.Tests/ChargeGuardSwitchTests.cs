using Microsoft.Extensions.Logging;
using PhoneBox.Agent;
using Xunit;

/// <summary>The charge guard's desktop test switch and its recovery of a supply it still tracks as off.</summary>
// ChargeGuard's battery report is one for the process: the tests that check it run one at a time
[Collection("Charge guard report")]
public sealed class ChargeGuardSwitchTests
{
    [Fact]
    public async Task AQueuedTestDoesNotSwitchASupplyTheSettingsReplaced()
    {
        await using var f = new ChargeRecoveryFixture();
        f.Configure("switch.a", enabled: true);
        var first = f.Guard.Switch(f.Settings, "off");
        await f.OffEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = f.Guard.Switch(f.Settings, "off"); // asked for switch.a, waits behind the first switch
        f.Configure("switch.b", enabled: true);
        f.ReleaseOff.TrySetResult();
        Assert.Null(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(await queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["off:switch.a"], f.Calls);
        Assert.True(f.Power("switch.b"));
    }

    [Fact]
    public async Task ATestOnForAnotherSupplyDoesNotHideTheTrackedOffSupply()
    {
        // No battery report reaches the guard in this test, so only the "lost the phone" rule can switch power back on.
        await using var f = new ChargeRecoveryFixture(gateOff: false);
        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "off"));
        f.Configure("switch.b", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "on"));
        f.Configure("switch.a", enabled: true);
        await f.Check();
        Assert.True(f.Power("switch.a"));
        Assert.Equal(["off:switch.a", "on:switch.b", "on:switch.a"], f.Calls);
    }

    [Fact]
    public async Task ARepeatedFailureIsLoggedOnceUntilASwitchWorks()
    {
        var log = new Warnings();
        await using var f = new ChargeRecoveryFixture(gateOff: false, log);
        f.Configure("", enabled: true); // battery care is on, but no switch entity is set
        for (var pass = 0; pass < 3; pass++) Assert.NotNull(await f.Guard.Switch(f.Settings, "off"));
        Assert.Equal("charge guard: power off failed: no Home Assistant switch set", Assert.Single(log.Lines));

        Assert.NotNull(await f.Guard.Switch(f.Settings, "on")); // another failure is news
        Assert.Equal(2, log.Lines.Count);

        f.Configure("switch.a", enabled: true);
        Assert.Null(await f.Guard.Switch(f.Settings, "on"));
        f.Configure("", enabled: true);
        Assert.NotNull(await f.Guard.Switch(f.Settings, "on")); // and so is the same one after a switch that worked
        Assert.Equal(3, log.Lines.Count);
    }

    private sealed class Warnings : ILogger<ChargeGuard>
    {
        public readonly List<string> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) lock (Lines) Lines.Add(formatter(state, exception));
        }
    }
}
