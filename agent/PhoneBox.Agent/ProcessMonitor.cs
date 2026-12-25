using System.Collections.Concurrent;
using System.Diagnostics;
#if WINDOWS
using System.Drawing.Imaging;
#endif
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;

namespace PhoneBox.Agent;

public sealed record ProcGroup(string Name, string Title, int Count, double Cpu, double MemMb, bool Locked, bool HasIcon);

/// <param name="Session">Claude Code session name when the instance is a Claude Code session.</param>
/// <param name="Window">Main window title, if any.</param>
/// <param name="Args">Command-line arguments (without the executable path), shortened.</param>
/// <param name="Name">The process's own name; only sent for the processes of an app (Group by app).</param>
public sealed record ProcInstance(int Pid, double Cpu, double MemMb, long? StartedAt, string? Session, string? Window, string? Args, bool Locked,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null);

public sealed record ProcDetail(string Name, string Title, bool Locked, IReadOnlyList<ProcInstance> Instances);

public sealed record KillResult(int Killed, int Failed, string? Error);

/// <summary>
/// Groups processes by name and measures their CPU (%) and memory use. Sampling only runs
/// while the phone is actually asking for the list, to avoid needless load.
/// </summary>
public sealed class ProcessMonitor(ILogger<ProcessMonitor> log, SessionMonitor sessions) : BackgroundService
{
    // Processes Windows needs, or whose termination would break the user session.
#if !WINDOWS
    private static readonly HashSet<string> Protected = UnixProc.Protected;
#else
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsaiso",
        "svchost", "dwm", "fontdrvhost", "sihost", "ctfmon", "explorer", "taskhostw", "audiodg", "spoolsv",
        "Memory Compression", "Secure System", "LsaIso", "conhost", "dllhost", "WUDFHost", "SearchHost",
        "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost", "LockApp", "SecurityHealthService",
        "MsMpEng", "NisSrv", "smartscreen", "RuntimeBroker", "ApplicationFrameHost", "SystemSettingsBroker",
        "PhoneBoxAgent", "adb", "dotnet",
    };
#endif

    private readonly int _session = Process.GetCurrentProcess().SessionId;
    private readonly int _selfPid = Environment.ProcessId;
    private readonly int _cores = Environment.ProcessorCount;
    private readonly ConcurrentDictionary<string, (string Title, string? Path)> _meta = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte[]?> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, string?> _args = new();
    // Group by app: the app row each process belongs to (keyed by pid, checked against the name), the app's title and a
    // program path for its icon, and each program file's product name (Windows)
    private readonly ConcurrentDictionary<int, (string Name, string Key)> _appOf = new();
    private readonly ConcurrentDictionary<string, (string Title, string? Path)> _appMeta = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string?> _product = new(StringComparer.OrdinalIgnoreCase);

    private Dictionary<int, TimeSpan> _lastCpu = [];
    private volatile Dictionary<int, double> _pidCpu = [];
    private long _lastTs;
    private volatile IReadOnlyList<ProcGroup> _groups = [];
    private volatile IReadOnlyList<ProcGroup> _appGroups = [];
    private long _lastRequest;
    private long _lastAppRequest;

    /// <summary>The process list: one row per process name, or with <paramref name="byApp"/> one row per app.</summary>
    public IReadOnlyList<ProcGroup> Snapshot(bool byApp = false)
    {
        Touch();
        if (!byApp || OperatingSystem.IsLinux()) return _groups; // Linux: nothing to group, the plain list is the answer
        Interlocked.Exchange(ref _lastAppRequest, Environment.TickCount64);
        return _appGroups;
    }

    private void Touch() => Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _lastRequest) < 15_000)
            {
                try
                {
                    // On a cold start there is no previous sample to diff against: take a second one right away.
                    if (_lastTs == 0) { Sample(); await Task.Delay(700, ct); }
                    Sample();
                }
                catch (Exception ex) { log.LogDebug("process sampling: {Msg}", ex.Message); }
                await Task.Delay(2000, ct);
            }
            else
            {
                if (_lastTs != 0)
                {
                    _lastCpu = []; // idle: start fresh on the next request
                    _pidCpu = [];
                    _lastTs = 0;
                    _groups = [];
                    _appGroups = [];
                    _args.Clear();
                    _appOf.Clear();
                }
                await Task.Delay(250, ct); // wake up quickly once requests arrive
            }
        }
    }

    /// <summary>For tests and the sampling loop. On macOS includes PID 0 (<c>kernel_task</c>); elsewhere PID 0 is skipped.</summary>
    internal void Sample()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = _lastTs == 0 ? 0 : (now - _lastTs) / (double)Stopwatch.Frequency;
        _lastTs = now;

        var cpuNow = new Dictionary<int, TimeSpan>();
        var pidCpu = new Dictionary<int, double>();
        // Pid is nullable: on macOS kernel_task is PID 0, so 0 cannot mean "unset".
        var acc = new Dictionary<string, (int Count, double Cpu, long Mem, bool Locked, int? Pid)>(StringComparer.OrdinalIgnoreCase);
        // only while a Group by app widget asks: the same processes again, one entry per app
        var apps = Environment.TickCount64 - Interlocked.Read(ref _lastAppRequest) < 15_000
            ? new Dictionary<string, (int Count, double Cpu, long Mem, bool Locked)>(StringComparer.OrdinalIgnoreCase) : null;

        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    // Windows Idle / Unix schedulers use PID 0 with a real name; only macOS needs PID 0 listed (kernel_task).
                    if (p.Id == 0 && !OperatingSystem.IsMacOS()) continue;
