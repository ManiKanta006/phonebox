using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

/// <summary>
/// Computer time: off until it is switched on in Settings, counts only while the computer is in use, keeps 30 days on this
/// computer, and the phone gets only what its widget shows. The clock and the app in front are made up.
/// </summary>
public sealed class ComputerTimeTests : IDisposable
{
    private static readonly FrontApp Chrome = new("chrome", "Google Chrome"), Code = new("Code", "Visual Studio Code"), Bank = new("bank", "My Bank");

    private readonly string _dir = Directory.CreateTempSubdirectory("pb-time-").FullName;
    private string ConfigPath => Path.Combine(_dir, "config.json");
    private string DataPath => Path.Combine(_dir, "computer-time.json");

    private DateTime _now = new(2026, 12, 8, 10, 0, 0);
    private TimeSpan _uptime = TimeSpan.FromHours(50);
    private double _idle;
    private bool _locked;
    private FrontApp? _front = Chrome;
    private int _asked;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ComputerTime Start(bool enabled = true, string[]? ignore = null, object? options = null, bool supported = true)
    {
        Configure(enabled, ignore, options);
        return Restart(supported);
    }

    private ComputerTime Restart(bool supported = true) => new(_store!, NullLogger<ComputerTime>.Instance)
    {
        Supported = supported,
        Now = () => _now,
        Uptime = () => _uptime,
        IdleSeconds = () => _idle,
        Locked = () => _locked,
        Front = () => { _asked++; return _front; },
    };

    private ConfigStore? _store;

    private void Configure(bool enabled, string[]? ignore = null, object? options = null)
    {
        var json = JsonSerializer.Serialize(new
        {
            computerTime = new { enabled, idleMin = 5, ignore = ignore ?? [] },
            pages = new[] { new { id = "p", title = "P", enabled = true, widgets = new[] { new { id = "t", type = "computer-time", x = 0, y = 0, w = 6, h = 4, options = options ?? new { } } } } },
        });
        if (_store is null) { File.WriteAllText(ConfigPath, json); _store = new ConfigStore(ConfigPath); }
        else Assert.Null(_store.Save(json));
    }

    /// <summary>Looks every 5 seconds for this long, as the agent does.</summary>
    private void Use(ComputerTime time, TimeSpan span, FrontApp? app)
    {
        _front = app;
        time.Look();
        for (var t = TimeSpan.Zero; t < span; t += ComputerTime.Step) { Pass(ComputerTime.Step); time.Look(); }
    }

    private void Pass(TimeSpan span) { _now += span; _uptime += span; }

