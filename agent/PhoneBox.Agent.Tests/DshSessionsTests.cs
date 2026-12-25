using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;
using ZstdSharp;

namespace PhoneBox.Agent.Tests;

/// <summary>
/// The DSH session reader: the phone shows a DSH row from the session log, which is a zstd stream of JSON lines (a
/// header, then one event per line). The tests build that file themselves, so nothing depends on a real DSH install.
/// </summary>
[Collection("dsh-transcript-cache")]
public sealed class DshSessionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dsh-sessions-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string WriteSession(string id, string cwd, long createdAt, params string[] events)
    {
        var dir = Path.Combine(_root, "--F-work-demo--", "session-" + id);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "session.v4.jsonl.zstd");
        var header = JsonSerializer.Serialize(new
        {
            type = "session", version = 4, id = "session-" + id, createdAt, cwd, isSeeded = false, agentPreset = "standard",
        });
        var text = string.Join("\n", new[] { header }.Concat(events)) + "\n";
        using var compressor = new Compressor();
        File.WriteAllBytes(path, compressor.Wrap(Encoding.UTF8.GetBytes(text)).ToArray());
        return path;
    }

    private IReadOnlyList<AgentSession> Read(bool titles = false) =>
        new SessionMonitor(NullLogger<SessionMonitor>.Instance).ReadDsh(_root, titles: titles).ToList();

    private static string Event(string type, long seq, long time, string data) =>
        $$"""{"type":"{{type}}","seq":{{seq}},"time":{{time}},"data":{{data}}}""";

    [Fact]
    public void ReadsTheHeaderAndWhatTheTurnSaid()
    {
        WriteSession("a1b2c3d4-0000-0000-0000-000000000001", "/work/demo", 1_700_000_000_000,
            Event("session/title", 1, 1_700_000_001_000, """{"title":"fix the build","messageSeqs":[1],"source":{"kind":"fallback"}}"""),
            Event("request/header", 2, 1_700_000_001_100,
                """{"header":{"config":{"provider":"deepseek-official","model":"deepseek-flash","maxTokens":256000,"reasoningEffort":"high"}}}"""),
            // the context size comes from request/context; maxTokens is only the output cap
            Event("request/context", 3, 1_700_000_001_120, """{"provider":"deepseek-official","model":"deepseek-flash","contextWindow":256000}"""),
            Event("turn/start", 3, 1_700_000_002_000, "{}"),
            Event("tool/call", 4, 1_700_000_003_000, """{"name":"pwsh","callId":"c1","arguments":"{}"}"""),
            Event("assistant/message", 5, 1_700_000_003_500,
                """{"turn":1,"step":1,"message":{"role":"assistant","content":[]},"usage":{"inputTokens":183,"outputTokens":642,"cacheReadTokens":10624,"cacheWriteTokens":0,"totalTokens":11449}}"""),
            Event("assistant/message", 6, 1_700_000_003_600,
                """{"turn":1,"step":2,"message":{"role":"assistant","content":[]},"usage":{"inputTokens":145,"outputTokens":378,"cacheReadTokens":11392,"cacheWriteTokens":0,"totalTokens":11915}}"""),
            Event("turn/end", 7, 1_700_000_004_000, """{"turn":1,"reason":{"kind":"completed"}}"""));

        var row = Assert.Single(Read(titles: true));
        Assert.Equal("dsh", row.Tool);
        Assert.Equal("dsh:session-a1b2c3d4-0000-0000-0000-000000000001", row.Id);
        Assert.Equal("demo", row.Project);
        // the row's name is the project and id, never the prompt the title was drawn from
        Assert.Equal("demo-a1b2", row.Name);
        Assert.Equal("fix the build", row.Title);
        Assert.Equal("deepseek-flash", row.Model); // the request header the log ends with
        Assert.Equal("high", row.Effort);
        Assert.Equal(256_000, row.ContextWindow);
        Assert.Equal("pwsh", row.LastTool);
        Assert.Equal("completed", row.Outcome);
        Assert.Equal("idle", row.Status);
        Assert.Equal(1_700_000_000_000, row.StartedAt);
        Assert.Equal(1_700_000_004_000, row.Since);
        // the usage of every assistant message, added up
        Assert.Equal(23_364, row.TotalTokens);
        Assert.Equal(328, row.InputTokens);
        Assert.Equal(1_020, row.OutputTokens);
        Assert.Equal(22_016, row.CachedInputTokens);
    }

    [Fact]
    public void TheRowFollowsTheModelTheSessionMovedTo()
    {
        // a session started on one model and continued on another: the row must name the one it is using now
        WriteSession("a1b2c3d4-0000-0000-0000-000000000009", "/work/demo", 1_700_000_000_000,
            Event("request/header", 1, 1_700_000_001_000,
                """{"header":{"config":{"model":"agnes-3.0-flash","maxTokens":100000}}}"""),
            Event("request/header", 2, 1_700_000_002_000,
                """{"header":{"config":{"model":"deepseek-flash","maxTokens":256000}}}"""),
            Event("request/context", 3, 1_700_000_002_020, """{"model":"deepseek-flash","contextWindow":256000}"""));

        var row = Assert.Single(Read());
        Assert.Equal("deepseek-flash", row.Model);
        Assert.Equal(256_000, row.ContextWindow);
    }

    /// <summary>
    /// maxTokens in the request header is the output cap, so a log with only that states no context size: the row
    /// leaves it empty instead of showing the cap as the window.
    /// </summary>
    [Fact]
    public void TheOutputCapIsNotTheContextWindow()
    {
        WriteSession("c1c2c3c4-0000-0000-0000-000000000001", "/work/demo", 1_700_000_000_000,
            Event("request/header", 1, 1_700_000_001_000,
                """{"header":{"config":{"model":"deepseek-flash","maxTokens":384000}}}"""));

        var row = Assert.Single(Read());
        Assert.Null(row.ContextWindow);
    }

    /// <summary>
    /// A log under the compressed ceiling is streamed whole, even when its decoded text is over 4 MB: state and the
    /// token totals are complete, rather than the sum of only a retained slice.
    /// </summary>
    [Fact]
    public void ACompressedLogUnderTheCeilingIsStreamedWhole()
    {
        var filler = new string('x', 2000);
        var noisy = Enumerable.Range(2, 3000).Select(i =>
            Event("user/message", i, 1_700_000_000_000 + i,
                "{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"" + filler + "\"}]}"));
        var events = new[] { Event("turn/start", 1, 1_700_000_001_000, """{"turn":9}""") }
            .Concat(noisy)
            .Append(Event("assistant/message", 9002, 1_700_000_100_100,
                """{"message":{"role":"assistant","content":[]},"usage":{"totalTokens":12345}}"""))
            .ToArray();
        WriteSession("d1d2d3d4-0000-0000-0000-000000000001", "/work/demo", 1_700_000_000_000, events);

        var row = Assert.Single(Read());
        Assert.Equal("busy", row.Status);
        Assert.Equal(12345, row.TotalTokens);
    }

    [Fact]
    public void AMultibyteLogUnderTheCeilingIsStreamedWhole()
    {
        // A CJK char is 3 bytes: 4.5 MB of text must not be mistaken for less because the decoded string is shorter
        // than the byte count, nor stop the stream before the turn at the end.
        var filler = new string('项', 1_500_000);
        WriteSession("d1d2d3d4-0000-0000-0000-000000000002", "/work/demo", 1_700_000_000_000,
            Event("user/message", 1, 1_700_000_000_000,
                "{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"" + filler + "\"}]}"),
            Event("turn/start", 2, 1_700_000_100_000, """{"turn":9}"""));

        var row = Assert.Single(Read());
        Assert.Equal("busy", row.Status);
    }

    [Fact]
    public void ATurnInTheTailClearsAnApprovalFromTheHead()
    {
        // A real log can ask for approval in the head, have it decided in the skipped middle, then start or end
        // another turn in the tail. No turn can move while an approval is open, so the later turn clears the ask.
        var filler = new string('x', 2000);
        var noisy = Enumerable.Range(2, 3000).Select(i =>
            Event("user/message", i, 1_700_000_000_000 + i,
                "{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"" + filler + "\"}]}"));
        var events = new[] { Event("approval/asked", 1, 1_700_000_001_000, """{"id":"x","toolName":"pwsh","callId":"c1"}""") }
            .Concat(noisy)
            .Append(Event("turn/start", 9002, 1_700_000_100_100, """{"turn":9}"""))
            .ToArray();
        WriteSession("d1d2d3d4-0000-0000-0000-000000000003", "/work/demo", 1_700_000_000_000, events);

        var row = Assert.Single(Read());
        Assert.Equal("busy", row.Status);
        Assert.Null(row.WaitingFor);
    }

    [Fact]
    public void ATurnThatHasNotEndedIsBusy()
    {
        WriteSession("a1b2c3d4-0000-0000-0000-000000000002", "/work/demo", 1_700_000_000_000,
            Event("turn/start", 1, 1_700_000_002_000, "{}"),
            Event("tool/call", 2, 1_700_000_003_000, """{"name":"read","callId":"c1","arguments":"{}"}"""));

        var row = Assert.Single(Read());
        Assert.Equal("busy", row.Status);
        // the turn began at turn/start; a later tool call does not move it
        Assert.Equal(1_700_000_002_000, row.TurnStartedAt);
        Assert.Null(row.Outcome);
    }

    [Fact]
    public void AnApprovalNobodyAnsweredYetWaits()
    {
        WriteSession("a1b2c3d4-0000-0000-0000-000000000003", "/work/demo", 1_700_000_000_000,
            Event("turn/start", 1, 1_700_000_002_000, "{}"),
            Event("approval/asked", 2, 1_700_000_003_000,
                """{"id":"x","toolName":"pwsh","callId":"c1","reason":"escalate sandbox"}"""));

        var row = Assert.Single(Read());
        Assert.Equal("waiting", row.Status);
        Assert.Equal("approval", row.WaitingFor);
    }

    [Fact]
    public void AnAnsweredApprovalGoesBackToBusy()
    {
        WriteSession("a1b2c3d4-0000-0000-0000-000000000004", "/work/demo", 1_700_000_000_000,
            Event("turn/start", 1, 1_700_000_002_000, "{}"),
            Event("approval/asked", 2, 1_700_000_003_000, """{"id":"x","toolName":"pwsh","callId":"c1"}"""),
            Event("approval/decided", 3, 1_700_000_004_000, """{"id":"x","outcome":"allowed-once"}"""));

        var row = Assert.Single(Read());
        Assert.Equal("busy", row.Status);
        Assert.Null(row.WaitingFor);
    }

    [Fact]
    public void WithoutTheTitleSwitchTheNameIsTheShortId()
    {
        WriteSession("a1b2c3d4-0000-0000-0000-000000000005", "/work/demo", 1_700_000_000_000,
            Event("session/title", 1, 1_700_000_001_000, """{"title":"fix the build","messageSeqs":[1]}"""));

        var row = Assert.Single(Read(titles: false));
        Assert.Equal("demo-a1b2", row.Name);
        Assert.Null(row.Title);
    }

    [Fact]
    public void TheConfiguredHomeWinsOverTheEnvironment()
    {
        // a machine with several DSH homes reads the one the setting names
        Assert.Equal(Path.Combine("/opt/dsh", "sessions"), SessionMonitor.DshSessionsRoot("/opt/dsh"));
        // a value that already names the folder is taken as it is
        Assert.Equal(Path.Combine("/opt/dsh", "sessions"), SessionMonitor.DshSessionsRoot(Path.Combine("/opt/dsh", "sessions")));
        // nothing configured: the environment, else ~/.dsh
        Assert.EndsWith("sessions", SessionMonitor.DshSessionsRoot(null));
        Assert.EndsWith("sessions", SessionMonitor.DshSessionsRoot("  "));
        // the same home-relative form the plugin discovery accepts
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "dsh", "sessions"),
            SessionMonitor.DshSessionsRoot("~/dsh"));
    }

    /// <summary>
    /// The endpoint the phone calls, not just the parser: both switches, the rows the monitor published (that is where
    /// the session and its log path come from) and the projection. An empty running list — the bug this replaces —
    /// would answer with an empty conversation.
    /// </summary>
    [Fact]
    public void TheConversationEndpointAnswersForAPublishedSession()
    {
        WriteSession("e1e2e3e4-0000-0000-0000-000000000001", "/work/demo", 1_700_000_000_000,
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"fix the build"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""),
            Event("assistant/message", 2, 1_700_000_002_000,
                """{"message":{"role":"assistant","content":[{"type":"text","text":"On it."}]},"usage":{"totalTokens":10}}"""));

        var cfgPath = Path.Combine(_root, "config.json");
        File.WriteAllText(cfgPath, """{"dsh":{"sessions":true,"shareConversation":true}}""");
        var config = new ConfigStore(cfgPath);
        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance, config);
        monitor.Sessions = monitor.ReadDsh(_root, titles: true).ToList(); // what the periodic scan publishes

        var json = JsonSerializer.Serialize(DshTranscript.ForEndpoint(config, monitor,
            "dsh:session-e1e2e3e4-0000-0000-0000-000000000001"));
        Assert.Contains("fix the build", json);
        Assert.Contains("On it.", json);
    }

    [Fact]
    public void ClearDshCacheClearsTheConversationViewToo()
    {
        var path = WriteSession("e1e2e3e4-0000-0000-0000-000000000002", "/work/demo", 1_700_000_000_000,
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"secret"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));
        var row = new AgentSession("dsh:session-e1e2e3e4-0000-0000-0000-000000000002", "dsh", "demo", "demo", "idle", null, 0, 0);
        Assert.Contains("secret", JsonSerializer.Serialize(DshTranscript.ForPhone(true, [row], row.Id, path)));

        File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
        new SessionMonitor(NullLogger<SessionMonitor>.Instance).ClearDshCache();
        var after = JsonSerializer.Serialize(DshTranscript.ForPhone(true, [row], row.Id, path));
        Assert.DoesNotContain("secret", after);
        Assert.Contains("\"messages\":[]", after);
    }

    [Fact]
    public void OversizedLogTakesTitleAndModelFromTheHeadWithoutStaleEffort()
    {
        // Incompressible filler pushes this single-frame log above the 8 MB compressed ceiling, so only the first
        // 4 MB of decoded text is available for title/model. Model B has no effort: model A's effort must not linger.
        var random = new Random(42);
        var bytes = new byte[9_000_000];
        random.NextBytes(bytes);
        var filler = Convert.ToBase64String(bytes);
        var path = WriteSession("f1f2f3f4-0000-0000-0000-000000000004", "/work/demo", 1_700_000_000_000,
            Event("session/title", 1, 1_700_000_001_000, """{"title":"a long one"}"""),
            Event("request/header", 2, 1_700_000_001_100,
                """{"header":{"config":{"model":"model-a","reasoningEffort":"high"}}}"""),
            Event("request/header", 3, 1_700_000_001_200, """{"header":{"config":{"model":"model-b"}}}"""),
            Event("user/message", 4, 1_700_000_002_000,
                "{\"content\":[{\"type\":\"text\",\"text\":\"" + filler + "\"}],\"source\":{\"kind\":\"user\"},\"role\":\"user\",\"id\":\"u1\"}"));
        Assert.True(new FileInfo(path).Length > 8 * 1024 * 1024);

        var row = Assert.Single(Read(titles: true));
        Assert.Equal("a long one", row.Title);
        Assert.Equal("model-b", row.Model);
        Assert.Null(row.Effort);
    }

    [Fact]
    public void AMissingFolderYieldsNothing()
    {
        Assert.Empty(Read());
    }

    [Fact]
    public void MalformedNumbersDoNotDropTheSession()
    {
        WriteSession("f1f2f3f4-0000-0000-0000-000000000001", "/work/demo", 1_700_000_000_000,
            """{"type":"request/context","seq":1,"time":null,"data":{"contextWindow":"wide"}}""",
            """{"type":"turn/start","seq":2,"time":"yesterday","data":{}}""",
            """{"type":"assistant/message","seq":3,"time":1700000003000,"data":{"usage":{"totalTokens":null,"inputTokens":"many","outputTokens":null}}}""");

        var row = Assert.Single(Read());
        Assert.Equal("busy", row.Status);
        Assert.Null(row.ContextWindow);
        Assert.Null(row.TotalTokens);
        Assert.Null(row.InputTokens);
    }

    [Fact]
    public void QuietWorkingAndWaitingSessionsGetDifferentPatience()
    {
        var busyPath = WriteSession("f1f2f3f4-0000-0000-0000-000000000002", "/work/demo", 1_700_000_000_000,
            Event("turn/start", 1, 1_700_000_002_000, "{}"));
        var waitingPath = WriteSession("f1f2f3f4-0000-0000-0000-000000000003", "/work/demo", 1_700_000_000_000,
            Event("turn/start", 1, 1_700_000_002_000, "{}"),
            Event("approval/asked", 2, 1_700_000_003_000, """{"id":"x","toolName":"pwsh","callId":"c1"}"""));
        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(busyPath, now.AddMinutes(-5));
        File.SetLastWriteTimeUtc(waitingPath, now.AddMinutes(-5));
        var five = Read().ToDictionary(s => s.Id);
        Assert.Equal("busy", five["dsh:session-f1f2f3f4-0000-0000-0000-000000000002"].Status);
        Assert.Equal("waiting", five["dsh:session-f1f2f3f4-0000-0000-0000-000000000003"].Status);

        File.SetLastWriteTimeUtc(busyPath, now.AddMinutes(-11));
        File.SetLastWriteTimeUtc(waitingPath, now.AddMinutes(-31));
        Assert.All(Read(), s => Assert.Equal("idle", s.Status));
    }

    [Fact]
    public void DshSessionsAreOffByDefault()
    {
        var dsh = new DshConfig();
        Assert.False(dsh.Sessions);
        Assert.False(dsh.ShareSessionTitles);
    }

    [Fact]
    public void SnapshotHidesDshRowsWhenTheSessionSwitchIsOff()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "dsh-config.json");
        var row = new AgentSession("dsh:session-a1b2", "dsh", "demo-a1b2", "demo", "idle", null, 1, 1,
            Title: "fix the build", UntitledName: "demo-a1b2");

        File.WriteAllText(path, """{"dsh":{"sessions":true,"shareSessionTitles":true}}""");
        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance, new ConfigStore(path)) { Sessions = [row] };
        Assert.Equal("fix the build", Assert.Single(monitor.Snapshot()).Title);

        File.WriteAllText(path, """{"dsh":{"sessions":false,"shareSessionTitles":true}}""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        Assert.Empty(monitor.Snapshot());

        File.WriteAllText(path, """{"dsh":{"sessions":true,"shareSessionTitles":false}}""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
        var off = Assert.Single(monitor.Snapshot());
        Assert.Null(off.Title);
        Assert.Equal("demo-a1b2", off.Name);
    }
}