#if !WINDOWS
                    var name = MacDisplayName(p);
#else
                    var name = p.ProcessName;
#endif
                    if (string.IsNullOrEmpty(name)) continue;

                    double cpu = 0;
                    try
                    {
                        var t = p.TotalProcessorTime;
                        cpuNow[p.Id] = t;
                        if (elapsed > 0 && _lastCpu.TryGetValue(p.Id, out var prev))
                            cpu = Math.Max(0, (t - prev).TotalSeconds / elapsed / _cores * 100);
                    }
                    catch { /* protected process: CPU time is not readable */ }
                    pidCpu[p.Id] = cpu;

#if !WINDOWS
                    var mem = MacMemoryBytes(p);
#else
                    long mem = 0;
                    try { mem = p.WorkingSet64; } catch { }
#endif

                    // PID 0 (macOS kernel_task) and Protected names stay listed but cannot be ended from the phone.
                    var locked = p.Id == 0 || p.Id == _selfPid || Protected.Contains(name) || !Mine(p);
                    acc.TryGetValue(name, out var a);
                    acc[name] = (a.Count + 1, a.Cpu + cpu, a.Mem + mem, a.Locked || locked, a.Pid ?? p.Id);
                    if (apps is not null)
                    {
                        var key = AppOf(p, name);
                        apps.TryGetValue(key, out var b);
                        // an app row is locked only when none of its processes can be ended; a plain row keeps the
                        // rule of the list by name, so it looks the same whether grouping is on or off
                        apps[key] = (b.Count + 1, b.Cpu + cpu, b.Mem + mem,
                            b.Count == 0 ? locked : ProcessApps.IsApp(key) ? b.Locked && locked : b.Locked || locked);
                    }
                }
                catch { }
            }
        }
        _lastCpu = cpuNow;
        _pidCpu = pidCpu;

        _groups = acc
            .Select(kv =>
            {
                if (!_meta.TryGetValue(kv.Key, out var meta) || meta.Path is null)
                {
                    meta = ReadMeta(kv.Value.Pid ?? 0, kv.Key);
                    if (meta.Path is not null) _meta[kv.Key] = meta;
                }
                return new ProcGroup(kv.Key, meta.Title, kv.Value.Count, Math.Round(kv.Value.Cpu, 1),
                    Math.Round(kv.Value.Mem / 1048576.0), kv.Value.Locked, meta.Path is not null);
            })
            .OrderByDescending(g => g.Cpu)
            .ThenByDescending(g => g.MemMb)
            .ToList();

        if (apps is null)
        {
            // grouping stopped: drop the last answer so turning it on again never shows a minutes-old list
            _appGroups = [];
            return;
        }
        var byName = _groups.ToDictionary(g => g.Name, StringComparer.OrdinalIgnoreCase);
        _appGroups = apps
            .Select(kv =>
            {
                var (count, cpu, mem, locked) = kv.Value;
                if (ProcessApps.IsApp(kv.Key))
                {
                    var path = _appMeta.TryGetValue(kv.Key, out var m) ? m.Path : null;
                    return new ProcGroup(kv.Key, m.Title ?? kv.Key[ProcessApps.Prefix.Length..], count, Math.Round(cpu, 1),
                        Math.Round(mem / 1048576.0), locked, path is not null);
                }
                // a program that belongs to no app keeps its process name, title and icon
                byName.TryGetValue(kv.Key, out var plain);
                return new ProcGroup(kv.Key, plain?.Title ?? kv.Key, count, Math.Round(cpu, 1),
                    Math.Round(mem / 1048576.0), locked, plain?.HasIcon ?? false);
            })
            .OrderByDescending(g => g.Cpu)
            .ThenByDescending(g => g.MemMb)
            .ToList();
    }

    /// <summary>The row of the app a process belongs to (<see cref="ProcessApps.Prefix"/> and its name), or its own name.</summary>
    private string AppOf(Process p, string name)
    {
        if (OperatingSystem.IsLinux()) return name; // Linux stays one row per program
        if (_appOf.TryGetValue(p.Id, out var known) && known.Name == name) return known.Key;
        string? path = null, product = null;
        try
        {
#if WINDOWS
            path = ImagePath(p.Id);
            if (path is not null)
                product = _product.GetOrAdd(path, f => { try { return FileVersionInfo.GetVersionInfo(f).ProductName; } catch { return null; } });
#else
            path = UnixProc.ImagePath(p); // macOS: from the cached ps listing, no process of its own
#endif
        }
        catch { }
        var app = ProcessApps.AppName(path, product);
        var key = app is null ? name : ProcessApps.Prefix + app;
        if (app is not null && path is not null)
        {
            // the row's icon: the main program rather than whichever helper was seen first
            var current = _appMeta.TryGetValue(key, out var m) ? m.Path : null;
            if (ProcessApps.BetterIconPath(app, current, path))
            {
                _appMeta[key] = (app, path);
                if (current is not null) _icons.TryRemove(key, out _);
            }
        }
        _appOf[p.Id] = (name, key);
        return key;
    }

    private static string? ProcName(Process p) =>
