using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>Computer time (Settings › General). Off by default: only this switch, on this computer, starts the recording.</summary>
public sealed class ComputerTimeConfig
{
    public const int DefaultIdleMin = 5, MaxIdleMin = 60, MaxIgnored = 100, MaxName = 100;

    /// <summary>Only a JSON true records: a malformed value is off, and never keeps an earlier "on" running.</summary>
    [JsonConverter(typeof(OptInBoolJsonConverter))]
    public bool Enabled { get; set; }
    /// <summary>Minutes without the keyboard or the mouse after which the time stops counting (1..60).</summary>
    public int IdleMin { get; set; } = DefaultIdleMin;
    /// <summary>Apps never recorded, by the name Settings shows ("Google Chrome") or the process name ("chrome").</summary>
    public List<string> Ignore { get; set; } = [];

    /// <summary>Why typed settings cannot be saved, or null. An ignored app must never be dropped from the list quietly.</summary>
    public static string? Invalid(ComputerTimeConfig? c)
    {
        var names = (c?.Ignore ?? []).Select(Name).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count > MaxIgnored) return $"Computer time: at most {MaxIgnored} apps can be ignored";
        return names.FirstOrDefault(n => n.Length > MaxName) is { } name
            ? $"Computer time: \"{name[..30]}…\" is longer than {MaxName} characters" : null;
    }

    public static ComputerTimeConfig Normalized(ComputerTimeConfig? c)
    {
        c ??= new();
        c.IdleMin = c.IdleMin < 1 ? DefaultIdleMin : Math.Min(c.IdleMin, MaxIdleMin);
        c.Ignore = (c.Ignore ?? []).Select(Name).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return c;
    }

    /// <summary>A name as it is compared: a pasted path becomes its file name, and ".exe" may be left out.</summary>
    private static string Name(string? text)
    {
        var s = (text ?? "").Trim().Trim('"').Trim();
        s = s[(s.LastIndexOf('\\') + 1)..];
        // all of them, since a saved name is cleaned again when it is read; one copy at the end, whatever the input's length
        var end = s.Length;
        while (s.AsSpan(0, end).EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) end = s.AsSpan(0, end - 4).TrimEnd().Length;
        return s[..end];
    }

    public bool Ignores(string process, string title) =>
        Ignore.Any(i => i.Equals(process, StringComparison.OrdinalIgnoreCase) || i.Equals(Name(title), StringComparison.OrdinalIgnoreCase));
}

/// <summary>The app in front: its process name and the name people know it by.</summary>
public sealed record FrontApp(string Process, string Title);

/// <summary>
/// Computer time widget: how long each app was in front, per day. Off until Settings › General › Computer time is switched
/// on. Every few seconds it looks at the app in front, and counts the time since the last look only while the computer is
/// in use: not when nobody has touched it for a while, when the session is locked or when it slept in between.
/// Kept in computer-time.json next to the settings: process names, their display names and seconds per day for
/// <see cref="KeepDays"/> days. Never a window title, an address, a document or a path, and none of it is logged.
/// Windows only for now: elsewhere the widget says so.
/// </summary>
public sealed partial class ComputerTime : BackgroundService
{
    internal const string WidgetType = "computer-time";
    internal const int KeepDays = 30, WeekDays = 7, MaxApps = 12, DefaultApps = 5;
    internal static readonly TimeSpan Step = TimeSpan.FromSeconds(5);
    /// <summary>A longer pause between two looks is sleep or a stalled agent, not use: none of it counts.</summary>
    internal static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(15);
    /// <summary>What a crash can lose. A lock, a sleep after idling and a normal stop save at once.</summary>
    internal static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(1);
    /// <summary>A computer whose clock was lost starts years back: nothing is recorded or deleted until it is set.</summary>
    private static bool Plausible(DateTime now) => now.Year >= 2026;

    private readonly ConfigStore _config;
    private readonly ILogger _log;
    private readonly string _path;

