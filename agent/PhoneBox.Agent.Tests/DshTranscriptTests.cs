using System.Text;
using System.Text.Json;
using PhoneBox.Agent;
using Xunit;
using ZstdSharp;

namespace PhoneBox.Agent.Tests;

/// <summary>
/// The DSH conversation panel: the session log is projected into the same messages and steps the Claude Code panel
/// shows, so the phone renders both the same way.
/// </summary>
[Collection("dsh-transcript-cache")]
public sealed class DshTranscriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dsh-transcript-" + Guid.NewGuid().ToString("N"));

    public DshTranscriptTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static string Event(string type, long seq, long time, string data) =>
        $$"""{"type":"{{type}}","seq":{{seq}},"time":{{time}},"data":{{data}}}""";

    private string WriteLog(params string[] events)
    {
        var header = """{"type":"session","version":4,"id":"session-abc","createdAt":1700000000000,"cwd":"/work/demo"}""";
        var path = Path.Combine(_root, "session.v4.jsonl.zstd");
        var text = string.Join("\n", new[] { header }.Concat(events)) + "\n";
        using var compressor = new Compressor();
        File.WriteAllBytes(path, compressor.Wrap(Encoding.UTF8.GetBytes(text)).ToArray());
        return path;
    }

    [Fact]
    public void PromptsRepliesAndToolCallsBecomeMessagesAndSteps()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"run the tests"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""),
            Event("assistant/message", 2, 1_700_000_002_000,
                """{"turn":1,"step":1,"message":{"role":"assistant","content":[{"type":"reasoning","text":"thinking"},{"type":"text","text":"On it."},{"type":"tool-call","id":"c1","name":"pwsh","arguments":"{\"command\":\"npm test\",\"description\":\"run\"}"}]}}"""),
            // DSH puts the answered call's id on the result message, not on the event data
            Event("tool/result", 3, 1_700_000_003_000,
                """{"turn":1,"step":1,"message":{"role":"tool","toolCallId":"c1"},"content":[{"type":"text","text":"ok"}]}"""));

        var view = DshTranscript.Read(path);
        Assert.Equal(2, view.Messages.Count);
        Assert.Equal(("user", "run the tests"), (view.Messages[0].Role, view.Messages[0].Text));
        Assert.Equal(("assistant", "On it."), (view.Messages[1].Role, view.Messages[1].Text));
        var step = Assert.Single(view.Steps);
        Assert.Equal("pwsh", step.Tool);
        // the step says which program ran, never its arguments: a command line can carry a token
        Assert.Equal("npm", step.Detail);
        Assert.False(step.Running); // the result came back
    }

    /// <summary>
    /// The step detail is a program, a file name or a host, never the command line: a command can carry a token, and the
    /// phone's panel must not receive it.
    /// </summary>
    [Fact]
    public void ACommandLineNeverBecomesTheStepDetail()
    {
        var lines = new[]
        {
            Event("tool/call", 1, 1_700_000_001_000,
                """{"turn":1,"step":1,"callId":"c1","name":"pwsh","arguments":"{\"command\":\"curl -H 'Authorization: Bearer sk-live-123' https://api.example.com\"}"}"""),
        };

        var step = Assert.Single(DshTranscript.Parse(lines).Steps);
        Assert.Equal("curl", step.Detail);
        Assert.DoesNotContain("sk-live", step.Detail);
    }

    [Theory]
    [InlineData("pwsh", "git status", "git")]
    [InlineData("powershell", "  dotnet.exe test; $x=1", "dotnet.exe")]
    [InlineData("pwsh", "Get-ChildItem", "Get-ChildItem")]
    [InlineData("pwsh", "$out='C:\\temp\\out.txt'; dotnet test", null)]
    [InlineData("pwsh", "$x=1 sk-live-123", null)]
    [InlineData("pwsh", "FOO=1 PRIVATE_TOKEN", null)]
    [InlineData("pwsh", "& {$x=1;} PRIVATE_TOKEN", null)]
    [InlineData("pwsh", "C:\\tools\\run.exe secret", null)]
    [InlineData("bash", "$x=1 sk-live-123", null)] // a shell variable is not a program, and neither is what follows it
    public void PowerShellNamesOnlyACommandThatStartsWithAPlainName(string tool, string command, string? expected)
    {
        var arguments = JsonSerializer.Serialize(new { command });
        var line = Event("tool/call", 1, 1_700_000_001_000,
            JsonSerializer.Serialize(new { turn = 1, step = 1, callId = "c1", name = tool, arguments }));
        Assert.Equal(expected, Assert.Single(DshTranscript.Parse([line]).Steps).Detail);
    }

    [Fact]
    public void AJSONArrayRecordIsSkippedAndLaterMessagesStillParse()
    {
        var lines = new[]
        {
            "[\"tool/call\"]",
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"still here"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""),
        };
        Assert.Equal("still here", Assert.Single(DshTranscript.Parse(lines).Messages).Text);
    }

    [Fact]
    public void ACallLoggedTwiceIsOneStep()
    {
        // DSH writes the call inside the assistant message and again as its own tool/call event
        var path = WriteLog(
            Event("assistant/message", 1, 1_700_000_002_000,
                """{"turn":1,"step":1,"message":{"role":"assistant","content":[{"type":"tool-call","id":"c7","name":"pwsh","arguments":"{\"command\":\"npm test\"}"}]}}"""),
            Event("tool/call", 2, 1_700_000_002_100, """{"turn":1,"step":1,"callId":"c7","name":"pwsh","arguments":"{\"command\":\"npm test\"}"}"""));

        var step = Assert.Single(DshTranscript.Read(path).Steps);
        // the step says which program ran, never its arguments: a command line can carry a token
        Assert.Equal("npm", step.Detail);
    }

    [Fact]
    public void AToolCallWithoutAResultIsStillRunning()
    {
        var path = WriteLog(
            Event("assistant/message", 1, 1_700_000_002_000,
                """{"turn":1,"step":1,"message":{"role":"assistant","content":[{"type":"tool-call","id":"c9","name":"pwsh","arguments":"{\"command\":\"sleep 1\"}"}]}}"""));

        var step = Assert.Single(DshTranscript.Read(path).Steps);
        Assert.True(step.Running);
        Assert.Equal("sleep", step.Detail);
    }

    [Fact]
    public void ATurnEndClearsARunningStepWithoutAResult()
    {
        var path = WriteLog(
            Event("assistant/message", 1, 1_700_000_002_000,
                """{"turn":1,"step":1,"message":{"role":"assistant","content":[{"type":"tool-call","id":"c9","name":"pwsh","arguments":"{\"command\":\"sleep 1\"}"}]}}"""),
            Event("turn/end", 2, 1_700_000_003_000, """{"turn":1,"reason":{"kind":"aborted"}}"""));

        Assert.False(Assert.Single(DshTranscript.Read(path).Steps).Running);
    }

    [Fact]
    public void TheLastGoodViewSurvivesADamagedRead()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"still here"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));
        Assert.Single(DshTranscript.Read(path).Messages);

        File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
        Assert.Equal("still here", Assert.Single(DshTranscript.Read(path).Messages).Text);
    }

    [Fact]
    public void AnUnchangedLogIsAnsweredFromTheCache()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"cached"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));

        var first = DshTranscript.Read(path);
        Assert.Same(first, DshTranscript.Read(path));
    }

    [Fact]
    public void TurningSharingOffClearsTheLastGoodView()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"secret"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));
        var row = new AgentSession("dsh:session-abc", "dsh", "demo", "demo", "idle", null, 0, 0);
        Assert.Contains("secret", JsonSerializer.Serialize(DshTranscript.ForPhone(true, [row], "dsh:session-abc", path)));

        // Either switch off reaches ForPhone as enabled:false. It must drop the cached text, so a later damaged
        // read cannot bring the pre-disable conversation back.
        File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
        Assert.Equal("""{"enabled":false}""",
            JsonSerializer.Serialize(DshTranscript.ForPhone(false, [row], "dsh:session-abc", path)));
        var back = JsonSerializer.Serialize(DshTranscript.ForPhone(true, [row], "dsh:session-abc", path));
        Assert.DoesNotContain("secret", back);
        Assert.Contains("\"messages\":[]", back);
    }

    [Fact]
    public void ASessionThatDisappearsForgetsItsView()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"secret"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));
        var row = new AgentSession("dsh:session-abc", "dsh", "demo", "demo", "idle", null, 0, 0);
        Assert.Contains("secret", JsonSerializer.Serialize(DshTranscript.ForPhone(true, [row], "dsh:session-abc", path)));

        File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
        var gone = JsonSerializer.Serialize(DshTranscript.ForPhone(true, [], "dsh:session-abc", path));
        Assert.Contains("\"messages\":[]", gone);
        var back = JsonSerializer.Serialize(DshTranscript.ForPhone(true, [row], "dsh:session-abc", path));
        Assert.DoesNotContain("secret", back);
        Assert.Contains("\"messages\":[]", back);
    }

    [Fact]
    public void ATranscriptOverTheCapStillShowsTheNewestMessages()
    {
        // Incompressible filler makes the compressed file actually exceed 8 MB, so the tail reader is exercised.
        var random = new Random(7);
        var bytes = new byte[10_000_000];
        random.NextBytes(bytes);
        var filler = Convert.ToBase64String(bytes);
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                "{\"content\":[{\"type\":\"text\",\"text\":\"" + filler + "\"}],\"source\":{\"kind\":\"user\"},\"role\":\"user\",\"id\":\"u1\"}"),
            Event("user/message", 2, 1_700_000_002_000,
                """{"content":[{"type":"text","text":"latest"}],"source":{"kind":"user"},"role":"user","id":"u2"}"""));
        Assert.True(new FileInfo(path).Length > 8 * 1024 * 1024);

        Assert.Contains(DshTranscript.Read(path).Messages, m => m.Text == "latest");
    }

    [Fact]
    public void AnUnreadableTruncatedTailKeepsTheLastGoodConversation()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"still here"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));
        Assert.Equal("still here", Assert.Single(DshTranscript.Read(path).Messages).Text);

        var random = new Random(8);
        var bytes = new byte[10_000_000];
        random.NextBytes(bytes);
        var noise = "{\"type\":\"noise\",\"seq\":2,\"time\":1700000002000,\"data\":{\"text\":\""
            + Convert.ToBase64String(bytes) + "\"}}";
        WriteLog(noise);
        Assert.True(new FileInfo(path).Length > 8 * 1024 * 1024);

        Assert.Equal("still here", Assert.Single(DshTranscript.Read(path).Messages).Text);
    }

    [Fact]
    public void InjectedContextIsNotAPrompt()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"runtime context"}],"source":{"kind":"system"},"role":"user","id":"u0"}"""),
            Event("user/message", 2, 1_700_000_001_500,
                """{"content":[{"type":"text","text":"real prompt"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));

        var view = DshTranscript.Read(path);
        var only = Assert.Single(view.Messages);
        Assert.Equal("real prompt", only.Text);
    }

    [Fact]
    public void WithoutTheSwitchNothingIsRead()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"secret"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));

        var row = new AgentSession("dsh:session-abc", "dsh", "demo", "demo", "idle", null, 0, 0);
        var json = JsonSerializer.Serialize(DshTranscript.ForPhone(false, [row], "dsh:session-abc", path));
        Assert.Equal("""{"enabled":false}""", json);
    }

    [Fact]
    public void ASessionTheMonitorDoesNotSeeIsEmpty()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"secret"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));

        var json = JsonSerializer.Serialize(DshTranscript.ForPhone(true, [], "dsh:session-abc", path));
        Assert.Contains("\"enabled\":true", json);
        Assert.Contains("\"messages\":[]", json);
        Assert.Contains("\"steps\":[]", json);
    }

    [Fact]
    public void ADamagedLogYieldsAnEmptyView()
    {
        var path = Path.Combine(_root, "broken.v4.jsonl.zstd");
        File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
        var view = DshTranscript.Read(path);
        Assert.Empty(view.Messages);
        Assert.Empty(view.Steps);
    }
}