#if !WINDOWS
        MacDisplayName(p);
#else
        p.ProcessName;
#endif

    /// <summary>Every process of one app row, with its own name; a plain name matches the processes of no app.</summary>
    private IEnumerable<(Process P, string Name)> ProcessesOfApp(string key)
    {
        foreach (var p in Process.GetProcesses())
        {
            string? own = null;
            try { own = ProcName(p); } catch { }
            if (own is not null && AppOf(p, own).Equals(key, StringComparison.OrdinalIgnoreCase)) yield return (p, own);
            else p.Dispose();
        }
    }

    /// <summary>
    /// Instances of <paramref name="name"/>. On macOS, <see cref="Process.GetProcessesByName"/>
    /// skips processes whose <see cref="Process.ProcessName"/> is empty (including PID 0 /
    /// <c>kernel_task</c>); those are matched with the same recovery as <see cref="Sample"/>.
    /// </summary>
    private static IEnumerable<Process> ProcessesNamed(string name)
    {
        var seen = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName(name))
        {
            seen.Add(p.Id);
            yield return p;
        }
#if !WINDOWS
        if (!OperatingSystem.IsMacOS()) yield break;
        foreach (var p in Process.GetProcesses())
        {
            if (!seen.Add(p.Id)) { p.Dispose(); continue; }
            string? recovered = null;
            try { recovered = MacDisplayName(p); }
            catch { p.Dispose(); continue; }
            if (recovered is not null && recovered.Equals(name, StringComparison.OrdinalIgnoreCase))
                yield return p;
            else
                p.Dispose();
        }
#endif
    }

