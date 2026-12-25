using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>The Codex reading from a session log of the test's own, never the real ~/.codex.</summary>
public sealed class CodexQuotaTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-codex-").FullName;
    private readonly string _homes = Directory.CreateTempSubdirectory("phonebox-codex-homes-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_homes, recursive: true); } catch (IOException) { }
    }

    private QuotaMonitor Agent() => new(NullLogger<QuotaMonitor>.Instance) { CodexSessionsRoot = _root };

    private static string Reading(int percent) =>
        """{"timestamp":"2026-11-16T10:00:00Z","type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":"""
        + percent + ""","window_minutes":300,"resets_at":4102444800},"secondary":{"used_percent":3,"window_minutes":10080,"resets_at":4102444800}}}}""";

    private string Log(params string[] lines)
    {
        var dir = Path.Combine(_root, "2026", "11", "16");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "rollout-2026-11-16T10-00-00-test.jsonl");
        File.WriteAllText(path, string.Join("\n", lines));
        return path;
    }

    private static string EnterpriseReading =>
        """{"timestamp":"2026-11-16T10:00:00Z","type":"event_msg","payload":{"type":"token_count","rate_limits":{"individual_limit":{"unit":"credits","limit":"35.00","used":"0.35","remaining_percent":99,"resets_at":4102444800}}}}""";

    [Fact]
    public void AnEnterpriseIndividualLimitShowsAsAMonthlyLimit()
    {
        Log("{\"type\":\"session_meta\"}", EnterpriseReading + "\n");
        var agent = Agent();
        agent.CodexTick();
        Assert.Null(Codex(agent).Error);
        Assert.Equal("Monthly", Codex(agent).Limits[0].Label);
        Assert.Equal(1, Codex(agent).Limits[0].Percent);
    }

    [Fact]
    public void AnIndividualLimitJoinsTheSessionWindows()
    {
        Log("{\"type\":\"session_meta\"}", Reading(12),
            """{"timestamp":"2026-11-16T10:01:00Z","type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":12,"window_minutes":300,"resets_at":4102444800},"individual_limit":{"remaining_percent":60,"resets_at":4102444800}}}}""" + "\n");
        var agent = Agent();
        agent.CodexTick();
        Assert.Null(Codex(agent).Error);
        Assert.Equal(2, Codex(agent).Limits.Count);
        Assert.Equal("Monthly", Codex(agent).Limits[1].Label);
        Assert.Equal(40, Codex(agent).Limits[1].Percent);
    }

    private static QuotaProvider Codex(QuotaMonitor agent) => Assert.Single(agent.Snapshot(), p => p.Id == "codex");

    [Fact]
    public void ACompleteLastReadingIsUsed()
    {
        Log("{\"type\":\"session_meta\"}", Reading(12) + "\n");
        var agent = Agent();
        agent.CodexTick();
        Assert.Null(Codex(agent).Error);
        Assert.Equal(12, Codex(agent).Limits[0].Percent);
    }

    [Fact]
    public void ALastLineCutOffMidWriteFallsBackToTheReadingBeforeIt()
    {
        // Codex was stopped, or PhoneBox read the file, while the newest reading was half written
        var torn = Reading(55);
        Log("{\"type\":\"session_meta\"}", Reading(12), torn[..(torn.Length / 2 + 40)]);
        var agent = Agent();
        agent.CodexTick();
        Assert.Null(Codex(agent).Error);
        Assert.Equal(12, Codex(agent).Limits[0].Percent);
    }

    [Fact]
    public async Task LiveQuotaOverridesLocalQuotaAndRetainsSessionDetails()
    {
        Log(Reading(12), """{"type":"turn_context","payload":{"model":"test-model","effort":"medium"}}""");
        var agent = Agent();
        agent.CodexTick();
        var live = new QuotaProvider("codex", "Codex", "Plus", [new("5-hour", 82, null, 18000, "warning")], null, 1000, null, Source: "codex-app-server");
        await agent.RefreshCodexOnceAsync(() => "fake", (_, _) => Task.FromResult(live), default);
        var result = agent.CodexSnapshot(1001)!;
        Assert.Equal(82, result.Limits[0].Percent);
        Assert.Equal("test-model", result.Codex!.Model);
        var external = live with { Source = "codexbar", Limits = [new("5-hour", 90, null, 18000, "warning")] };
        Assert.Equal(90, agent.CodexSnapshot(1001, external)!.Limits[0].Percent);
        Assert.Equal("test-model", agent.CodexSnapshot(1001, external)!.Codex!.Model);
        Assert.Equal(82, agent.CodexSnapshot(1001, external with { Error = "failed" })!.Limits[0].Percent);
        Assert.Equal(82, agent.CodexSnapshot(1001, external with { UpdatedAt = -600000 })!.Limits[0].Percent);
        await agent.RefreshCodexOnceAsync(() => "fake", (_, _) => throw new IOException("offline"), default);
        Assert.Equal(12, agent.CodexSnapshot(1002)!.Limits[0].Percent);
        Assert.Contains("local session snapshot", agent.CodexSnapshot(1002)!.Error);
        Assert.Equal("test-model", agent.CodexSnapshot(1002)!.Codex!.Model);
        Assert.Null(agent.CodexSnapshot(1002, external)!.Error);
        await agent.RefreshCodexOnceAsync(() => null, (_, _) => throw new Exception("must not run"), default);
        Assert.Equal(12, agent.CodexSnapshot(1003)!.Limits[0].Percent);
        Assert.Contains("not installed", agent.CodexSnapshot(1003)!.Error);
    }

    /// <summary>A Codex home of the test's own with a recorded reading, as an extra profile.</summary>
    private string Home(string name, int? percent)
    {
        var home = Path.Combine(_homes, name);
        var dir = Path.Combine(home, "sessions", "2026", "11", "16");
        Directory.CreateDirectory(dir);
        if (percent is { } p) File.WriteAllText(Path.Combine(dir, "rollout-2026-11-16T10-00-00-test.jsonl"), Reading(p) + "\n");
        return home;
    }

    [Fact]
    public void ExtraCodexHomesGetACardEachAndAMissingOneSaysSoOnItsOwn()
    {
        Log(Reading(12) + "\n");
        var agent = Agent();
        ClaudeCredentialDir[] homes =
        [
            new() { Label = "work", Dir = Home("work", 42) },
            new() { Label = "typo", Dir = Path.Combine(_homes, "missing") },
        ];
        agent.CodexTick();
        agent.ExtraCodexTick(homes);

        var cards = agent.Snapshot();
        Assert.Equal(12, Codex(agent).Limits.Single(l => l.Label == "5-hour").Percent); // the default card reads ~/.codex's as before
        Assert.Null(Codex(agent).Error);
        var work = Assert.Single(cards, p => p.Id == "codex@work" && p.Name == "Codex · work");
        Assert.Equal(42, work.Limits.Single(l => l.Label == "5-hour").Percent);
        var typo = Assert.Single(cards, p => p.Id == "codex@typo");
        Assert.NotNull(typo.Error);
        Assert.Empty(typo.Limits); // never another profile's reading
        Assert.DoesNotContain(_homes, JsonSerializer.Serialize(cards));

        agent.ExtraCodexTick([]);
        Assert.DoesNotContain(agent.Snapshot(), p => p.Id.StartsWith("codex@"));
    }

    [Fact]
    public async Task TheLiveLookupOfAnExtraHomeRunsWithItsOwnCodexHomeAndFailsOnItsOwnCard()
    {
        Log(Reading(12) + "\n");
        var agent = Agent();
        var workHome = Home("work", null);
        var brokenHome = Home("broken", null);
        agent.CodexTick();
        agent.ExtraCodexTick([new() { Label = "work", Dir = workHome }, new() { Label = "broken", Dir = brokenHome }]);
        var before = Environment.GetEnvironmentVariable("CODEX_HOME");
        var asked = new List<string?>();
        Task<QuotaProvider> Read(System.Diagnostics.ProcessStartInfo start, CancellationToken ct)
        {
            var home = start.Environment["CODEX_HOME"];
            asked.Add(home);
            if (home != workHome) throw new IOException("signed out");
            return Task.FromResult(new QuotaProvider("codex", "Codex", "Pro", [new("5-hour", 82, null, 18000, "warning")], null,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, Source: "codex-app-server"));
        }

        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000, default);
        Assert.Equal([workHome, brokenHome], asked);
        Assert.Equal(before, Environment.GetEnvironmentVariable("CODEX_HOME")); // set for the child process only

        var cards = agent.Snapshot();
        Assert.Equal(82, Assert.Single(cards, p => p.Id == "codex@work").Limits.Single().Percent);
        var broken = Assert.Single(cards, p => p.Id == "codex@broken");
        Assert.Contains("Live Codex quota unavailable", broken.Error);
        Assert.Empty(broken.Limits); // neither work's live reading nor the default one stands in
        Assert.Equal(12, Codex(agent).Limits.Single(l => l.Label == "5-hour").Percent);
        Assert.Null(Codex(agent).Error); // and the default card doesn't carry another profile's failure

        // each home keeps its own schedule: neither is asked again before the 3-minute interval, then both are due
        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000 + 60_000, default);
        Assert.Equal(2, asked.Count);
        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000 + QuotaMonitor.CodexLiveBackoffMs(1), default);
        Assert.Equal(2, asked.Count);
        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000 + QuotaMonitor.CodexLiveIntervalMs, default);
        Assert.Equal([workHome, brokenHome, workHome, brokenHome], asked);
        // a refresh from the phone re-reads every home at once, back-off or not
        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000 + QuotaMonitor.CodexLiveIntervalMs, default, woken: true);
        Assert.Equal([workHome, brokenHome, workHome, brokenHome, workHome, brokenHome], asked);

        // a home removed after a good reading doesn't keep showing that reading
        Directory.Delete(workHome, true);
        agent.ExtraCodexTick([new() { Label = "work", Dir = workHome }, new() { Label = "broken", Dir = brokenHome }]);
        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000 + QuotaMonitor.CodexLiveIntervalMs, default, woken: true);
        var gone = Assert.Single(agent.Snapshot(), p => p.Id == "codex@work");
        Assert.Empty(gone.Limits);
        Assert.NotNull(gone.Error);
    }

    [Fact]
    public async Task AnExtraHomeHiddenInEveryWidgetIsNotReadAndComesBackWhenShown()
    {
        // #2141: a home whose card no widget shows has its sessions and its live lookup left alone, its reader kept
        var path = Path.Combine(_homes, "config.json");
        void Widgets(string hidden)
        {
            File.WriteAllText(path, $$$"""{"codexBar":{"codexLiveQuota":true,"providers":["codex"]},"pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"w","type":"quotas","enabled":true,"options":{"providers":["codex"],"hiddenAccounts":[{{{hidden}}}]}}]}]}""");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(Directory.GetFiles(_homes).Length + hidden.Length));
        }
        Widgets("\"codex@work\"");
        var agent = new QuotaMonitor(new ConfigStore(path), NullLogger<QuotaMonitor>.Instance) { CodexSessionsRoot = _root };
        var workHome = Home("work", 42);
        var playHome = Home("play", 30);
        ClaudeCredentialDir[] homes = [new() { Label = "work", Dir = workHome }, new() { Label = "play", Dir = playHome }];
        var asked = new List<string?>();
        Task<QuotaProvider> Read(System.Diagnostics.ProcessStartInfo start, CancellationToken ct)
        {
            asked.Add(start.Environment["CODEX_HOME"]);
            throw new IOException("offline");
        }

        agent.ExtraCodexTick(homes);
        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000, default);
        Assert.DoesNotContain(agent.Snapshot(), p => p.Id == "codex@work");
        Assert.Equal(30, Assert.Single(agent.Snapshot(), p => p.Id == "codex@play").Limits.Single(l => l.Label == "5-hour").Percent);
        Assert.Equal([playHome], asked); // codex app-server is not started for the hidden home

        // shown again but not ticked yet: the card has no reading, so the hidden passes read none of its session files
        Widgets("");
        var unread = Assert.Single(agent.Snapshot(), p => p.Id == "codex@work");
        Assert.Empty(unread.Limits);
        agent.ExtraCodexTick(homes);
        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000 + 1, default);
        Assert.Equal(42, Assert.Single(agent.Snapshot(), p => p.Id == "codex@work").Limits.Single(l => l.Label == "5-hour").Percent);
        Assert.Equal([playHome, workHome], asked); // shown again: due at once, while play waits out its back-off
    }

    [Theory] // a quota rule may watch a home that no widget shows: only hiding it stops the reading (#2143)
    [InlineData("[]")]
    [InlineData("""[{"id":"w","type":"quotaring","enabled":true,"options":{"provider":"claude"}}]""")]
    [InlineData("""[{"id":"w","type":"quotas","enabled":true,"options":{"providers":["claude"]}}]""")]
    public async Task AnExtraHomeNoWidgetMentionsIsStillRead(string widgets)
    {
        var path = Path.Combine(_homes, "config.json");
        File.WriteAllText(path, $$"""{"codexBar":{"codexLiveQuota":true,"providers":["codex"]},"pages":[{"id":"p","title":"P","enabled":true,"widgets":{{widgets}}}]}""");
        var agent = new QuotaMonitor(new ConfigStore(path), NullLogger<QuotaMonitor>.Instance) { CodexSessionsRoot = _root };
        var asked = 0;
        agent.ExtraCodexTick([new() { Label = "work", Dir = Home("work", 42) }]);
        await agent.ExtraCodexLiveTickAsync(() => "codex", (_, _) => { asked++; throw new IOException("offline"); }, 1_000_000, default);
        Assert.Equal(42, Assert.Single(agent.Snapshot(), p => p.Id == "codex@work").Limits.Single(l => l.Label == "5-hour").Percent);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void ALockedLogKeepsTheLastReading()
    {
        if (!OperatingSystem.IsWindows()) return; // FileShare.None only locks other readers on Windows
        var path = Log("{\"type\":\"session_meta\"}", Reading(12) + "\n");
        var agent = Agent();
        agent.CodexTick();
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            agent.CodexTick();
        Assert.Equal(12, Codex(agent).Limits[0].Percent);
    }

    [Fact]
    public async Task AnExtraHomeWaitsTheConfiguredCliIntervalAfterAGoodReading()
    {
        var path = Path.Combine(_homes, "interval-config.json");
        File.WriteAllText(path, """{"codexBar":{"codexLiveQuota":true,"cliIntervalMinutes":5,"providers":["codex"]},"pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"q","type":"quotas","x":0,"y":0,"w":12,"h":6,"options":{"providers":["codex"]}}]}]}""");
        var agent = new QuotaMonitor(new ConfigStore(path), NullLogger<QuotaMonitor>.Instance) { CodexSessionsRoot = _root };
        var workHome = Home("work", null);
        agent.ExtraCodexTick([new() { Label = "work", Dir = workHome }]);
        var asked = 0;
        Task<QuotaProvider> Read(System.Diagnostics.ProcessStartInfo start, CancellationToken ct)
        {
            asked++;
            return Task.FromResult(new QuotaProvider("codex", "Codex", "Pro", [new("5-hour", 40, null, 18000, "normal")], null,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, Source: "codex-app-server"));
        }

        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000, default);
        Assert.Equal(1, asked);
        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000 + QuotaMonitor.CodexLiveIntervalMs, default);
        Assert.Equal(1, asked); // 3 minutes is too soon when the interval is 5
        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000 + 5 * 60_000, default);
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task AnExtraHomeFollowsAShorterCliIntervalWithoutWaitingOutTheOldDeadline()
    {
        var path = Path.Combine(_homes, "interval-change.json");
        File.WriteAllText(path, """{"codexBar":{"codexLiveQuota":true,"cliIntervalMinutes":10,"providers":["codex"]},"pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"q","type":"quotas","x":0,"y":0,"w":12,"h":6,"options":{"providers":["codex"]}}]}]}""");
        var agent = new QuotaMonitor(new ConfigStore(path), NullLogger<QuotaMonitor>.Instance) { CodexSessionsRoot = _root };
        agent.ExtraCodexTick([new() { Label = "work", Dir = Home("work", null) }]);
        var asked = 0;
        Task<QuotaProvider> Read(System.Diagnostics.ProcessStartInfo start, CancellationToken ct)
        {
            asked++;
            return Task.FromResult(new QuotaProvider("codex", "Codex", "Pro", [new("5-hour", 40, null, 18000, "normal")], null,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, Source: "codex-app-server"));
        }

        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000, default);
        Assert.Equal(1, asked);
        File.WriteAllText(path, """{"codexBar":{"codexLiveQuota":true,"cliIntervalMinutes":3,"providers":["codex"]},"pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"q","type":"quotas","x":0,"y":0,"w":12,"h":6,"options":{"providers":["codex"]}}]}]}""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5)); // two writes within one clock step look unchanged
        await agent.ExtraCodexLiveTickAsync(() => "codex", Read, 1_000_000 + 3 * 60_000, default);
        Assert.Equal(2, asked);
    }
}
