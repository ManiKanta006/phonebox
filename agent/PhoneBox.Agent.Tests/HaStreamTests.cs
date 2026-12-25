using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// The widgets' entities over Home Assistant's WebSocket API (subscribe_entities, #2186): a fake Home Assistant that
/// speaks both the WebSocket API and REST, and counts what each is asked.
/// </summary>
public sealed class HaStreamTests : IAsyncDisposable
{
    private readonly FakeHa _fake = new();
    private readonly string _configPath = Path.Combine(Path.GetTempPath(), $"phonebox-test-{Guid.NewGuid():N}.json");
    private readonly LogLines _log = new();
    private readonly List<HomeAssistant> _clients = [];

    private void Configure(string token, params string[][] widgets)
    {
        var cfg = new
        {
            homeAssistant = new { url = _fake.Url, token },
            pages = new[]
            {
                new
                {
                    id = "home", title = "Home", enabled = true,
                    widgets = widgets.Select((ids, n) => (object)new { id = $"ha{n}", type = "ha", x = 0, y = n * 3, w = 6, h = 3, options = new { entities = string.Join(", ", ids), control = true } }).ToArray(),
                },
            },
        };
        File.WriteAllText(_configPath, JsonSerializer.Serialize(cfg));
        File.SetLastWriteTimeUtc(_configPath, DateTime.UtcNow.AddSeconds(_clients.Count + Interlocked.Increment(ref _writes)));
    }

    private int _writes;

    private HomeAssistant Client(params string[][] widgets)
    {
        Configure("secret", widgets.Length == 0 ? [["light.desk", "sensor.temp"]] : widgets);
        var ha = new HomeAssistant(new ConfigStore(_configPath), new Logger(_log));
        ha.Stream.FirstBackoff = TimeSpan.FromMilliseconds(30);
        ha.Stream.MaxBackoff = TimeSpan.FromMilliseconds(60);
        ha.Stream.FirstWait = TimeSpan.FromSeconds(20); // a busy machine may take seconds to connect; REST must not step in
        ha.StatesCache = TimeSpan.FromMilliseconds(20); // REST reads as often as these tests ask
        _clients.Add(ha);
        return ha;
    }

    private static async Task<Dictionary<string, JsonElement>> States(HomeAssistant ha, params string[] ids)
    {
        var r = JsonSerializer.SerializeToElement(await ha.StatesAsync(ids), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.True(r.GetProperty("error").ValueKind == JsonValueKind.Null, r.GetRawText());
        return r.GetProperty("entities").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!, e => e.Clone());
    }

    private static string StateOf(Dictionary<string, JsonElement> s, string id) => s[id].GetProperty("state").GetString()!;