#if !WINDOWS
    /// <summary>
    /// macOS display name: <see cref="Process.ProcessName"/>, else <c>ps</c> comm, else
    /// <c>kernel_task</c> for PID 0.
    /// </summary>
    private static string? MacDisplayName(Process p)
    {
        var name = p.ProcessName;
        if (!OperatingSystem.IsMacOS()) return string.IsNullOrEmpty(name) ? null : name;
        if (string.IsNullOrEmpty(name)) name = UnixProc.Comm(p.Id) ?? "";
        if (p.Id == 0 && string.IsNullOrEmpty(name)) name = "kernel_task";
        return string.IsNullOrEmpty(name) ? null : name;
    }

    /// <summary>Working set, or on macOS ps RSS / kernel wired when WorkingSet64 is 0.</summary>
    private static long MacMemoryBytes(Process p)
    {
        long mem = 0;
        try { mem = p.WorkingSet64; } catch { }
        if (mem > 0 || !OperatingSystem.IsMacOS()) return mem;
        var rss = UnixProc.RssBytes(p.Id);
        if (rss > 0) return rss;
        return p.Id == 0 ? UnixProc.KernelWiredBytes() : 0;
    }
#endif

    /// <summary>Every instance of a process name, with what identifies each one. With <paramref name="byApp"/> (or an app
    /// row's name) the processes of one app row instead, each with its own name.</summary>
    public ProcDetail Detail(string name, bool byApp = false)
    {
        byApp = !OperatingSystem.IsLinux() && (byApp || ProcessApps.IsApp(name)); // Linux: no app rows
        Touch();
        var claudeByPid = sessions.Snapshot().Where(s => s.Pid is not null)
            .GroupBy(s => s.Pid!.Value)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.Since).First().Name);
        var cpu = _pidCpu;
        var list = new List<ProcInstance>();
        foreach (var (p, own) in byApp ? ProcessesOfApp(name) : ProcessesNamed(name).Select(x => (x, name)))
        {
            using (p)
            {
                try
                {
                    long mem = 0;
#if !WINDOWS
                    mem = MacMemoryBytes(p);
#else
                    try { mem = p.WorkingSet64; } catch { }
#endif
                    long? started = null;
                    try { started = new DateTimeOffset(p.StartTime).ToUnixTimeMilliseconds(); } catch { }
                    string? window = null;
                    try { window = string.IsNullOrWhiteSpace(p.MainWindowTitle) ? null : p.MainWindowTitle; } catch { }
                    var locked = p.Id == 0 || p.Id == _selfPid || Protected.Contains(own) || !Mine(p);
                    list.Add(new ProcInstance(p.Id, Math.Round(cpu.GetValueOrDefault(p.Id), 1), Math.Round(mem / 1048576.0),
                        started, claudeByPid.GetValueOrDefault(p.Id), window, _args.GetOrAdd(p.Id, ReadArgs), locked, byApp ? own : null));
                }
                catch { }
            }
        }
        (string Title, string? Path) meta = default;
        if (ProcessApps.IsApp(name)) meta = _appMeta.TryGetValue(name, out var am) ? am : (name[ProcessApps.Prefix.Length..], null);
        else if ((!_meta.TryGetValue(name, out meta) || meta.Path is null) && list.Count > 0)
        {
            meta = ReadMeta(list[0].Pid, name);
            if (meta.Path is not null) _meta[name] = meta;
        }
        else if (!_meta.TryGetValue(name, out meta)) meta = (name, null);
        var groupLocked = Protected.Contains(name) || (list.Count > 0 && list.All(i => i.Locked));
        return new ProcDetail(name, meta.Title, groupLocked,
            list.OrderByDescending(i => i.Cpu).ThenByDescending(i => i.MemMb).ToList());
    }

    /// <summary>Terminates every unprotected process with this name in the current user session.</summary>
    public KillResult Kill(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return new(0, 0, "no name given");
        if (ProcessApps.IsApp(name)) return new(0, 0, "an app's processes are ended one at a time");
        if (Protected.Contains(name)) return new(0, 0, $"{name} is protected and cannot be terminated");

        int killed = 0, failed = 0;
        // Same recovered-name match as the process list / Detail, so every listed instance is considered.
        foreach (var p in ProcessesNamed(name))
        {
            using (p)
            {
#if !WINDOWS
                var resolved = MacDisplayName(p) ?? "";
#else
                var resolved = p.ProcessName;
#endif
                // Check the resolved process name (not the request spelling) so case variants cannot bypass Protected.
                if (p.Id == 0 || p.Id == _selfPid || Protected.Contains(resolved) || !Mine(p)) { failed++; continue; }
                try { p.Kill(); killed++; }
                catch { failed++; }
            }
        }
        log.LogInformation("terminated all {Name}: {Killed} ok, {Failed} failed", name, killed, failed);
        if (killed == 0 && failed == 0) return new(0, 0, "process not found");
        return new(killed, failed, killed == 0 ? "access denied (it may be running as administrator)" : null);
    }

    /// <summary>
    /// Terminates a single process together with its child processes. Every descendant passes the same checks as the
    /// process itself (protected names, other sessions or users, the agent): those are left running. Process.Kill's
    /// own tree mode checks none of that, so it would end, say, a protected dotnet or adb started from a terminal.
    /// </summary>
    public KillResult KillPid(int pid)
    {
        if (pid == 0) return new(0, 0, "PID 0 is protected and cannot be terminated");
        if (pid == _selfPid) return new(0, 0, "that is the PhoneBox agent itself");
        Process p;
        try { p = Process.GetProcessById(pid); }
        catch { return new(0, 0, "process not found"); }
        using (p)
        {
#if !WINDOWS
            var name = MacDisplayName(p) ?? "";
#else
            var name = p.ProcessName;
#endif
            if (Protected.Contains(name)) return new(0, 0, $"{name} is protected and cannot be terminated");
            if (!Mine(p)) return new(0, 0, "process belongs to another session or user");
            var descendants = Descendants(pid);
            try { p.Kill(); }
            catch (Exception ex) { return new(0, 1, "could not terminate: " + ex.Message); }
            int killed = 1, skipped = 0;
            foreach (var d in descendants)
            {
                try
                {
                    using var c = Process.GetProcessById(d);
#if !WINDOWS
                    var childName = MacDisplayName(c) ?? "";
#else
                    var childName = c.ProcessName;
#endif
                    if (d == _selfPid || Protected.Contains(childName) || !Mine(c)) { skipped++; continue; }
                    c.Kill();
                    killed++;
                }
                catch (ArgumentException) { } // already gone
                catch { skipped++; }
            }
            log.LogInformation("terminated {Name} (pid {Pid}) and {Children} child processes ({Skipped} left running)", name, pid, killed - 1, skipped);
            return new(killed, skipped, null);
        }
    }

    /// <summary>
    /// Every process below <paramref name="root"/>. A child counts only if it started after its parent, so a parent
    /// PID that Windows or Unix has since given to an unrelated process does not pull that process in.
    /// </summary>
    public static List<int> Descendants(int root)
    {
        var started = new Dictionary<int, DateTime>();
        var children = new Dictionary<int, List<int>>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try { started[p.Id] = p.StartTime; } catch { continue; } // not readable: not ours to end anyway
                if (ParentPid(p.Id) is { } parent && parent != p.Id)
                    (children.TryGetValue(parent, out var list) ? list : children[parent] = []).Add(p.Id);
            }
        }
        var result = new List<int>();
        var seen = new HashSet<int> { root };
        var queue = new Queue<int>([root]);
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            if (!children.TryGetValue(parent, out var kids) || !started.TryGetValue(parent, out var parentStart)) continue;
            foreach (var kid in kids)
                if (started[kid] >= parentStart && seen.Add(kid)) { result.Add(kid); queue.Enqueue(kid); }
        }
        return result;
    }

    /// <summary>Windows: same logon session as the agent. Linux / macOS: same user.</summary>
    private bool Mine(Process p)
    {
#if WINDOWS
        return p.SessionId == _session;
#else
        return UnixProc.IsOwn(p.Id);
#endif
    }

    public byte[]? Icon(string name)
    {
        if (_icons.TryGetValue(name, out var cached) && cached is not null) return cached;
        var meta = default((string Title, string? Path));
        if (ProcessApps.IsApp(name)) _appMeta.TryGetValue(name, out meta);
        else if (!_meta.TryGetValue(name, out meta) || meta.Path is null)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    if (meta.Path is null)
                    {
                        try { meta = ReadMeta(p.Id, name); } catch { }
                        if (meta.Path is not null) _meta[name] = meta;
                    }
                }
            }
        }
        byte[]? png = null;
