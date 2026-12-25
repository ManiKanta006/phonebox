using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>Shortcut errors on the phone, and toggles held by more than one "while active" rule.</summary>
[Collection("Macro recorders")] // sets Shortcuts.TestKeys, which every test shares
public sealed class ShortcutRuleFollowUpTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phonebox-shortcut-rule-").FullName;
    private readonly PushStore _push;

    public ShortcutRuleFollowUpTests() => _push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));

    public void Dispose()
    {
        _push.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private sealed class Capture<T> : ILogger<T>
    {
        public readonly List<string> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
        { lock (Lines) Lines.Add(format(state, ex)); }
    }

    // A failed shortcut's exception text can carry configured command text (here a key sequence); the phone gets none of it.
    [Fact]
    public void ThePhoneDoesNotGetTheConfiguredTextOfAFailedShortcut()
    {
        var lampId = "phone-error-lamp-" + Guid.NewGuid().ToString("N");
        var lamp = new Shortcut { Id = lampId, Label = "Lamp", Toggle = true, Cmd = "builtin:macro", OffCmd = "builtin:keys", OffArgs = "secret_off_key" };
        var macro = new Shortcut { Id = "scene-" + lampId, Label = "Scene", Cmd = "builtin:macro", Steps = [$"shortcut:{lampId}"] };
        var cfg = new AgentConfig { Shortcuts = [lamp, macro] };
        var audio = new AudioControl(() => null);

        Assert.IsType<Ok>(Program.RunShortcutForPhone(cfg, macro.Id, NullLogger.Instance, _push, audio)); // switches the lamp on
        var failed = Assert.IsType<ProblemHttpResult>(Program.RunShortcutForPhone(cfg, macro.Id, NullLogger.Instance, _push, audio));
        Assert.DoesNotContain("secret_off_key", failed.ProblemDetails.Detail ?? "");
        Assert.DoesNotContain("secret_off_key", failed.ProblemDetails.Title ?? "");
    }

    [Fact]
    public void ThePhoneStillGetsTheAgentsOwnAccessibilityHint()
    {
        // a shortcut whose error is exactly the agent's fixed hint: the phone sees the hint, not the generic text
        var hinted = Program.HintOrGeneric(KeySender.AccessibilityHint);
        var generic = Program.HintOrGeneric("keys failed: secret_off_key");
        Assert.Equal(KeySender.AccessibilityHint, hinted);
        Assert.DoesNotContain("secret_off_key", generic);
    }

    private RuleEngine Engine(ConfigStore cfg, ILogger<RuleEngine>? log = null, DiscordMonitor? discord = null) => new(cfg, _push,
        new SessionMonitor(NullLogger<SessionMonitor>.Instance),
        new MediaMonitor(NullLogger<MediaMonitor>.Instance),
        new SystemMonitor(NullLogger<SystemMonitor>.Instance),
        new PrivacyMonitor(NullLogger<PrivacyMonitor>.Instance),
        new CalendarMonitor(cfg, NullLogger<CalendarMonitor>.Instance),
        new ObsMonitor(cfg, NullLogger<ObsMonitor>.Instance),
        new QuotaMonitor(NullLogger<QuotaMonitor>.Instance),
        new GitHubMonitor(NullLogger<GitHubMonitor>.Instance),
        new BatteryMonitor(NullLogger<BatteryMonitor>.Instance),
        new PingMonitor(), new AudioControl(() => null),
        log ?? NullLogger<RuleEngine>.Instance, discord: discord);

    private static string Settings(string lampId, string lampJson, params (string Id, bool Enabled)[] rules) => $$"""
        {
          "shortcuts": [{{lampJson}}],
          "rules": [{{string.Join(",", rules.Select(r =>
              $$"""{ "id": "{{r.Id}}", "name": "{{r.Id}}", "enabled": {{(r.Enabled ? "true" : "false")}}, "when": "push", "match": "mic", "then": "shortcut", "shortcut": "{{lampId}}", "whileActive": true }"""))}}]
        }
        """;

    // Two "while active" rules hold the same toggle on; the first one to end must leave it on for the other.
    [Fact]
    public void AToggleHeldByTwoRulesStaysOnUntilTheLastOneEnds()
    {
        var cfg = new ConfigStore(Path.Combine(_dir, "config.json"));
        var lampId = "held-lamp-" + Guid.NewGuid().ToString("N"); // remembered toggle state is static, keyed by id
        var lampJson = $$"""{ "id": "{{lampId}}", "label": "Lamp", "cmd": "builtin:macro", "toggle": true }""";
        Assert.Null(cfg.Save(Settings(lampId, lampJson, ("a", true), ("b", true))));
        var engine = Engine(cfg);
        var lamp = cfg.Get().Shortcuts.Single();
        Assert.Equal(false, Shortcuts.State(lamp, _push, null));

        _push.Set("mic", JsonSerializer.SerializeToElement(true), null);
        engine.Evaluate();
        Assert.Equal(true, Shortcuts.State(lamp, _push, null));

        Assert.Null(cfg.Save(Settings(lampId, lampJson, ("a", true), ("b", false)))); // b ends, a still holds
        engine.Evaluate();
        Assert.Equal(true, Shortcuts.State(lamp, _push, null));

        Assert.Null(cfg.Save(Settings(lampId, lampJson, ("a", false), ("b", false)))); // the last holder ends
        engine.Evaluate();
        Assert.Equal(false, Shortcuts.State(lamp, _push, null));
    }

    // Switching a held toggle back off can fail; that must show up in the log instead of being dropped.
    [Fact]
    public void AFailedReleaseIsLogged()
    {
        var cfg = new ConfigStore(Path.Combine(_dir, "config.json"));
        var lampId = "release-lamp-" + Guid.NewGuid().ToString("N");
        var lampJson = $$"""{ "id": "{{lampId}}", "label": "Lamp", "cmd": "builtin:macro", "toggle": true, "offCmd": "builtin:keys", "offArgs": "not_a_key" }""";
        Assert.Null(cfg.Save(Settings(lampId, lampJson, ("a", true))));
        var log = new Capture<RuleEngine>();
        var engine = Engine(cfg, log);
        var lamp = cfg.Get().Shortcuts.Single();

        _push.Set("mic", JsonSerializer.SerializeToElement(true), null);
        engine.Evaluate();
        Assert.Equal(true, Shortcuts.State(lamp, _push, null));

        Assert.Null(cfg.Save(Settings(lampId, lampJson, ("a", false))));
        engine.Evaluate();
        lock (log.Lines) Assert.Contains(log.Lines, l => l.Contains("rule a") && l.Contains("back off"));
    }

    private static string VoiceSettings(string lampId, string lampJson) => $$"""
        {
          "shortcuts": [{{lampJson}}],
          "rules": [{ "id": "voice", "when": "discord-joined", "then": "shortcut", "shortcut": "{{lampId}}", "whileActive": true }]
        }
        """;

    // A settings save during a Discord hold replaces the Shortcut objects; the held toggle must still switch off.
    [Fact]
    public void ADiscordHeldToggleSwitchesOffAfterASettingsSave()
    {
        var cfg = new ConfigStore(Path.Combine(_dir, "config.json"));
        var lampId = "discord-hold-" + Guid.NewGuid().ToString("N");
        var lampJson = $$"""{ "id": "{{lampId}}", "label": "Lamp", "cmd": "builtin:macro", "toggle": true }""";
        Assert.Null(cfg.Save(VoiceSettings(lampId, lampJson)));
        using var discord = new DiscordMonitor(cfg, NullLogger<DiscordMonitor>.Instance);
        var engine = Engine(cfg, discord: discord);
        long now = 1000;
        engine.Ticks = () => now;
        var baseline = new DiscordSnapshot(true, null, "me", false, false, "a", null, null, [], [], []);
        var alice = new DiscordMember("1", "Alice", false, false, null);

        discord.PublishPoll(0, false, false, baseline);
        engine.Evaluate();
        discord.PublishPoll(0, false, false, baseline with { Members = [alice] });
        engine.Evaluate();
        Assert.Equal(true, Shortcuts.State(cfg.Get().Shortcuts.Single(), _push, null));

        Assert.Null(cfg.Save(VoiceSettings(lampId, lampJson))); // a save during the hold deserializes a new Shortcut
        engine.Evaluate();
        Assert.Equal(true, Shortcuts.State(cfg.Get().Shortcuts.Single(), _push, null));

        now += 31_000;
        discord.PublishPoll(0, false, false, baseline);
        engine.Evaluate();
        Assert.Equal(false, Shortcuts.State(cfg.Get().Shortcuts.Single(), _push, null));
    }

    // Editing the held toggle's command during the hold must leave it alone, not run the edited command to switch it off.
    [Fact]
    public void ADiscordHoldDoesNotSwitchOffAShortcutWhoseCommandWasEdited()
    {
        var cfg = new ConfigStore(Path.Combine(_dir, "config.json"));
        var lampId = "discord-edited-" + Guid.NewGuid().ToString("N");
        var lampJson = $$"""{ "id": "{{lampId}}", "label": "Lamp", "cmd": "builtin:macro", "toggle": true }""";
        var editedJson = $$"""{ "id": "{{lampId}}", "label": "Lamp", "cmd": "builtin:keys", "args": "ctrl+x", "toggle": true }""";
        Assert.Null(cfg.Save(VoiceSettings(lampId, lampJson)));
        using var discord = new DiscordMonitor(cfg, NullLogger<DiscordMonitor>.Instance);
        var engine = Engine(cfg, discord: discord);
        long now = 1000;
        engine.Ticks = () => now;
        var baseline = new DiscordSnapshot(true, null, "me", false, false, "a", null, null, [], [], []);
        var alice = new DiscordMember("1", "Alice", false, false, null);

        discord.PublishPoll(0, false, false, baseline);
        engine.Evaluate();
        discord.PublishPoll(0, false, false, baseline with { Members = [alice] });
        engine.Evaluate();
        Assert.Equal(true, Shortcuts.State(cfg.Get().Shortcuts.Single(), _push, null));

        Assert.Null(cfg.Save(VoiceSettings(lampId, editedJson)));
        var prevKeys = Shortcuts.TestKeys;
        Shortcuts.TestKeys = _ => { };
        try
        {
            engine.Evaluate();
            now += 31_000;
            discord.PublishPoll(0, false, false, baseline);
            engine.Evaluate();
        }
        finally { Shortcuts.TestKeys = prevKeys; }
        Assert.Equal(true, Shortcuts.State(cfg.Get().Shortcuts.Single(), _push, null));
    }

    // Editing only the macro steps during a hold must not run the edited steps on release.
    [Fact]
    public void ADiscordHoldDoesNotSwitchOffAShortcutWhoseStepsWereEdited()
    {
        var cfg = new ConfigStore(Path.Combine(_dir, "config.json"));
        var lampId = "discord-steps-" + Guid.NewGuid().ToString("N");
        var lampJson = $$"""{ "id": "{{lampId}}", "label": "Lamp", "cmd": "builtin:macro", "steps": ["page:home"], "toggle": true }""";
        var editedJson = $$"""{ "id": "{{lampId}}", "label": "Lamp", "cmd": "builtin:macro", "steps": ["page:settings"], "toggle": true }""";
        Assert.Null(cfg.Save(VoiceSettings(lampId, lampJson)));
        using var discord = new DiscordMonitor(cfg, NullLogger<DiscordMonitor>.Instance);
        var engine = Engine(cfg, discord: discord);
        long now = 1000;
        engine.Ticks = () => now;
        var baseline = new DiscordSnapshot(true, null, "me", false, false, "a", null, null, [], [], []);
        var alice = new DiscordMember("1", "Alice", false, false, null);

        discord.PublishPoll(0, false, false, baseline);
        engine.Evaluate();
        discord.PublishPoll(0, false, false, baseline with { Members = [alice] });
        engine.Evaluate();
        Assert.Equal(true, Shortcuts.State(cfg.Get().Shortcuts.Single(), _push, null));

        Assert.Null(cfg.Save(VoiceSettings(lampId, editedJson)));
        var seq = _push.Seq;
        now += 31_000;
        discord.PublishPoll(0, false, false, baseline);
        engine.Evaluate();
        Assert.Empty(_push.Since(seq).Where(e => e.Kind == "goto"));
        Assert.Equal(true, Shortcuts.State(cfg.Get().Shortcuts.Single(), _push, null));
    }

    // Editing only the working directory during a hold must not run the shortcut on release.
    [Fact]
    public void ADiscordHoldDoesNotSwitchOffAShortcutWhoseCwdWasEdited()
    {
        var cfg = new ConfigStore(Path.Combine(_dir, "config.json"));
        var lampId = "discord-cwd-" + Guid.NewGuid().ToString("N");
        var lampJson = $$"""{ "id": "{{lampId}}", "label": "Lamp", "cmd": "builtin:macro", "steps": ["page:home"], "cwd": "/before", "toggle": true }""";
        var editedJson = $$"""{ "id": "{{lampId}}", "label": "Lamp", "cmd": "builtin:macro", "steps": ["page:home"], "cwd": "/after", "toggle": true }""";
        Assert.Null(cfg.Save(VoiceSettings(lampId, lampJson)));
        using var discord = new DiscordMonitor(cfg, NullLogger<DiscordMonitor>.Instance);
        var engine = Engine(cfg, discord: discord);
        long now = 1000;
        engine.Ticks = () => now;
        var baseline = new DiscordSnapshot(true, null, "me", false, false, "a", null, null, [], [], []);
        var alice = new DiscordMember("1", "Alice", false, false, null);

        discord.PublishPoll(0, false, false, baseline);
        engine.Evaluate();
        discord.PublishPoll(0, false, false, baseline with { Members = [alice] });
        engine.Evaluate();
        Assert.Equal(true, Shortcuts.State(cfg.Get().Shortcuts.Single(), _push, null));

        Assert.Null(cfg.Save(VoiceSettings(lampId, editedJson)));
        var seq = _push.Seq;
        now += 31_000;
        discord.PublishPoll(0, false, false, baseline);
        engine.Evaluate();
        Assert.Empty(_push.Since(seq).Where(e => e.Kind == "goto"));
        Assert.Equal(true, Shortcuts.State(cfg.Get().Shortcuts.Single(), _push, null));
    }
}