    // the computer, replaced by the tests
    internal bool Supported { get; init; } = SupportedHere;
    internal Func<DateTime> Now { get; init; } = () => DateTime.Now;
    /// <summary>A clock that only goes forward: setting the time or daylight saving never adds or removes use.</summary>
    internal Func<TimeSpan> Uptime { get; init; } = () => TimeSpan.FromMilliseconds(Environment.TickCount64);
    internal Func<double> IdleSeconds { get; init; } = Idle.Seconds;
    internal Func<bool> Locked { get; init; } = LockedNow;
    internal Func<FrontApp?> Front { get; init; } = FrontNow;

    private readonly Lock _gate = new();
    // day → app → seconds. By both names: two programs can share a process name ("launcher"), and ignoring one leaves the other
    private readonly SortedDictionary<DateOnly, Dictionary<FrontApp, double>> _days = [];
    private (TimeSpan At, FrontApp? App)? _last; // the last look; null when the time since then must not count
    private bool _loaded, _dirty;
    private bool _saveNow; // something was deleted: it goes from the disk at the next look, not within SaveEvery
    private TimeSpan _savedAt;

    public ComputerTime(ConfigStore config, ILogger<ComputerTime> log)
    {
        _config = config;
        _log = log;
        _path = Path.Combine(config.DataDir, "computer-time.json");
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!Supported) return;
        while (!ct.IsCancellationRequested)
        {
            try { Look(); }
            catch (Exception ex) { _log.LogWarning("computer time: {Msg}", ex.Message); }
            await Task.Delay(Step, ct);
        }
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        lock (_gate) Save();
    }

    /// <summary>One look at the computer. Also runs while recording is off, so old days still go.</summary>
    internal void Look()
    {
        var c = _config.Get().ComputerTime;
        var now = Now();
        lock (_gate)
        {
            if (!Plausible(now) || !Load()) { _last = null; return; }
            Tidy(c, DateOnly.FromDateTime(now));
            if (!c.Enabled) { _last = null; if (_dirty) Save(); return; }
        }

        // asked outside the lock: the phone's request never waits for Windows
        var inUse = !Locked() && IdleSeconds() < c.IdleMin * 60;
        var app = inUse ? Front() : null;
        if (app is not null && c.Ignores(app.Process, app.Title)) app = null;
        var at = Uptime();

        lock (_gate)
        {
            // the app seen last time was in front until now. Null after Clear, so nothing from before it comes back
            if (inUse && _last is { App: { } was } last && at - last.At is var spent && spent > TimeSpan.Zero && spent <= MaxGap)
            {
                var day = DateOnly.FromDateTime(now);
                if (!_days.TryGetValue(day, out var apps)) _days[day] = apps = [];
                apps[was] = apps.GetValueOrDefault(was) + spent.TotalSeconds;
                _dirty = true;
            }
            _last = (at, app);
            if (_dirty && (_saveNow || !inUse || at - _savedAt >= SaveEvery)) { _savedAt = at; Save(); }
        }
    }

    /// <summary>Removes the days past <see cref="KeepDays"/> and what was recorded of an app that is now ignored.</summary>
    private void Tidy(ComputerTimeConfig c, DateOnly today)
    {
        // a day ahead can be real (a trip west); more is left over from a clock that was wrong
        foreach (var d in _days.Keys.Where(d => today.DayNumber - d.DayNumber >= KeepDays || d.DayNumber > today.DayNumber + 1).ToList())
            _dirty = _saveNow = _days.Remove(d);
        foreach (var apps in _days.Values)
            foreach (var a in apps.Keys.Where(a => c.Ignores(a.Process, a.Title)).ToList())
                _dirty = _saveNow = apps.Remove(a);
        foreach (var d in _days.Where(d => d.Value.Count == 0).Select(d => d.Key).ToList()) _days.Remove(d);
        if (_last is { App: { } app } last && c.Ignores(app.Process, app.Title)) _last = (last.At, null);
    }

    // ---------------------------------------------------------------- what is shown

    public sealed record AppTime(string Name, long Sec);
    public sealed record Period(long Sec, IReadOnlyList<AppTime> Apps);
    public sealed record DayTime(string Date, long Sec);

    /// <summary>
    /// What one widget shows: the totals and its own number of top apps for today and the last 7 days, and the 7 daily
    /// totals when it draws them. Nothing else goes to the phone, and nothing at all while recording is off.
    /// </summary>
    public (int Status, object Body) State(string? deviceId, string? widget)
    {
        var cfg = _config.Get();
        if (PanelWidgets.Find(cfg, deviceId, widget, WidgetType) is not { } w)
            return (404, new { error = "this Computer time widget isn't on an enabled page of this phone" });
        if (!Supported) return (200, new { supported = false, enabled = false });
        if (!cfg.ComputerTime.Enabled) return (200, new { supported = true, enabled = false });
        var count = Math.Clamp(w.Int("count") ?? DefaultApps, 1, MaxApps);
        var now = Now();
        var today = DateOnly.FromDateTime(now);
        lock (_gate)
        {
            // not read yet, or another program holds the file: unknown is not "nothing recorded"
            if (!_loaded) return (503, new { error = "the recorded times can't be read yet" });
            if (Plausible(now)) Tidy(cfg.ComputerTime, today); // an app ignored a moment ago is already gone
            var week = Enumerable.Range(0, WeekDays).Select(i => today.AddDays(i - WeekDays + 1)).ToList();
            return (200, new
            {
                supported = true,
                enabled = true,
                today = Sum([today], count),
                week = Sum(week, count),
                days = w.Bool("chart") == false ? null
                    : week.Select(d => new DayTime(Key(d), (long)(_days.GetValueOrDefault(d)?.Values.Sum() ?? 0))).ToList(),
            });
        }
    }

    /// <summary>The recorded apps of all kept days, longest first, for Settings (where they can be ignored); null while the file can't be read.</summary>
    public IReadOnlyList<AppTime>? Recorded()
    {
        lock (_gate) return Supported && !_loaded ? null : Sum([.. _days.Keys], int.MaxValue).Apps;
    }

    private Period Sum(IReadOnlyList<DateOnly> days, int count)
    {
        // by display name: the helper processes of one app are one app to the person using it
        var apps = days.SelectMany(d => _days.GetValueOrDefault(d) ?? []).GroupBy(a => a.Key.Title, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Sec: g.Sum(a => a.Value))).OrderByDescending(a => a.Sec).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new((long)apps.Sum(a => a.Sec), apps.Take(count).Select(a => new AppTime(a.Name, (long)a.Sec)).ToList());
    }

    /// <summary>Deletes everything recorded, from memory and from the disk; false when the file could not be deleted (it is tried again).</summary>
    public bool Clear()
    {
        lock (_gate)
        {
            _days.Clear();
            _last = null;
            _loaded = _dirty = _saveNow = true; // also when the file could not be read: there is nothing to keep of it
            return Save();
        }
    }

    // ---------------------------------------------------------------- the file

    private static string Key(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads the file once. False while it cannot be opened (a backup or a virus scanner holds it): nothing is recorded
    /// until then, so a save never replaces days that were not read. A damaged file starts over.
    /// </summary>
    private bool Load()
    {
        if (_loaded) return true;
        string text;
        try { text = File.Exists(_path) ? File.ReadAllText(_path) : ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogDebug("computer time: the file could not be opened: {Msg}", ex.Message);
            return false;
        }
        _loaded = true;
        if (text == "") return true;
        try
        {
            using var doc = JsonDocument.Parse(text);
            foreach (var day in doc.RootElement.GetProperty("days").EnumerateObject())
            {
                if (!DateOnly.TryParseExact(day.Name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) continue;
                var apps = new Dictionary<FrontApp, double>();
                foreach (var process in day.Value.EnumerateObject())
                    foreach (var a in process.Value.EnumerateObject())
                        // a day can be longer than 24 hours (a clock set back), never longer than everything that is kept
                        if (process.Name.Length > 0 && a.Name.Length > 0 && a.Value.TryGetDouble(out var sec) && sec is > 0 and <= KeepDays * 24 * 3600)
                            apps[new(process.Name, a.Name)] = sec;
                if (apps.Count > 0) _days[d] = apps;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            _days.Clear();
            _log.LogWarning("computer time: the recorded times are damaged and start over");
        }
        return true;
    }

    private bool Save()
    {
        if (!_loaded || !_dirty) return true;
        var tmp = _path + ".tmp";
        try
        {
            if (_days.Count == 0) { File.Delete(tmp); File.Delete(_path); }
            else
            {
                AppPaths.WriteAllTextPrivate(tmp, JsonSerializer.Serialize(new
                {
                    // day → process name → display name → seconds
                    days = _days.ToDictionary(d => Key(d.Key), d => d.Value.GroupBy(a => a.Key.Process)
                        .ToDictionary(p => p.Key, p => p.ToDictionary(a => a.Key.Title, a => Math.Round(a.Value)))),
                }));
                File.Move(tmp, _path, overwrite: true);
            }
            _dirty = _saveNow = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogDebug("computer time: not saved, trying again: {Msg}", ex.Message);
            return false;
        }
    }

    // ---------------------------------------------------------------- Java programs

    /// <summary>
    /// The name of a program that runs inside Java, or null when it isn't known: the window belongs to Java itself, whose
    /// file only says "OpenJDK Platform binary". The command line is looked at for this and not kept.
    /// </summary>
    internal static string? JavaApp(string process, Func<string?> commandLine) =>
        process.ToLowerInvariant() is "java" or "javaw" && commandLine() is { } line && Minecraft().IsMatch(line) ? "Minecraft" : null;

    // The game's own classes, options and library folder, those of the mod loaders (also when a mod is run from its source),
    // and the launchers that hand the game its options another way. Not the bare word: any folder can be called that.
    [GeneratedRegex(@"\bnet\.minecraft\.|\bnet\.fabricmc\.|\borg\.quiltmc\.loader\.|\bcpw\.mods\.|\bnet\.minecraftforge\.|\bnet\.neoforged\."
        + @"|\borg\.(prismlauncher|multimc)\.|[\\/]com[\\/]mojang[\\/]minecraft[\\/]|\s-Dminecraft\.|\s--assetIndex\s",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Minecraft();

    // ---------------------------------------------------------------- Windows

#if WINDOWS
    private const bool SupportedHere = true;

    private static (uint Pid, FrontApp App)? _named; // the display name is in the program's file: not read again every few seconds

    private static FrontApp? FrontNow()
    {
        // LockApp: the lock screen, for the moment before the session says it is locked. PickerHost: Windows' own window for
        // choosing a file, which is no app to the person using it
        if (FrontWindow.CurrentApp() is not { } front || front.Process.ToLowerInvariant() is "lockapp" or "pickerhost") return null;
        if (_named is { } n && n.Pid == front.Pid && n.App.Process == front.Process) return n.App;
        var app = new FrontApp(front.Process, JavaApp(front.Process, () => ProcessMonitor.CommandLine((int)front.Pid))
            ?? ProcessMonitor.Title((int)front.Pid, front.Process));
        _named = (front.Pid, app);
        return app;
    }

    /// <summary>The session is locked, or is not the one on the screen (another user signed in, a closed remote desktop).</summary>
    private static bool LockedNow()
    {
        const int sessionInfoEx = 25, currentSession = -1, active = 0, locked = 0;
        if (!WTSQuerySessionInformation(0, currentSession, sessionInfoEx, out var info, out var size)) return false;
        try
        {
            // WTSINFOEX: the level (1), then on an 8-byte boundary the session's id, state and flags
            if (size < 20 || Marshal.ReadInt32(info) != 1) return false;
            return Marshal.ReadInt32(info, 12) != active || Marshal.ReadInt32(info, 16) == locked;
        }
        finally { WTSFreeMemory(info); }
    }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(nint server, int session, int infoClass, out nint buffer, out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint memory);
#else
    private const bool SupportedHere = false;
    private static FrontApp? FrontNow() => null;
    private static bool LockedNow() => false;
#endif
}