#if !WINDOWS
        png = UnixProc.Icon(name, meta.Path);
#else
        if (meta.Path is not null)
        {
            try
            {
                using var ico = System.Drawing.Icon.ExtractAssociatedIcon(meta.Path);
                if (ico is not null)
                {
                    using var bmp = ico.ToBitmap();
                    using var ms = new MemoryStream();
                    bmp.Save(ms, ImageFormat.Png);
                    png = ms.ToArray();
                }
            }
            catch { }
        }
#endif
        if (png is not null) _icons[name] = png;
        return png;
    }

    /// <summary>The name people know a process by (its file description on Windows), or the process name.</summary>
    internal static string Title(int pid, string name)
    {
        try { return ReadMeta(pid, name).Title; } catch { return name; }
    }

    private static (string Title, string? Path) ReadMeta(int pid, string name)
    {
#if !WINDOWS
        string? upath = null;
        try { using var up = Process.GetProcessById(pid); upath = UnixProc.ImagePath(up); } catch { }
        return (UnixProc.Title(name, upath), upath);
#else
        var path = ImagePath(pid);
        var title = name;
        if (path is not null)
        {
            try
            {
                var desc = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
                if (!string.IsNullOrEmpty(desc) && desc.Length <= 40) title = desc;
            }
            catch { }
        }
        return (title, path);
#endif
    }

    internal static string? ShortenArgs(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        cmd = cmd.Trim();
        // drop the executable (quoted or not)
        var rest = cmd.StartsWith('"') ? cmd[(cmd.IndexOf('"', 1) is var q && q > 0 ? q + 1 : cmd.Length)..]
                                      : cmd[(cmd.IndexOfAny([' ', '\t']) is var s && s > 0 ? s : cmd.Length)..];
        rest = rest.Trim();
        if (rest.Length == 0) return null;
        return rest.Length > 140 ? rest[..137] + "…" : rest;
    }

