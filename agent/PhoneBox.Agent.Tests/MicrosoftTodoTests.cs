using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PhoneBox.Agent;
using Xunit;

public sealed class MicrosoftTodoTests : IDisposable
{
    // Recorded Graph results with every value replaced, plus synthetic identity responses.
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "todo-" + name + ".json"));
    private static readonly Guid Client = Guid.NewGuid();
    private const string Device = """{"user_code":"SHOW","device_code":"private-device","interval":5,"expires_in":900}""";
    private const string Token = """{"access_token":"private-access","refresh_token":"private-refresh","expires_in":3600,"scope":"Tasks.Read"}""";
    private readonly string path = Path.Combine(Path.GetTempPath(), "pb-test-" + Guid.NewGuid());
    private readonly IDataProtector protector = new EphemeralDataProtectionProvider().CreateProtector("todo-test");
    private readonly Clock clock = new();
    public void Dispose() => File.Delete(path);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2025, 1, 2, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public TimeSpan? Deadline;
        public Action? Expire;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Deadline = dueTime;
            Expire = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class Recorded(params string[] answers) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Body, string? Auth)> Calls { get; } = [];
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? PauseThird { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString()));
            var answer = answers[Calls.Count - 1];
            if (Calls.Count == 3 && PauseThird != null)
            {
                Started.SetResult(ct);
                await PauseThird.Task.WaitAsync(ct);
            }
            return new(answer.StartsWith("{\"error\"") ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
            {
                Content = new StringContent(answer, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    private MicrosoftTodo Agent(Recorded handler) => new(path, protector, new HttpClient(handler), clock);
    private static JsonNode Json(IResult result) =>
        JsonSerializer.SerializeToNode(Assert.IsAssignableFrom<IValueHttpResult>(result).Value)!;
    private static int? Status(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;

    private async Task<Guid> Start(MicrosoftTodo agent)
    {
        var result = Json(await agent.Account("connect", Client, null, default));
        Assert.Equal("SHOW", (string?)result["userCode"]);
        Assert.DoesNotContain("private-", result.ToJsonString());
        return (Guid)result["attempt"]!;
    }

    private async Task SignIn(MicrosoftTodo agent)
    {
        var attempt = await Start(agent);
        clock.Now = clock.Now.AddSeconds(5);
        var result = Json(await agent.Account("poll", null, attempt, default));
        Assert.True((bool)result["connected"]!);
        Assert.DoesNotContain("private-", result.ToJsonString());
    }

    [Fact]
    public async Task DeviceFlowRespectsIntervalAttemptAndExpiry()
    {
        var handler = new Recorded(Device, """{"error":"authorization_pending"}""", """{"error":"slow_down"}""");
        using var agent = Agent(handler);
        var attempt = await Start(agent);
        Assert.Equal(400, Status(await agent.Account("poll", null, Guid.NewGuid(), default)));
        await agent.Account("poll", null, attempt, default);
        Assert.Single(handler.Calls);
        foreach (int interval in new[] { 5, 10 })
        {
            clock.Now = clock.Now.AddSeconds(5);
            Assert.Equal(interval, (int)Json(await agent.Account("poll", null, attempt, default))["interval"]!);
        }
        clock.Now = clock.Now.AddMinutes(16);
        Assert.Equal(400, Status(await agent.Account("poll", null, attempt, default)));
        Assert.Equal(3, handler.Calls.Count);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task OnlyReadsWhenRequestedAndNeverReturnsSecretsOrBodies()
    {
        var handler = new Recorded(Device, Token, Fixture("lists"), Fixture("tasks"), Fixture("lists"), Fixture("tasks"));
        using var agent = Agent(handler);
        await SignIn(agent);
        Assert.DoesNotContain("private-", File.ReadAllText(path));
        Assert.Equal(404, Status(await agent.Panel(() => null, default)));
        Assert.Equal(2, handler.Calls.Count);
        Assert.Contains("scope=offline_access+Tasks.Read", handler.Calls[0].Body);
        Assert.DoesNotContain("ReadWrite", handler.Calls[0].Body);
        Assert.Contains("device_code=private-device", handler.Calls[1].Body);
        Assert.All(handler.Calls, call => Assert.Equal("login.microsoftonline.com", call.Uri.Host));
        foreach (var (view, count) in new[] { ("all", 2), ("completed", 1), ("today", 1), ("important", 1), ("planned", 1) })
        {
            var data = Json(await agent.Panel(() => view, default));
            var cards = data["snapshot"]!["cards"]!.AsArray();
            Assert.Equal(count, cards.Count);
            Assert.Equal("Inbox", (string?)cards[0]!["list"]);
            Assert.DoesNotContain("private", data.ToJsonString());
            Assert.DoesNotContain("id0", data.ToJsonString());
        }
        Assert.Equal(6, handler.Calls.Count);
        Assert.All(handler.Calls.Skip(2), call =>
        {
            Assert.Equal(HttpMethod.Get, call.Method);
            Assert.Equal("graph.microsoft.com", call.Uri.Host);
            Assert.DoesNotContain("private", call.Uri.AbsoluteUri);
            Assert.Equal("Bearer private-access", call.Auth);
        });
        await agent.Account("disconnect", null, null, default);
        Assert.False(File.Exists(path));
        Assert.False((bool)Json(await agent.Panel(() => "all", default))["enabled"]!);
        Assert.Equal(6, handler.Calls.Count);
    }

    [Fact]
    public async Task RestartUsesProtectedRefreshTokenOnlyOnDemandAndClearsRejectedGrant()
    {
        using (var agent = Agent(new Recorded(Device, Token))) await SignIn(agent);
        var handler = new Recorded("""{"error":"invalid_grant","error_description":"private-data"}""");
        using var restarted = Agent(handler);
        await restarted.Account("status", null, null, default);
        Assert.Empty(handler.Calls);
        var result = Json(await restarted.Panel(() => "all", default));
        Assert.False((bool)result["enabled"]!);
        Assert.DoesNotContain("private", result.ToJsonString());
        Assert.Contains("refresh_token=private-refresh", Assert.Single(handler.Calls).Body);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task PaginationAllowsEquivalentEncodingButNeverForwardsCredentialsOffSite()
    {
        const string page = """{"value":[],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/todo/lists/list=/tasks?page=2"}""";
        var handler = new Recorded(Fixture("lists"), page, Fixture("tasks"));
        using var client = new HttpClient(handler);
        var tasks = await MicrosoftTodo.Read(client, "example", default);
        Assert.Equal(2, tasks.Length);
        Assert.Equal(new DateOnly(2025, 1, 2), tasks[0].Date);
        Assert.Equal("Plan <weekend>", tasks[0].Name);
        var bad = new Recorded(Fixture("lists"), page.Replace("graph.microsoft.com", "example.org"));
        using var other = new HttpClient(bad);
        await Assert.ThrowsAsync<InvalidDataException>(() => MicrosoftTodo.Read(other, "example", default));
        Assert.Equal(2, bad.Calls.Count);
    }

    [Fact]
    public async Task UnreadableSignInIsDisconnectedWithoutGraphCalls()
    {
        using (var agent = Agent(new Recorded(Device, Token))) await SignIn(agent);
        var handler = new Recorded();
        using var moved = new MicrosoftTodo(path, new EphemeralDataProtectionProvider().CreateProtector("other"),
            new HttpClient(handler), clock);
        Assert.False((bool)Json(await moved.Account("status", null, null, default))["connected"]!);
        Assert.False((bool)Json(await moved.Panel(() => "all", default))["enabled"]!);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public void ProtectionUsesSameKeysAcrossInstallationPaths()
    {
        var keys = Directory.CreateTempSubdirectory();
        ServiceProvider Provider(string root)
        {
            var services = new ServiceCollection();
            services.AddDataProtection().PersistKeysToFileSystem(keys).SetApplicationName(root);
            MicrosoftTodo.ConfigureProtection(services);
            return services.BuildServiceProvider();
        }
        try
        {
            using var first = Provider("old-folder");
            using var second = Provider("new-folder");
            var saved = first.GetRequiredService<IDataProtectionProvider>().CreateProtector("todo").Protect("grant");
            Assert.Equal("grant", second.GetRequiredService<IDataProtectionProvider>().CreateProtector("todo").Unprotect(saved));
        }
        finally { keys.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedFilterRetriesWithoutQueryAndFiltersLocally(bool completed)
    {
        var handler = new Recorded(Fixture("lists"), """{"error":"unsupported"}""", Fixture("tasks"));
        using var client = new HttpClient(handler);
        var rows = await MicrosoftTodo.Read(client, "example", default, completed: completed);
        Assert.Contains(completed ? "status eq 'completed'" : "status ne 'completed'",
            Uri.UnescapeDataString(handler.Calls[1].Uri.Query));
        Assert.Equal("?$top=100", handler.Calls[2].Uri.Query);
        Assert.Equal(completed ? 1 : 2, rows.Length);
        Assert.All(rows, row => Assert.Equal(completed, row.Done));
    }

    [Fact]
    public async Task CompletedStopsAfterTwoHundredNewestTasks()
    {
        var page = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["value"] = Enumerable.Range(0, 100).Select(i => new { title = i.ToString(), status = "completed" }),
            ["@odata.nextLink"] = "https://graph.microsoft.com/v1.0/me/todo/lists/list=/tasks?page=2"
        });
        var handler = new Recorded(Fixture("lists"), page, page);
        using var client = new HttpClient(handler);
        var tasks = await MicrosoftTodo.Read(client, "example", default, completed: true);
        Assert.Equal(200, tasks.Length);
        Assert.Equal(3, handler.Calls.Count);
        Assert.Contains("$orderby=completedDateTime/dateTime desc", Uri.UnescapeDataString(handler.Calls[1].Uri.Query));
    }

    [Fact]
    public async Task AVeryLongListIsReadForAHundredPagesAndDoesNotFailTheBoard()
    {
        string Page(int n) => $$"""{"value":[{"title":"{{n}}"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/todo/lists/list=/tasks?page={{n + 1}}"}""";
        var handler = new Recorded([Fixture("lists"), .. Enumerable.Range(1, 101).Select(Page)]);
        using var client = new HttpClient(handler);
        Assert.Equal(100, (await MicrosoftTodo.Read(client, "example", default)).Length);
        Assert.Equal(101, handler.Calls.Count);
    }

    [Fact]
    public async Task GrantFileIsPrivate()
    {
        using var agent = Agent(new Recorded(Device, Token));
        await SignIn(agent);
        if (OperatingSystem.IsWindows())
        {
            using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
            var acl = new FileInfo(path).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            var rules = acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
            Assert.Equal(user.User, Assert.Single(rules.Cast<System.Security.AccessControl.FileSystemAccessRule>()).IdentityReference);
        }
        else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task RemovingBoardStopsFurtherGraphPages()
    {
        var handler = new Recorded(Device, Token, Fixture("lists")) { PauseThird = new() };
        using var agent = Agent(handler);
        await SignIn(agent);
        string? view = "all";
        var panel = agent.Panel(() => view, default);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        view = null;
        handler.PauseThird.SetResult();
        Assert.Equal(404, Status(await panel));
        Assert.Equal(3, handler.Calls.Count);
    }

    [Fact]
    public async Task OverallDeadlineCancelsSlowReadAndAllowsLaterRetry()
    {
        var handler = new Recorded(Device, Token, Fixture("lists"), Fixture("lists"), Fixture("tasks")) { PauseThird = new() };
        using var agent = Agent(handler);
        await SignIn(agent);
        var pending = agent.Panel(() => "all", default);
        var graph = await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromMinutes(2), clock.Deadline);
        clock.Expire!();
        Assert.Equal(503, Status(await pending.WaitAsync(TimeSpan.FromSeconds(5))));
        Assert.True(graph.IsCancellationRequested);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Equal(2, Json(await agent.Panel(() => "all", default))["snapshot"]!["cards"]!.AsArray().Count);
    }

    [Fact]
    public async Task PanelTimeoutLeavesOneSharedRefreshRunning()
    {
        var handler = new Recorded(Device, Token, Fixture("lists"), Fixture("tasks")) { PauseThird = new() };
        using var agent = Agent(handler);
        await SignIn(agent);
        using var caller = new CancellationTokenSource();
        var first = agent.Panel(() => "all", caller.Token);
        var graph = await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(graph.IsCancellationRequested);
        var second = agent.Panel(() => "all", default);
        handler.PauseThird.SetResult();
        Assert.Equal(2, Json(await second)["snapshot"]!["cards"]!.AsArray().Count);
        Assert.Single(Json(await agent.Panel(() => "today", default))["snapshot"]!["cards"]!.AsArray());
        Assert.Equal(4, handler.Calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisconnectStopsRenewalOrGraphWithoutWaiting(bool renew)
    {
        var handler = new Recorded(Device, Token, renew ? Token : Fixture("lists")) { PauseThird = new() };
        using var agent = Agent(handler);
        await SignIn(agent);
        if (renew) clock.Now = clock.Now.AddHours(2);
        var panel = agent.Panel(() => "all", default);
        var request = await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await agent.Account("disconnect", null, null, default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(File.Exists(path));
        Assert.False((bool)Json(await panel)["enabled"]!);
        Assert.True(request.IsCancellationRequested);
        Assert.Equal(3, handler.Calls.Count);
    }

    [Fact]
    public void OnlySharedPagesQualifyAndRollbackCannotRestoreOpen()
    {
        var board = new WidgetConfig { Type = "trello", Id = "tasks" };
        board.Set("source", "todo");
        board.Set("open", true);
        var stack = new WidgetConfig { Type = "stack", Id = "s" };
        stack.Set("widgets", """[{"type":"trello","enabled":false,"options":{"source":"todo","open":true}}]""");
        var config = ConfigStore.Normalize(new AgentConfig {
            Pages = [new() { Id = "work", Widgets = [board, stack] }, new() { Id = "other" }],
            Phones = [new() { Id = "one", Pages = ["work"] }, new() { Id = "two", Pages = ["other"] }]
        });
        Assert.Null(MicrosoftTodo.View(config, "work/tasks"));
        config.Phones[1].Pages = ["missing"];
        Assert.Null(MicrosoftTodo.View(config, "work/tasks"));
        config.Phones[1].Pages = ["work"];
        Assert.Equal("all", MicrosoftTodo.View(config, "work/tasks"));
        config.Phones[1].Pages = ["other"];
        config.Pages[0].SubPage = true; // every phone shows a sub page, whatever its selection
        Assert.Equal("all", MicrosoftTodo.View(config, "work/tasks"));
        Assert.False(board.Bool("open") == true);
        Assert.False(Assert.Single(StackWidgets.Children(stack)).Options!.ContainsKey("open"));
    }

    [Fact]
    public void SourceIsScopedToEnabledBoardsAndNeverEnablesTrelloOpen()
    {
        var board = new WidgetConfig { Id = "tasks", Type = "trello" };
        board.Set("open", true);
        var page = new PageConfig { Id = "p", Widgets = [board] };
        var config = new AgentConfig { Pages = [page] };
        Assert.Null(MicrosoftTodo.View(config, "p/tasks"));
        Assert.True(TrelloMonitor.Wanted(config));
        Assert.True(TrelloMonitor.OpenAllowed(config, "p", "tasks"));
        board.Set("source", "todo");
        Assert.Equal("all", MicrosoftTodo.View(config, "p/tasks"));
        Assert.False(TrelloMonitor.Wanted(config));
        Assert.False(TrelloMonitor.OpenAllowed(config));
        Assert.False(TrelloMonitor.OpenAllowed(config, "p", "tasks"));
        page.Enabled = false;
        Assert.Null(MicrosoftTodo.View(config, "p/tasks"));
        Assert.True(Lan.AllowedOverLan("/api/todo"));
        Assert.False(Lan.AllowedOverLan("/api/todo-account/connect"));
        Assert.False(Lan.AllowedOverLan("/api/todo-account/poll"));
        Assert.False(Lan.AllowedOverLan("/api/todo-account/disconnect"));
    }
}