    private static async Task Until(Func<Task<bool>> ok, int ms = 20_000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!await ok())
        {
            if (DateTime.UtcNow > end) throw new Xunit.Sdk.XunitException("timed out");
            await Task.Delay(20);
        }
    }

    private static Task Until(Func<bool> ok, int ms = 20_000) => Until(() => Task.FromResult(ok()), ms);

    [Fact]
    public async Task TheWidgetsEntitiesComeFromTheStreamWithoutTheWholeList()
    {
        var ha = Client();
        var s = await States(ha, "light.desk", "sensor.temp");
        Assert.Equal("on", StateOf(s, "light.desk"));
        Assert.Equal("Desk lamp", s["light.desk"].GetProperty("name").GetString());
        Assert.Equal("°C", s["sensor.temp"].GetProperty("unit").GetString());
        Assert.Equal(1_783_000_000_000, s["light.desk"].GetProperty("changed").GetInt64());
        Assert.Equal(0, _fake.ListReads);
        var subscribe = Assert.Single(_fake.Sent("subscribe_entities"));
        Assert.Equal(["light.desk", "sensor.temp"], subscribe["entity_ids"]!.AsArray().Select(x => x!.GetValue<string>()));
        // the token goes in the auth message only
        Assert.Equal("secret", Assert.Single(_fake.Sent("auth"))["access_token"]!.GetValue<string>());
    }

    [Fact]
    public async Task ChangesAttributeRemovalsAndRemovedEntitiesAreApplied()
    {
        var ha = Client();
        await States(ha, "light.desk", "sensor.temp");
        await _fake.Push("""{"c":{"light.desk":{"+":{"s":"off","lc":1783000100.5}}}}""");
        await Until(async () => StateOf(await States(ha, "light.desk"), "light.desk") == "off");
        Assert.Equal(1_783_000_100_500, (await States(ha, "light.desk"))["light.desk"].GetProperty("changed").GetInt64());

        await _fake.Push("""{"c":{"sensor.temp":{"+":{"s":"22.1","a":{"icon":"mdi:thermometer"}},"-":{"a":["unit_of_measurement"]}}}}""");
        await Until(async () => StateOf(await States(ha, "sensor.temp"), "sensor.temp") == "22.1");
        var temp = (await States(ha, "sensor.temp"))["sensor.temp"];
        Assert.Equal(JsonValueKind.Null, temp.GetProperty("unit").ValueKind); // removed in the diff
        Assert.Equal("mdi:thermometer", temp.GetProperty("icon").GetString());
        Assert.Equal("Office", temp.GetProperty("name").GetString()); // kept

        await _fake.Push("""{"r":["sensor.temp"]}""");
        await Until(async () => StateOf(await States(ha, "sensor.temp"), "sensor.temp") == "unknown");
        Assert.Equal(0, _fake.ListReads);
    }

    [Fact]
    public async Task AnEntityHomeAssistantDoesNotHaveIsUnknown()
    {
        var ha = Client([["light.desk", "light.renamed_away"]]);
        var s = await States(ha, "light.desk", "light.renamed_away");
        Assert.Equal("on", StateOf(s, "light.desk"));
        Assert.Equal("unknown", StateOf(s, "light.renamed_away"));
        Assert.Equal(0, _fake.ListReads);
    }

    [Fact]
    public async Task AnEntityTwoWidgetsShareIsSubscribedOnce()
    {
        var ha = Client(["light.desk", "sensor.temp"], ["sensor.temp", "light.desk"]);
        await States(ha, "light.desk", "sensor.temp");
        Assert.Equal(["light.desk", "sensor.temp"], Assert.Single(_fake.Sent("subscribe_entities"))["entity_ids"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public async Task ANewSetOfEntitiesIsResubscribedOnTheSameConnection()
    {
        var ha = Client();
        await States(ha, "light.desk");
        Configure("secret", ["light.desk", "lock.door"]);
        var s = await States(ha, "light.desk", "lock.door");
        Assert.Equal("locked", StateOf(s, "lock.door"));
        var subs = _fake.Sent("subscribe_entities");
        Assert.Equal(2, subs.Count);
        Assert.Equal(["light.desk", "lock.door"], subs[1]["entity_ids"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(subs[0]["id"]!.GetValue<int>(), Assert.Single(_fake.Sent("unsubscribe_events"))["subscription"]!.GetValue<int>());
        Assert.Equal(1, _fake.Connections);
        Assert.Equal(0, _fake.ListReads);
    }

    [Fact]
    public async Task ALostConnectionIsBridgedThenReconnectsAndSubscribesAgain()
    {
        var ha = Client();
        await States(ha, "light.desk");
        var snapshots = _fake.SnapshotsSent;
        _fake.Drop();
        // a moment later: the last values stand in, no whole list
        Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk"));
        await Until(() => _fake.SnapshotsSent > snapshots); // the new subscription is in place before the push
        await _fake.Push("""{"c":{"light.desk":{"+":{"s":"off"}}}}""");
        await Until(async () => StateOf(await States(ha, "light.desk"), "light.desk") == "off");
        Assert.Equal(2, _fake.Connections);
        Assert.Equal(0, _fake.ListReads);
    }

    [Fact]
    public async Task AConnectionDownLongerThanTheBridgeIsReadByRest()
    {
        var ha = Client();
        ha.Stream.Bridge = TimeSpan.FromMilliseconds(100);
        await States(ha, "light.desk");
        _fake.BlockSockets = true;
        _fake.Drop();
        _fake.SetState("light.desk", "off"); // the stream will not say so
        await Task.Delay(250);
        Assert.Equal("off", StateOf(await States(ha, "light.desk"), "light.desk"));
        Assert.True(_fake.ListReads > 0);
    }

    [Fact]
    public async Task ADeadConnectionThatLooksOpenIsDroppedWhenNoPongComes()
    {
        var ha = Client();
        ha.Stream.PingEvery = TimeSpan.FromMilliseconds(150);
        ha.Stream.PongWait = TimeSpan.FromMilliseconds(200);
        ha.Stream.Bridge = TimeSpan.Zero;
        await States(ha, "light.desk");
        await Until(() => _fake.Sent("ping").Count >= 2); // pongs come back: the connection stays
        Assert.Equal(1, _fake.Connections);

        // the socket stays open but nothing comes back (the computer slept, the Wi-Fi changed)
        _fake.MutePongs = true;
        _fake.BlockSockets = true;
        _fake.SetState("light.desk", "off"); // only REST knows
        await Until(() => !ha.Stream.Running || ha.Stream.Connects > 1, 3000);
        Assert.Equal("off", StateOf(await States(ha, "light.desk"), "light.desk"));
        Assert.True(_fake.ListReads > 0);
    }

    [Fact]
    public async Task AFirstReadWaitsBrieflyForTheSnapshot()
    {
        var ha = Client();
        _fake.SnapshotDelay = TimeSpan.FromMilliseconds(400);
        Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk"));
        Assert.Equal(0, _fake.ListReads);
    }

    [Fact]
    public async Task ASnapshotTooLateForTheFirstReadIsReadByRestOnce()
    {
        var ha = Client();
        ha.Stream.FirstWait = TimeSpan.FromMilliseconds(150);
        // sent when the test says so, not after a time: on a busy machine the first wait can end later than any fixed delay
        var send = _fake.SnapshotGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk"));
        Assert.Equal(1, _fake.ListReads);
        send.SetResult();
        await Until(() => ha.Stream.Current);
        await States(ha, "light.desk");
        await States(ha, "light.desk");
        Assert.Equal(1, _fake.ListReads);
    }

    [Fact]
    public async Task AServerThatRefusesTheCommandIsReadByRestForAnHour()
    {
        var ha = Client();
        _fake.Refuse = true;
        Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk"));
        for (var i = 0; i < 5; i++) { await States(ha, "light.desk"); await Task.Delay(40); }
        Assert.Equal(1, _fake.Connections);
        Assert.True(_fake.ListReads > 0);
        Assert.False(ha.Stream.Running);
    }

    /// <summary>
    /// The stream went to REST on exactly the limit'th counted failure. A try that failed before any REST read had
    /// succeeded rightly does not count (on a fast machine the first one; on a slow one maybe none), so the strikes are
    /// asserted, not the connects.
    /// </summary>
    private static void AssertLeftToRestAtTheLimit(HomeAssistant ha, int tries)
    {
        Assert.Equal(ha.Stream.FailedConnectsForRest, ha.Stream.Strikes);
        Assert.True(tries >= ha.Stream.Strikes, $"{tries} connects, {ha.Stream.Strikes} strikes");
    }

    [Fact]
    public async Task BlockedWebSocketsAreLeftToRestAfterAFewTries()
    {
        var ha = Client();
        // tries far enough apart that the panel's REST reads (every 30 ms) always come in between
        ha.Stream.FirstBackoff = ha.Stream.MaxBackoff = TimeSpan.FromMilliseconds(150);
        _fake.BlockSockets = true; // a proxy that lets REST through
        await States(ha, "light.desk"); // starts the stream
        for (var i = 0; i < 200 && ha.Stream.Running; i++) { Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk")); await Task.Delay(30); }
        Assert.False(ha.Stream.Running);
        var tries = ha.Stream.Connects;
        // whether the first try fails before or after the first REST read depends on the machine; the counted ones do not
        AssertLeftToRestAtTheLimit(ha, tries);
        for (var i = 0; i < 5; i++) { await States(ha, "light.desk"); await Task.Delay(30); }
        Assert.Equal(tries, ha.Stream.Connects);
    }

    [Fact]
    public async Task AnOutageOfTheWholeServerIsNotTakenForABlockedConnection()
    {
        var ha = Client();
        _fake.Down = true; // Home Assistant restarting: REST and the socket both fail
        for (var i = 0; i < 15; i++) { await ha.StatesAsync(["light.desk"]); await Task.Delay(30); }
        Assert.True(ha.Stream.Connects > ha.Stream.FailedConnectsForRest + 1);
        Assert.True(ha.Stream.Running); // still trying, with its backoff
        _fake.Down = false;
        await Until(async () => { await ha.StatesAsync(["light.desk"]); return _fake.SnapshotsSent > 0; });
        var lists = _fake.ListReads;
        Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk"));
        Assert.Equal(lists, _fake.ListReads);
    }

    [Fact]
    public async Task AConnectionThatSignsInButSendsNoStatesIsNotKept()
    {
        var ha = Client();
        ha.Stream.FirstBackoff = ha.Stream.MaxBackoff = TimeSpan.FromMilliseconds(400);
        ha.Stream.SnapshotTimeout = TimeSpan.FromMilliseconds(400);
        ha.Stream.FirstWait = TimeSpan.FromMilliseconds(3000); // the first try fails (400 ms) before it ends
        _fake.NoSnapshot = true;
        Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk")); // REST after the first wait
        // only one read per attempt waits: the next ones are answered at once
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 5; i++) await States(ha, "light.desk");
        // at most the backoff and one attempt; reads that wait for each of the attempts left take over 1.5 s
        Assert.True(timer.ElapsedMilliseconds < 1200, $"{timer.ElapsedMilliseconds} ms");
        for (var i = 0; i < 40 && ha.Stream.Running; i++) { await States(ha, "light.desk"); await Task.Delay(50); }
        await Until(() => !ha.Stream.Running);
        var tries = ha.Stream.Connects;
        AssertLeftToRestAtTheLimit(ha, tries);
        for (var i = 0; i < 5; i++) { await States(ha, "light.desk"); await Task.Delay(30); }
        Assert.Equal(tries, ha.Stream.Connects);
    }

    [Fact]
    public async Task ARejectedTokenIsNotRetriedUntilTheSettingsChange()
    {
        var ha = Client();
        _fake.SocketToken = "secret2"; // REST still takes both
        for (var i = 0; i < 10; i++) { Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk")); await Task.Delay(30); }
        Assert.Equal(1, _fake.Connections);
        Assert.Equal(1, ha.Stream.Connects);
        Assert.True(_fake.ListReads > 0);

        Configure("secret2", ["light.desk", "sensor.temp"]);
        var before = _fake.ListReads;
        await States(ha, "light.desk");
        Assert.Equal(2, _fake.Connections);
        await States(ha, "light.desk");
        Assert.Equal(before, _fake.ListReads);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMessageOverTheCapIsLeftToRest()
    {
        var ha = Client();
        ha.Stream.MaxMessageBytes = 64;
        Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk"));
        await Until(() => !ha.Stream.Running);
        for (var i = 0; i < 3; i++) { await States(ha, "light.desk"); await Task.Delay(30); }
        Assert.Equal(1, _fake.Connections);
    }

    [Fact]
    public async Task TheConnectionClosesWhenThePanelStopsAsking()
    {
        var ha = Client();
        await States(ha, "light.desk");
        Assert.Equal(1, _fake.OpenSockets);
        // short only while nothing asks: a busy machine may take longer than this to connect
        ha.Stream.IdleClose = TimeSpan.FromMilliseconds(200);
        await Until(() => !ha.Stream.Running && _fake.OpenSockets == 0, 8000); // the stream looks once a second
        ha.Stream.IdleClose = TimeSpan.FromMinutes(1);
        // and opens again when it asks again
        Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk"));
        Assert.Equal(2, _fake.Connections);
        Assert.Equal(0, _fake.ListReads);
    }

    [Fact]
    public async Task ValuesFromBeforeAnIdleCloseAreNotBridged()
    {
        var ha = Client();
        Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk"));
        ha.Stream.IdleClose = TimeSpan.FromMilliseconds(200);
        await Until(() => !ha.Stream.Running, 8000);
        ha.Stream.IdleClose = TimeSpan.FromMinutes(1);
        _fake.SetState("light.desk", "off");
        _fake.BlockSockets = true;
        // both within the 5 s bridge: the first reads REST after the failed connect, the next must not fall back to the old map
        Assert.Equal("off", StateOf(await States(ha, "light.desk"), "light.desk"));
        await Task.Delay(100);
        Assert.Equal("off", StateOf(await States(ha, "light.desk"), "light.desk"));
    }

    [Fact]
    public async Task TurningHomeAssistantOffClosesTheConnection()
    {
        var ha = Client();
        await States(ha, "light.desk");
        Configure("", ["light.desk"]);
        var r = JsonSerializer.SerializeToElement(await ha.StatesAsync(["light.desk"]));
        Assert.False(r.GetProperty("configured").GetBoolean());
        await Until(() => !ha.Stream.Running && _fake.OpenSockets == 0, 4000);
    }

    [Fact]
    public async Task StoppingTheAgentLeavesNoConnectionOrTask()
    {
        var ha = Client();
        await States(ha, "light.desk");
        var loop = ha.Stream.Loop!;
        await ha.DisposeAsync();
        Assert.True(loop.IsCompleted);
        await Until(() => _fake.OpenSockets == 0, 4000);
        Assert.Null(await ha.Stream.TryReadAsync(_fake.Url, "secret", ["light.desk"]));
    }

    [Fact]
    public async Task TheLocksFreshReadIsOneEntityAndFeedsTheStream()
    {
        var ha = Client([["lock.door"]]);
        Assert.Equal("locked", StateOf(await States(ha, "lock.door"), "lock.door"));
        Assert.Null(await ha.ToggleAsync("lock.door"));
        Assert.Equal(["/api/states/lock.door"], _fake.OneReads);
        Assert.Equal(["/api/services/lock/unlock"], _fake.ServiceCalls);
        Assert.Equal(0, _fake.ListReads);
    }

    [Fact]
    public async Task ARedirectedHandshakeIsNotFollowed()
    {
        await using var elsewhere = new FakeHa();
        var ha = Client();
        _fake.RedirectSocketTo = elsewhere.Url.Replace("http://", "ws://") + "/api/websocket";
        Assert.Equal("on", StateOf(await States(ha, "light.desk"), "light.desk")); // REST
        await Task.Delay(200);
        Assert.Equal(0, elsewhere.Connections);
        Assert.Empty(elsewhere.Sent("auth"));
    }

    [Fact]
    public async Task AnOlderStreamedChangeDoesNotReplaceANewerFreshRead()
    {
        var ha = Client([["lock.door"]]);
        Assert.Equal("locked", StateOf(await States(ha, "lock.door"), "lock.door"));
        _fake.SetState("lock.door", "unlocked", 1_783_000_200); // changed by hand; the stream has not said so yet
        Assert.Null(await ha.ToggleAsync("lock.door"));         // reads it fresh (unlocked), then locks it
        Assert.Equal("unlocked", StateOf(await States(ha, "lock.door"), "lock.door"));
        // an event from before that read, delivered after it, is not applied; a later one (here only an icon) is, so
        // once the icon shows, the older event has been seen
        await _fake.Push("""{"c":{"lock.door":{"+":{"s":"jammed","lu":1783000100}}}}""");
        await _fake.Push("""{"c":{"lock.door":{"+":{"a":{"icon":"mdi:lock-open"},"lu":1783000300}}}}""");
        await Until(async () => (await States(ha, "lock.door"))["lock.door"].GetProperty("icon").GetString() == "mdi:lock-open");
        Assert.Equal("unlocked", StateOf(await States(ha, "lock.door"), "lock.door"));
    }

    [Fact]
    public async Task AfterTheStreamCaughtUpAnOlderStampStillApplies()
    {
        // Home Assistant's clock stepped back: only a fresh read is guarded, and only until the stream catches up
        var ha = Client();
        await States(ha, "light.desk");
        await _fake.Push("""{"c":{"light.desk":{"+":{"s":"off","lc":1783000500}}}}""");
        await Until(async () => StateOf(await States(ha, "light.desk"), "light.desk") == "off");
        await _fake.Push("""{"c":{"light.desk":{"+":{"s":"on","lc":1783000100}}}}""");
        await Until(async () => StateOf(await States(ha, "light.desk"), "light.desk") == "on");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var ha in _clients) await ha.DisposeAsync();
        await _fake.DisposeAsync();
        try { File.Delete(_configPath); } catch { }
    }

    private sealed class LogLines
    {
        private readonly List<string> _lines = [];
        public IReadOnlyList<string> Lines { get { lock (_lines) return _lines.ToList(); } }
        public void Add(string line) { lock (_lines) _lines.Add(line); }
    }

    private sealed class Logger(LogLines lines) : ILogger<HomeAssistant>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Add(formatter(state, exception) + " " + exception);
    }

    /// <summary>Home Assistant as far as these reads go: /api/states, /api/states/{id}, services, and the WebSocket API.</summary>
    private sealed class FakeHa : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly object _gate = new();
        private readonly Dictionary<string, (string State, Dictionary<string, object?> Attrs, double Changed)> _entities = new()
        {
            ["light.desk"] = ("on", new() { ["friendly_name"] = "Desk lamp" }, 1_783_000_000),
            ["sensor.temp"] = ("21.4", new() { ["friendly_name"] = "Office", ["unit_of_measurement"] = "°C", ["device_class"] = "temperature" }, 1_783_000_000),
            ["lock.door"] = ("locked", new() { ["friendly_name"] = "Door" }, 1_783_000_000),
            ["switch.other"] = ("off", new() { ["friendly_name"] = "Not in a widget" }, 1_783_000_000),
        };
        private readonly List<JsonObject> _sent = [];
        private readonly List<string> _oneReads = [];
        private readonly List<string> _services = [];
        private WebSocket? _socket;
        private int? _subscription;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private int _connections, _open, _listReads, _snapshots;

        public volatile bool BlockSockets, Refuse, MutePongs, Down, NoSnapshot;
        public TimeSpan SnapshotDelay;
        public volatile TaskCompletionSource? SnapshotGate;
        public string SocketToken = "secret";

        public FakeHa()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _app = builder.Build();
            _app.UseWebSockets();
            _app.Run(Handle);
            _app.StartAsync().GetAwaiter().GetResult();
        }

        public string Url => _app.Urls.First().TrimEnd('/');
        public int Connections => Volatile.Read(ref _connections);
        public int OpenSockets => Volatile.Read(ref _open);
        public int ListReads => Volatile.Read(ref _listReads);
        public int SnapshotsSent => Volatile.Read(ref _snapshots);
        public List<string> OneReads { get { lock (_gate) return _oneReads.ToList(); } }
        public List<string> ServiceCalls { get { lock (_gate) return _services.ToList(); } }
        public List<JsonObject> Sent(string type) { lock (_gate) return _sent.Where(m => (string?)m["type"] == type).ToList(); }

        public void SetState(string id, string state, double? changed = null)
        {
            lock (_gate) _entities[id] = _entities[id] with { State = state, Changed = changed ?? _entities[id].Changed };
        }

        public volatile string? RedirectSocketTo;

        public void Drop() => _socket?.Abort();

        public async Task Push(string ev)
        {
            await Until(() => _subscription is not null);
            await Send(_socket!, $$"""{"id":{{_subscription}},"type":"event","event":{{ev}}}""");
        }

        private async Task Send(WebSocket ws, string text)
        {
            await _sendLock.WaitAsync();
            try { await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None); }
            finally { _sendLock.Release(); }
        }

        private static string Iso(double seconds) => DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)).ToString("O");

        private string RestState(string id)
        {
            var e = _entities[id];
            return JsonSerializer.Serialize(new { entity_id = id, state = e.State, attributes = e.Attrs, last_changed = Iso(e.Changed), last_updated = Iso(e.Changed) });
        }

        private async Task Handle(HttpContext ctx)
        {
            var path = ctx.Request.Path.Value ?? "";
            if (Down) { ctx.Response.StatusCode = 503; return; }
            if (path == "/api/websocket")
            {
                if (RedirectSocketTo is { } to) { ctx.Response.StatusCode = 302; ctx.Response.Headers.Location = to; return; }
                if (BlockSockets || !ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 403; return; }
                Interlocked.Increment(ref _connections);
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { DangerousEnableCompression = false });
                Interlocked.Increment(ref _open);
                try { await Talk(ws); }
                catch (Exception) { /* the client went away */ }
                finally { Interlocked.Decrement(ref _open); }
                return;
            }
            var auth = ctx.Request.Headers.Authorization.ToString();
            if (auth is not ("Bearer secret" or "Bearer secret2")) { ctx.Response.StatusCode = 401; return; }
            string body;
            lock (_gate)
            {
                if (path == "/api/states")
                {
                    _listReads++;
                    body = "[" + string.Join(",", _entities.Keys.Select(RestState)) + "]";
                }
                else if (path.StartsWith("/api/states/", StringComparison.Ordinal))
                {
                    _oneReads.Add(path);
                    var id = Uri.UnescapeDataString(path["/api/states/".Length..]);
                    if (!_entities.ContainsKey(id)) { ctx.Response.StatusCode = 404; return; }
                    body = RestState(id);
                }
                else
                {
                    _services.Add(path);
                    if (path == "/api/services/lock/unlock") _entities["lock.door"] = _entities["lock.door"] with { State = "unlocked" };
                    body = "[]";
                }
            }
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(body);
        }

        private async Task Talk(WebSocket ws)
        {
            await Send(ws, """{"type":"auth_required","ha_version":"2026.12"}""");
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return;
                }
                var m = JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, r.Count))!.AsObject();
                lock (_gate) _sent.Add(m);
                var id = m["id"]?.GetValue<int>();
                switch ((string?)m["type"])
                {
                    case "auth":
                        if ((string?)m["access_token"] == SocketToken) { await Send(ws, """{"type":"auth_ok","ha_version":"2026.12"}"""); _socket = ws; }
                        else
                        {
                            await Send(ws, """{"type":"auth_invalid","message":"Invalid access token or password"}""");
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                            return;
                        }
                        break;
                    case "ping":
                        if (!MutePongs) await Send(ws, $$"""{"id":{{id}},"type":"pong"}""");
                        break;
                    case "unsubscribe_events":
                        await Send(ws, $$"""{"id":{{id}},"type":"result","success":true,"result":null}""");
                        break;
                    case "subscribe_entities":
                        if (Refuse)
                        {
                            await Send(ws, $$$"""{"id":{{{id}}},"type":"result","success":false,"error":{"code":"unknown_command","message":"Unknown command."}}""");
                            break;
                        }
                        await Send(ws, $$"""{"id":{{id}},"type":"result","success":true,"result":null}""");
                        if (NoSnapshot) break;
                        var ids = m["entity_ids"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
                        if (SnapshotDelay > TimeSpan.Zero) await Task.Delay(SnapshotDelay);
                        if (SnapshotGate is { } gate) await Task.WhenAny(gate.Task, Task.Delay(TimeSpan.FromSeconds(10)));
                        string snapshot;
                        lock (_gate)
                        {
                            var added = new JsonObject();
                            foreach (var e in ids.Where(_entities.ContainsKey))
                            {
                                var (state, attrs, changed) = _entities[e];
                                added[e] = new JsonObject { ["s"] = state, ["a"] = JsonSerializer.SerializeToNode(attrs), ["c"] = "01J", ["lc"] = changed };
                            }
                            snapshot = new JsonObject { ["id"] = id, ["type"] = "event", ["event"] = new JsonObject { ["a"] = added } }.ToJsonString();
                        }
                        _subscription = id;
                        await Send(ws, snapshot);
                        Interlocked.Increment(ref _snapshots);
                        break;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _app.StopAsync(stop.Token);
            await _app.DisposeAsync();
        }
    }
}