#if WINDOWS
    /// <summary>The parent's PID (PROCESS_BASIC_INFORMATION.InheritedFromUniqueProcessId), or null.</summary>
    private static int? ParentPid(int pid)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == 0) return null;
        var size = 6 * IntPtr.Size;
        var buf = Marshal.AllocHGlobal(size);
        try { return NtQueryInformationProcess(h, 0 /* ProcessBasicInformation */, buf, size, out _) == 0 ? (int)Marshal.ReadIntPtr(buf, 5 * IntPtr.Size) : null; }
        finally { Marshal.FreeHGlobal(buf); CloseHandle(h); }
    }

    private static string? ImagePath(int pid)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == 0) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>A process's arguments, shortened for the phone.</summary>
    private static string? ReadArgs(int pid) => ShortenArgs(CommandLine(pid));

    /// <summary>Reads a process's whole command line (ProcessCommandLineInformation), or null.</summary>
    internal static string? CommandLine(int pid)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == 0) return null;
        try
        {
            NtQueryInformationProcess(h, 60 /* ProcessCommandLineInformation */, 0, 0, out var len);
            if (len <= 0 || len > 1 << 20) return null;
            var buf = Marshal.AllocHGlobal(len);
            try
            {
                if (NtQueryInformationProcess(h, 60, buf, len, out _) != 0) return null;
                var chars = (ushort)Marshal.ReadInt16(buf) / 2; // UNICODE_STRING.Length is an unsigned USHORT in bytes
                return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buf, IntPtr.Size), chars);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return null; }
        finally { CloseHandle(h); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(nint h, int flags, StringBuilder name, ref int size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint h, int infoClass, nint info, int length, out int returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint h);
#else
    private static string? ReadArgs(int pid) => UnixProc.Args(pid);
    private static int? ParentPid(int pid) => UnixProc.ParentPid(pid);
#endif
}
