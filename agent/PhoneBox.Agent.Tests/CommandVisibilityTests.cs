using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

// Starts real processes against a deadline: run apart from other collections, so a busy two-core runner cannot
// push a child's start past it (see ShTests).
[Collection("Process deadline")]
public sealed class CommandVisibilityTests
{
    [Fact]
    public async Task AHiddenPageCannotRunItsCommandWidget()
    {
        using var f = new CommandVisibilityFixture();
        f.Configure(enabled: false);
        Assert.False(await f.TryExecute());
    }

    [Fact]
    public async Task HidingAPreviouslyVisibleCommandRevokesAccess()
    {
        using var f = new CommandVisibilityFixture();
        f.Configure(enabled: true);
        Assert.True(await f.TryExecute());
        f.Configure(enabled: false);
        Assert.Null(f.Runner.Get("commands", "probe"));
    }

    // A run queued while its page was visible must not start after the page was hidden.
    [Fact]
    public async Task ARunQueuedBeforeThePageWasHiddenDoesNotStart()
    {
        using var f = new CommandVisibilityFixture();
        Func<Task>? queued = null;
        var runner = new CommandRunner(f.Store, NullLogger<CommandRunner>.Instance)
        {
            StartWorker = work => { queued = work; return Task.CompletedTask; },
        };
        f.Configure(enabled: true);
        Assert.NotNull(runner.Get("commands", "probe"));
        Assert.NotNull(queued);

        f.Configure(enabled: false);
        await queued!().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(f.Ran);
    }