    private static JsonElement State(ComputerTime time, string widget = "p/t")
    {
        var (status, body) = time.State(null, widget);
        Assert.Equal(200, status);
        return JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web);
    }

    private static (string, long)[] Apps(JsonElement state, string period) =>
        state.GetProperty(period).GetProperty("apps").EnumerateArray().Select(a => (a.GetProperty("name").GetString()!, a.GetProperty("sec").GetInt64())).ToArray();
    private static long Total(JsonElement state, string period = "today") => state.GetProperty(period).GetProperty("sec").GetInt64();

    [Fact(DisplayName = "Off by default: the app in front is not even asked for, nothing is written and the phone gets no times")]
    public void OffByDefault()
    {
        Assert.False(new AgentConfig().ComputerTime.Enabled);
        var time = Start(enabled: false);
        Use(time, TimeSpan.FromMinutes(5), Chrome);
        Assert.Equal(0, _asked);
        Assert.False(File.Exists(DataPath));
        var s = State(time);
        Assert.False(s.GetProperty("enabled").GetBoolean());
        Assert.False(s.TryGetProperty("today", out _));
    }

    [Fact(DisplayName = "Each app gets the time it was in front, longest first")]
    public void CountsTheAppInFront()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(2), Chrome);
        Use(time, TimeSpan.FromMinutes(10), Code);
        var s = State(time);
        Assert.Equal([("Visual Studio Code", 600), ("Google Chrome", 120)], Apps(s, "today"));
        Assert.Equal(720, Total(s));
        Assert.Equal(720, Total(s, "week"));
    }

    [Fact(DisplayName = "Idle and locked time does not count")]
    public void IdleAndLocked()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        _idle = 300;
        Use(time, TimeSpan.FromMinutes(20), Chrome);
        _idle = 0; _locked = true;
        Use(time, TimeSpan.FromMinutes(20), Chrome);
        Assert.Equal(60, Total(State(time)));
        _locked = false; _idle = 299;
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        Assert.Equal(120, Total(State(time)));
    }

    [Fact(DisplayName = "Sleep does not count, also when the computer wakes up in use")]
    public void Sleep()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        Pass(TimeSpan.FromHours(8));
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        Assert.Equal(120, Total(State(time)));
    }

    [Fact(DisplayName = "Midnight starts a new day, and the 7 days move with it")]
    public void Midnight()
    {
        var time = Start();
        _now = new(2026, 12, 8, 23, 59, 0);
        Use(time, TimeSpan.FromMinutes(3), Chrome);
        var s = State(time);
        Assert.InRange(Total(s), 120, 125); // the step over midnight goes to the new day
        Assert.Equal(180, Total(s, "week"));
        var days = s.GetProperty("days").EnumerateArray().Select(d => (d.GetProperty("date").GetString(), d.GetProperty("sec").GetInt64())).ToArray();
        Assert.Equal(7, days.Length);
        Assert.Equal("2026-12-03", days[0].Item1);
        Assert.Equal("2026-12-08", days[5].Item1);
        Assert.Equal("2026-12-09", days[6].Item1);
        Assert.Equal(180, days[5].Item2 + days[6].Item2);
        Pass(TimeSpan.FromDays(7));
        time.Look();
        Assert.Equal(0, Total(State(time), "week"));
    }

    [Fact(DisplayName = "Setting the clock or daylight saving neither adds nor removes time")]
    public void ClockChanges()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        _now += TimeSpan.FromHours(1);
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        _now -= TimeSpan.FromHours(2);
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        Assert.Equal(180, Total(State(time)));
    }

    [Fact(DisplayName = "A clock that lost its date records nothing and deletes nothing")]
    public void LostClock()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(2), Chrome);
        var real = _now;
        _now = new(2001, 1, 1);
        Use(time, TimeSpan.FromMinutes(2), Chrome);
        State(time);
        _now = real;
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        Assert.Equal(180, Total(State(time)));
    }

    [Fact(DisplayName = "A restart keeps the times; a crash loses at most a minute")]
    public void RestartKeepsTheTimes()
    {
        var time = Start();
        Use(time, TimeSpan.FromSeconds(150), Chrome);
        var after = Restart();
        after.Look();
        Assert.InRange(Total(State(after)), 90, 150);
        // going idle saves at once
        _idle = 400;
        time.Look();
        _idle = 0;
        after = Restart();
        after.Look();
        Assert.Equal(150, Total(State(after)));
        Assert.Equal("Google Chrome", Apps(State(after), "today")[0].Item1);
    }

    [Fact(DisplayName = "A normal stop saves what the last minute recorded")]
    public async Task StopSaves()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        Use(time, TimeSpan.FromSeconds(20), Chrome);
        await time.StartAsync(CancellationToken.None);
        await time.StopAsync(CancellationToken.None);
        var after = Restart();
        after.Look();
        Assert.Equal(80, Total(State(after)));
    }

    [Theory(DisplayName = "A damaged file starts over and is written again")]
    [InlineData("{\"days\":{\"2026-12-08\":{\"chr")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"days\":{\"2026-12-08\":{\"chrome\":\"x\"}}}")]
    [InlineData("{\"days\":{\"2026-12-08\":{\"chrome\":{\"Google Chrome\":\"x\"}}}}")]
    [InlineData("\0\0\0\0")]
    public void DamagedFile(string text)
    {
        File.WriteAllText(DataPath, text);
        var time = Start();
        Use(time, TimeSpan.FromMinutes(2), Chrome);
        Assert.Equal(120, Total(State(time)));
        var after = Restart();
        after.Look();
        Assert.True(Total(State(after)) > 0);
    }

    [Fact(DisplayName = "Impossible times in the file are left out")]
    public void ImpossibleTimes()
    {
        File.WriteAllText(DataPath, "{\"days\":{\"2026-12-08\":{\"chrome\":{\"Google Chrome\":60},\"long\":{\"Set back\":93600},\"a\":{\"A\":-5},\"b\":{\"B\":1e300}},\"someday\":{\"c\":{\"C\":5}}}}");
        var time = Start();
        time.Look();
        Assert.Equal([("Set back", 93600), ("Google Chrome", 60)], Apps(State(time), "week")); // 26 hours: the clock was set back
    }

    [Fact(DisplayName = "A file another program holds is not replaced: recording waits until it can be read")]
    public void HeldFile()
    {
        if (!OperatingSystem.IsWindows()) return; // only Windows refuses to open it
        File.WriteAllText(DataPath, "{\"days\":{\"2026-12-08\":{\"chrome\":{\"Google Chrome\":600}}}}");
        var time = Start();
        using (new FileStream(DataPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Use(time, TimeSpan.FromMinutes(2), Chrome);
            Assert.Equal(503, time.State(null, "p/t").Status); // unknown, not "nothing recorded"
            Assert.Null(time.Recorded());
        }
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        Assert.Equal(660, Total(State(time)));
    }

    [Fact(DisplayName = "An ignored app is not recorded, by either name, and what was recorded of it goes")]
    public void Ignored()
    {
        var time = Start(ignore: ["My Bank"]);
        Use(time, TimeSpan.FromMinutes(5), Bank);
        Use(time, TimeSpan.FromMinutes(2), Chrome);
        Use(time, TimeSpan.FromMinutes(2), Code);
        Assert.Equal(240, Total(State(time)));
        Assert.DoesNotContain("ank", File.ReadAllText(DataPath));
        Configure(true, ["C:\\Programs\\CHROME.exe"]);
        Assert.Equal(["CHROME"], _store!.Get().ComputerTime.Ignore);
        Assert.Equal([("Visual Studio Code", 120)], Apps(State(time), "today")); // gone for the phone at once
        Use(time, TimeSpan.FromMinutes(2), Chrome);
        Assert.Equal(120, Total(State(time)));
        Assert.DoesNotContain("hrome", File.ReadAllText(DataPath));
    }

    [Fact(DisplayName = "Ignoring an app deletes it from the disk at the next look, not at the next minute's save")]
    public void IgnoredGoesFromTheDiskAtOnce()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(1), Bank);
        Use(time, TimeSpan.FromSeconds(65), Chrome);
        Assert.Contains("My Bank", File.ReadAllText(DataPath));
        Configure(true, ["My Bank"]);
        State(time); // the phone asks first: the deletion still reaches the disk
        Pass(ComputerTime.Step);
        time.Look();
        Assert.DoesNotContain("My Bank", File.ReadAllText(DataPath));
        Assert.Contains("Google Chrome", File.ReadAllText(DataPath));
    }

    [Fact(DisplayName = "Two programs with one process name stay two apps, and ignoring one leaves the other")]
    public void SameProcessName()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(2), new("launcher", "My Bank"));
        Use(time, TimeSpan.FromMinutes(1), new("launcher", "Game"));
        _idle = 400;
        time.Look();
        _idle = 0;
        time = Restart();
        time.Look();
        Assert.Equal([("My Bank", 120), ("Game", 60)], Apps(State(time), "today"));
        Configure(true, ["My Bank"]);
        Assert.Equal([("Game", 60)], Apps(State(time), "today"));
    }

    [Fact(DisplayName = "Days past 30 go, also while recording is off")]
    public void OldDaysGo()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(2), Chrome);
        Pass(TimeSpan.FromDays(29));
        time.Look();
        Assert.Equal([new ComputerTime.AppTime("Google Chrome", 120)], time.Recorded());
        Configure(false);
        time.Look();
        Assert.True(File.Exists(DataPath)); // off stops the recording, it does not delete
        Pass(TimeSpan.FromDays(1));
        time.Look();
        Assert.Empty(time.Recorded()!);
        Assert.False(File.Exists(DataPath));
    }

    [Fact(DisplayName = "Clear deletes the file, and the moment before it does not come back")]
    public void Clear()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(2), Chrome);
        Assert.True(File.Exists(DataPath));
        Assert.True(time.Clear());
        Assert.False(File.Exists(DataPath));
        Pass(ComputerTime.Step);
        time.Look();
        Assert.Equal(0, Total(State(time)));
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        Assert.Equal(60, Total(State(time)));
    }

    [Fact(DisplayName = "The time while recording was off does not count when it comes back on")]
    public void OffInBetween()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(1), Chrome);
        Configure(false);
        Pass(ComputerTime.Step);
        time.Look();
        Configure(true);
        Pass(ComputerTime.Step);
        time.Look();
        Assert.Equal(60, Total(State(time)));
    }

    [Fact(DisplayName = "The phone gets its widget's number of apps, no process names, and no daily totals without the chart")]
    public void OnlyWhatTheWidgetShows()
    {
        var time = Start(options: new { count = 1, chart = false });
        Use(time, TimeSpan.FromMinutes(2), Chrome);
        Use(time, TimeSpan.FromMinutes(3), Code);
        var s = State(time);
        Assert.Equal([("Visual Studio Code", 180)], Apps(s, "today"));
        Assert.Equal(300, Total(s));
        Assert.Equal(JsonValueKind.Null, s.GetProperty("days").ValueKind);
        Assert.DoesNotContain("chrome", s.GetRawText());
        Assert.Equal(404, time.State(null, "p/other").Status);
        Assert.Equal(404, time.State(null, null).Status);
        Assert.DoesNotContain("\"computerTime\"", JsonSerializer.Serialize(_store!.Get().ToPublic(), JsonSerializerOptions.Web));
    }

    [Fact(DisplayName = "Processes with one display name are one app")]
    public void OneAppManyProcesses()
    {
        var time = Start();
        Use(time, TimeSpan.FromMinutes(1), new("game-launcher", "Game"));
        Use(time, TimeSpan.FromMinutes(1), new("game-win64", "Game"));
        Assert.Equal([("Game", 120)], Apps(State(time), "today"));
    }

    [Fact(DisplayName = "Where it is not supported the widget is told so instead of zeros")]
    public void Unsupported()
    {
        var s = State(Start(supported: false));
        Assert.False(s.GetProperty("supported").GetBoolean());
        Assert.False(s.TryGetProperty("today", out _));
    }

    [Fact(DisplayName = "Settings: the idle time stays within 1 to 60 minutes, and an ignore list that cannot be kept is refused")]
    public void ConfigRules()
    {
        Assert.Equal(5, ComputerTimeConfig.Normalized(new() { IdleMin = 0 }).IdleMin);
        Assert.Equal(60, ComputerTimeConfig.Normalized(new() { IdleMin = 500 }).IdleMin);
        Assert.Equal(["chrome", "Google Chrome"], ComputerTimeConfig.Normalized(new() { Ignore = [" chrome.exe ", "", "CHROME", "Google Chrome", null!] }).Ignore);
        Assert.Empty(ComputerTimeConfig.Normalized(new() { Ignore = null! }).Ignore);
        Assert.True(ComputerTimeConfig.Normalized(new() { Ignore = ["Tool.exe"] }).Ignores("t64", "Tool.exe")); // clicked in Settings by its shown name
        // cleaned again at every read: the same name each time, so it is still ignored after a restart
        var twice = ComputerTimeConfig.Normalized(ComputerTimeConfig.Normalized(new() { Ignore = ["Tool.exe.exe"] }));
        Assert.True(twice.Ignores("worker", "Tool.exe.exe"));
        Assert.Equal(["Tool"], ComputerTimeConfig.Normalized(new() { Ignore = ["Tool.exe .EXE", ".exe"] }).Ignore);
        Assert.NotNull(ComputerTimeConfig.Invalid(new() { Ignore = ["x" + string.Concat(Enumerable.Repeat(".exe", 65536)) + "y"] }));
        Assert.Null(ComputerTimeConfig.Invalid(new() { Ignore = [string.Concat(Enumerable.Repeat(".exe", 65536))] })); // nothing left: no name at all
        foreach (var bad in new[] { "0", "\"true\"", "null", "{}" })
            Assert.False(JsonSerializer.Deserialize<ComputerTimeConfig>($"{{\"enabled\":{bad}}}", JsonSerializerOptions.Web)!.Enabled);
        Assert.True(JsonSerializer.Deserialize<ComputerTimeConfig>("{\"enabled\":true}", JsonSerializerOptions.Web)!.Enabled);
        Assert.Null(ComputerTimeConfig.Invalid(null));
        Assert.Null(ComputerTimeConfig.Invalid(new() { Ignore = ["chrome"] }));
        Assert.NotNull(ComputerTimeConfig.Invalid(new() { Ignore = [new string('x', 101)] }));
        Assert.NotNull(ComputerTimeConfig.Invalid(new() { Ignore = [.. Enumerable.Range(0, 101).Select(i => "app" + i)] }));
    }

    [Theory]
    [InlineData("javaw", @"""C:\jre\bin\javaw.exe"" -Xmx2G -cp a.jar net.minecraft.client.main.Main --version 1.21")]
    [InlineData("java", @"C:\jdk\bin\java.exe -cp a.jar net.fabricmc.loader.impl.launch.knot.KnotClient")]
    [InlineData("java", @"java.exe @C:\tmp\classpath.txt net.fabricmc.devlaunchinjector.Main")]
    [InlineData("java", "java.exe net.neoforged.devlaunch.Main @clientRunProgramArgs.txt")]
    [InlineData("javaw", "javaw.exe -p libs cpw.mods.bootstraplauncher.BootstrapLauncher --launchTarget forgeclient")]
    [InlineData("JAVAW", "javaw.exe -cp C:/prism/libraries/com/mojang/minecraft/1.21/minecraft-1.21-client.jar Entry")]
    [InlineData("javaw", "javaw.exe -cp a.jar some.launcher.Start --assetIndex 17 --gameDir x")]
    public void MinecraftIsNamedInsteadOfJava(string process, string commandLine) =>
        Assert.Equal("Minecraft", ComputerTime.JavaApp(process, () => commandLine));

    [Theory]
    [InlineData("javaw", @"javaw.exe -jar C:\minecraft\notes.jar")] // only a folder's name
    [InlineData("java", "java.exe -cp a.jar org.example.Main")]
    [InlineData("java", null)] // not readable
    public void OtherJavaProgramsKeepTheirName(string process, string? commandLine) =>
        Assert.Null(ComputerTime.JavaApp(process, () => commandLine));

    [Fact]
    public void OnlyJavasCommandLineIsRead() =>
        Assert.Null(ComputerTime.JavaApp("chrome", () => throw new InvalidOperationException("read")));
}