    // A quit, an update or a restart while a command runs: the command ends now, not at its 20 s limit or never.
    [Fact]
    public async Task ACommandStillRunningWhenTheAgentStopsIsEndedWithIt()
    {
        var dir = Directory.CreateTempSubdirectory("pb-cmd-stop-").FullName;
        try
        {
            var pidFile = Path.Combine(dir, "pid");
            static string Ps(string s) => "'" + s.Replace("'", "''") + "'";
            static string Sh(string s) => "'" + s.Replace("'", "'\\''") + "'";
            var store = new ConfigStore(Path.Combine(dir, "config.json"));
            var error = store.Save(JsonSerializer.Serialize(new { pages = new object[] {
                new { id = "home", enabled = true, widgets = new[] { new { type = "clock" } } },
                new { id = "cmds", enabled = true, widgets = new[] { new { id = "long", type = "command", options = new {
                    command = $"[IO.File]::WriteAllText({Ps(pidFile)},[string]$PID); Start-Sleep -Seconds 60",
                    commandUnix = $"printf '%s' $$ > {Sh(pidFile)}; sleep 60" } } } },
            } }));
            Assert.Null(error);
            using var stopping = new CancellationTokenSource();
            Task? run = null;
            var runner = new CommandRunner(store, NullLogger<CommandRunner>.Instance, new StoppingLifetime(stopping.Token))
            {
                StartWorker = work => run = Task.Run(work),
            };
            Assert.NotNull(runner.Get("cmds", "long"));
            // read once the shell has written it, and closed it: a read while its handle is still open fails on Windows
            var deadline = DateTime.UtcNow.AddSeconds(30);
            var pid = 0;
            while (pid == 0)
            {
                try { if (File.Exists(pidFile)) int.TryParse(File.ReadAllText(pidFile).Trim(), out pid); }
                catch (IOException) when (DateTime.UtcNow < deadline) { }
                if (pid == 0) { Assert.True(DateTime.UtcNow < deadline, "the command never started"); await Task.Delay(20); }
            }

            var timer = Stopwatch.StartNew();
            stopping.Cancel();
            await run!.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(15)); // not the 20 s limit
            Assert.Equal("stopped with the agent", runner.Get("cmds", "long")!.Output);
            try
            {
                using var shell = Process.GetProcessById(pid);
                Assert.True(shell.WaitForExit(5000), "the command's shell is still running");
            }
            catch (ArgumentException) { } // gone already
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private sealed class StoppingLifetime(CancellationToken stopping) : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    [Fact]
    public async Task RetiredInFlightCommandDoesNotPublishClockRollbackRefreshesAndSurrogatesStayIntact()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pb-cmd-retire-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var cfgPath = Path.Combine(dir, "config.json");
            var startedFile = Path.Combine(dir, "started");
            var releaseFile = Path.Combine(dir, "release");
            string MakeJson(bool enabled, string cmd, string? cmdUnix = null) => JsonSerializer.Serialize(new
            {
                pages = new object[]
                {
                    new { id = "home", title = "Home", enabled = true, widgets = new[] { new { id = "clk", type = "clock" } } },
                    new
                    {
                        id = "cmds",
                        title = "Cmds",
                        enabled,
                        widgets = new[] { new { id = "w1", type = "command", options = new { command = cmd, commandUnix = cmdUnix ?? cmd, interval = 60 } } },
                    },
                },
            });

            static string Ps(string s) => "'" + s.Replace("'", "''") + "'";
            static string Sh(string s) => "'" + s.Replace("'", "'\\''") + "'";
            var winCmd = $"[IO.File]::WriteAllText({Ps(startedFile)},'1'); while (-not [IO.File]::Exists({Ps(releaseFile)})) {{ Start-Sleep -Milliseconds 10 }}; Write-Output 'retired-secret'";
            var unixCmd = $"printf '1' > {Sh(startedFile)}; while [ ! -f {Sh(releaseFile)} ]; do sleep 0.01; done; printf 'retired-secret\\n'";

            File.WriteAllText(cfgPath, MakeJson(true, winCmd, unixCmd));
            var store = new ConfigStore(cfgPath);
            var runner = new CommandRunner(store, NullLogger<CommandRunner>.Instance);
            var resultsField = typeof(CommandRunner).GetField("_results", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var runningField = typeof(CommandRunner).GetField("_running", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var results = (System.Collections.Concurrent.ConcurrentDictionary<string, CommandResult>)resultsField.GetValue(runner)!;
            var running = (System.Collections.Concurrent.ConcurrentDictionary<string, byte>)runningField.GetValue(runner)!;

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var watch = new FileSystemWatcher(dir) { EnableRaisingEvents = true })
            {
                watch.Created += (_, e) => { if (e.FullPath == startedFile) entered.TrySetResult(); };
                _ = runner.Get("cmds", "w1");
                if (File.Exists(startedFile)) entered.TrySetResult();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }

            Assert.Null(store.Save(MakeJson(false, winCmd, unixCmd)));
            File.WriteAllText(releaseFile, "go");
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                while (!running.IsEmpty && !cts.IsCancellationRequested) await Task.Yield();
            Assert.Empty(running); // the worker finished: an empty result list below means it was discarded, not still due
            Assert.Empty(results);

            // Clock rollback (`At` in the future) marks cached result stale and starts a run
            Assert.Null(store.Save(MakeJson(true, "Write-Output 'ok'", "printf 'ok\\n'")));
            var resolved = OperatingSystem.IsWindows() ? "Write-Output 'ok'" : "printf 'ok\\n'";
            var key = $"cmds/w1:{resolved.GetHashCode()}";
            results[key] = new CommandResult("before-rollback", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_600_000L, true, false, 1);
            _ = runner.Get("cmds", "w1", force: false)!;
            // the rerun publishes a fresh result; waited for, since it may finish before or after Get returns
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                while ((!running.IsEmpty || results.GetValueOrDefault(key)?.Output != "ok") && !cts.IsCancellationRequested) await Task.Delay(10);
            var rerun = results.GetValueOrDefault(key);
            Assert.Equal("ok", rerun?.Output);
            Assert.True(rerun!.Ok);

            // Surrogate pair at MaxOutput boundary is never split into a lone high surrogate
            var truncated = CommandRunner.TruncateOutput(new string('a', 3999) + "🚀tail", 4000);
            Assert.Equal(4000, truncated.Length);
            Assert.DoesNotContain(truncated, char.IsSurrogate);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

// The configured command only writes an owned marker. Its atomic rename gates observation of execution;
// the PID is captured before the marker appears so teardown can wait for the shell to exit.
public sealed class CommandVisibilityFixture : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-command-visibility-" + Guid.NewGuid().ToString("N"));
    private readonly ConfigStore _store;
    private readonly string _marker;
    public CommandRunner Runner { get; }
    public ConfigStore Store => _store;
    /// <summary>The command wrote its marker (it ran).</summary>
    public bool Ran => File.Exists(_marker) || File.Exists(_marker + ".tmp");

    public CommandVisibilityFixture()
    {
        Directory.CreateDirectory(_dir);
        _marker = Path.Combine(_dir, "ran");
        _store = new ConfigStore(Path.Combine(_dir, "config.json"));
        Runner = new CommandRunner(_store, NullLogger<CommandRunner>.Instance);
    }

    public void Configure(bool enabled)
    {
        static string Ps(string s) => "'" + s.Replace("'", "''") + "'";
        static string Sh(string s) => "'" + s.Replace("'", "'\\''") + "'";
        var command = $"[IO.File]::WriteAllText({Ps(_marker + ".tmp")},[string]$PID); [IO.File]::Move({Ps(_marker + ".tmp")},{Ps(_marker)})";
        var commandUnix = $"printf '%s' $$ > {Sh(_marker + ".tmp")}; mv {Sh(_marker + ".tmp")} {Sh(_marker)}";
        var error = _store.Save(JsonSerializer.Serialize(new { pages = new object[] {
            new { id = "home", enabled = true, widgets = new[] { new { type = "clock" } } },
            new { id = "commands", enabled, widgets = new[] { new { id = "probe", type = "command", options = new { command, commandUnix } } } },
        } }));
        if (error is not null) throw new Exception(error);
    }

    public async Task<bool> TryExecute()
    {
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = new FileSystemWatcher(_dir) { EnableRaisingEvents = true };
        watch.Created += (_, e) => { if (e.FullPath == _marker) observed.TrySetResult(); };
        watch.Renamed += (_, e) => { if (e.FullPath == _marker) observed.TrySetResult(); };
        if (Runner.Get("commands", "probe") is null) return false;
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var pid = int.Parse(await ReadMarker());
        try { using var shell = Process.GetProcessById(pid); await shell.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (ArgumentException) { } // already exited
        return true;
    }

    /// <summary>On Windows a virus scanner can hold a file that was just written for a moment: read it again then.</summary>
    private async Task<string> ReadMarker()
    {
        for (var until = Environment.TickCount64 + 5000; ; await Task.Delay(50))
            try { return await File.ReadAllTextAsync(_marker); }
            catch (IOException) when (Environment.TickCount64 < until) { }
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
