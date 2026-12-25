using System.Globalization;

namespace PhoneBox.Agent;

/// <summary>
/// The AI agents' hooks name the agent's port in their command (<c>http://127.0.0.1:&lt;port&gt;/api/hooks/…</c>). When the
/// installed agent starts on another port than before (#682), the files of each kind of hook that still post to an
/// earlier port are installed again, as the settings page's Install button does, so the prompts keep reaching the phone.
/// A file whose hooks post only to other ports (a development agent's, <c>--port</c>) is left as it is; installing to a
/// file replaces PhoneBox's hooks in it, as that button does.
/// </summary>
internal static class HookPorts
{
    /// <summary>Next to the settings file: the port the installed agent runs on. A second launch opens it (a port saved
    /// since waits for the restart). Written at each start whatever becomes of the hooks' move, which leaves its own
    /// records as they are when it cannot go on.</summary>
    internal const string RunningPortFile = "running-port";

    /// <summary>Next to the settings file: the port the hooks were last moved from, the one the installed agent last
    /// started on.</summary>
    internal const string LastPortFile = "last-port";

    /// <summary>Next to the settings file, while hooks may still post to them: the ports the agent started on before, one
    /// a line, then the names of the kinds whose install failed. Kept until every kind's files were read and moved, so a
    /// move that failed, or a port changed again before it was done, is tried again at each start.</summary>
    internal const string OldPortsFile = "hook-ports";

    /// <summary>The files a kind of hook can be in that can be read now, and how many more it may be in that cannot: a
    /// remembered install in a stopped WSL distro, whose share is not opened (that would start the distro).</summary>
    internal sealed record HookFiles(IReadOnlyList<string> Readable, int Stopped = 0);

    /// <summary>One kind of hook: its files, the endpoints its commands post to, and its Install, which writes only the
    /// files the filter it is given accepts. Manual: endpoints of hooks the user adds by hand, which Install does not
    /// write: one on an earlier port is reported for the user to change, not installed again at every start.</summary>
    internal sealed record Kind(string Name, Func<HookFiles> Files, string[] Endpoints, Func<int, Func<string, bool>, string?> Install,
        string[]? Manual = null);

    /// <summary>The files are the ones the settings page reads for each card (WSL only with watching on or after an
    /// install there), with or without the latest set of hooks: an older install posts to the old port too. A remembered
    /// WSL install is reached also while WSL watching is off, which Install alone leaves as it is.</summary>
    internal static IReadOnlyList<Kind> Kinds(AgentConfig c) =>
    [
        new("Claude Code", () =>
            {
                CheckRecord(ClaudeHook.WslInstallsPath);
                var targets = ClaudeHook.AllTargets(c.Claude);
                return new([.. targets.Where(t => t.Running).Select(t => t.Path)], targets.Count(t => !t.Running));
            },
            [ClaudeHook.Endpoint, ClaudeHook.ContinuedEndpoint, ClaudeHook.StopEndpoint],
            (port, only) => ClaudeHook.ConfigureAll(true, port, c.Claude, only)),
        // one file each: it is installed to only when it posts to an earlier port
        new("Codex", () => new([CodexHook.HooksPath]), [CodexHook.Endpoint],
            (port, _) => CodexHook.Configure(true, port, c.Claude.TimeoutSec)),
        new("Cursor", () =>
            {
                CheckRecord(CursorHook.WslInstallsPath);
                var (running, stopped) = WslHookInstalls.Targets(c.Cursor.WatchWsl, () => WslHomes.Running(),
                    CursorHook.Remembered(CursorHook.WslInstallsPath), ".cursor", "hooks.json");
                return new([CursorHook.HooksPath, .. running], stopped.Count);
            },
            [CursorHook.Endpoint],
            (port, only) => CursorHook.ConfigureAll(true, port, c.Claude.TimeoutSec, c.Cursor.WatchWsl, only)),
        // its Elicitation hook is written by hand (docs/WORKBUDDY.md): Install leaves it as it is
        new("WorkBuddy", () => new([.. WorkBuddyHook.SettingsPaths]), [WorkBuddyHook.Endpoint],
            (port, only) => WorkBuddyHook.Configure(true, port, c.WorkBuddy.TimeoutSec, only), [WorkBuddyHook.ElicitationEndpoint]),
        new("Pi", () => new([.. PiHook.Targets().Select(t => t.Path)]), [PiHook.Endpoint],
            (port, only) => PiHook.ConfigureAll(true, port, c.Claude.TimeoutSec, only: only)),
        new("Antigravity", () => new([AntigravityHook.HooksPath]), [AntigravityHook.Endpoint],
            (port, _) => AntigravityHook.Configure(true, port, c.Claude.TimeoutSec)),
    ];

    /// <summary>The record of the WSL files a hook was installed to must be read: taken as empty, a remembered distro
    /// that still posts to an earlier port would be missed, and the move counted as done. Missing means none.</summary>
    internal static void CheckRecord(string installsPath)
    {
        if (WslHookInstalls.ReadRecord(installsPath, out _) is { } error) throw new IOException(error);
    }

    /// <summary>Notes the port the installed agent runs on in <see cref="RunningPortFile"/>. When that fails, the port
    /// of an earlier start is taken off: a second launch then opens the saved port, which is this one unless another
    /// was saved since.</summary>
    internal static void NoteRunningPort(string configDir, int port, ILogger log)
    {
        var path = Path.Combine(configDir, RunningPortFile);
        try
        {
            if (ReadPort(path) != port) WriteWhole(path, port.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Could not note the agent's port in {Path}: {Error}", path, ex.Message);
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.LogWarning("Could not delete {Path}: {Error}", path, e.Message);
            }
        }
    }

    internal static void Move(string configDir, int port, IReadOnlyList<Kind> kinds, ILogger log)
    {
        var lastPath = Path.Combine(configDir, LastPortFile);
        var oldPath = Path.Combine(configDir, OldPortsFile);
        if (ReadLines(lastPath) is not { } lastLines || ReadLines(oldPath) is not { } pending)
        {
            // there but unreadable: the ports the hooks may post to are not known, so both are left for the next start
            log.LogWarning("Could not read the agent's earlier ports in {Path}: its hooks are looked at again at the next start", configDir);
            return;
        }
        int? lastPort = Ports(lastLines).ToList() is [var lp] ? lp : null;
        // an agent from before #682 always started on 8765
        var last = lastPort ?? AgentEndpoint.DefaultPort;
        var old = Ports(pending).Append(last).Where(p => p != port).Distinct().Order().ToList();
        var again = kinds.Select(k => k.Name).Where(n => pending.Contains(n)).ToHashSet();
        var record = Record(old, again);
        // until last-port names this port, the pending ports stay as they were, this one too: a start on this port
        // that fails to write last-port is not taken as the start the hooks on it were moved at, and a later start on
        // another port still moves them
        var kept = Ports(pending).Union(old).Distinct().Order().ToList();
        try
        {
            // the earlier ports first: a start that ends before the hooks are moved still finds them at the next one
            if (kept.Count > 0 || again.Count > 0) WriteWhole(oldPath, Record(kept, again));
            if (lastPort != port) WriteWhole(lastPath, port.ToString(CultureInfo.InvariantCulture));
            if (old.Count == 0 && again.Count == 0)
            {
                File.Delete(oldPath);
                return;
            }
            if (kept.Count != old.Count) WriteWhole(oldPath, record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Could not note the agent's port in {Path}: {Error}", configDir, ex.Message);
            return;
        }
        var olds = string.Join(", ", old);
        // the earlier ports stay for the next start; failed: the kinds to install again then
        var keep = false;
        var failed = new HashSet<string>();
        // the kinds marked in the file now: a kind is marked before its Install writes, so a start that ends before the
        // last write below, or that write failing, still leaves it to install again (and to make a WSL file owner-only)
        var marked = again.ToHashSet();
        var written = record;
        foreach (var kind in kinds)
        {
            var retry = again.Contains(kind.Name);
            // the files to write: those that post to an earlier port and, for a kind whose install failed before, those
            // on this port too (it may have moved them and then failed, say, to make a WSL file owner-only again);
            // never one whose hooks post only to another agent's port
            List<int> from = retry ? [.. old, port] : old;
            if (from.Count == 0) continue;
            var installing = false;
            try
            {
                var files = kind.Files();
                if (files.Stopped > 0 && old.Count > 0)
                {
                    keep = true;
                    if (retry) failed.Add(kind.Name);
                    log.LogInformation("{Hook} hooks in {Count} stopped WSL distro(s) are checked for port {Old} at a later start",
                        kind.Name, files.Stopped, olds);
                }
                if (kind.Manual is { } manual && old.Count > 0)
                    foreach (var f in files.Readable.Where(f => PostsToNow(f, old, manual)))
                        log.LogWarning("{File} has a {Hook} hook added by hand that still posts to port {Old}: change it to {Port}",
                            f, kind.Name, olds, port);
                if (!files.Readable.Any(f => FilePostsTo(f, from, kind.Endpoints))) continue;
                if (marked.Add(kind.Name))
                {
                    var withMark = Record(old, marked);
                    try { WriteWhole(oldPath, withMark); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // not marked, not installed: its files stay on the earlier port, which the next start finds
                        marked.Remove(kind.Name);
                        keep = true;
                        if (retry) failed.Add(kind.Name);
                        log.LogWarning("{Hook} hooks were not moved from port {Old}: could not note the move in {Path}: {Error}",
                            kind.Name, olds, oldPath, ex.Message);
                        continue;
                    }
                    written = withMark;
                }
                installing = true;
                var error = kind.Install(port, f => PostsToNow(f, from, kind.Endpoints));
                // a file that Install does not write keeps its hook on the old port: tried again next time, not taken as moved
                if (error is null && files.Readable.FirstOrDefault(f => FilePostsTo(f, old, kind.Endpoints)) is { } left)
                    error = $"{left} was not changed";
                if (error is null) log.LogInformation("{Hook} hooks moved from port {Old} to {Port}", kind.Name, olds, port);
                else
                {
                    keep = true;
                    failed.Add(kind.Name);
                    log.LogWarning("{Hook} hooks still post to port {Old}: {Error}. Install them again in Settings", kind.Name, olds, error);
                }
            }
            catch (Exception ex)
            {
                keep = true;
                // a kind whose files could not be read before its install keeps the mark it had
                if (installing || retry) failed.Add(kind.Name);
                log.LogWarning("{Hook} hooks still post to port {Old}: {Error}. Install them again in Settings", kind.Name, olds, ex.Message);
            }
        }
        try
        {
            if (!keep) File.Delete(oldPath);
            else if (Record(old, failed) is var next && next != written) WriteWhole(oldPath, next);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Could not update {Path}: {Error}", oldPath, ex.Message);
        }
    }

    /// <summary>The one port in a file such as <see cref="LastPortFile"/>, or null.</summary>
    internal static int? ReadPort(string path) => ReadPorts(path) is [var port] ? port : null;

    /// <summary>The ports in a file, one a line (other lines are skipped): none when it is missing, null when it is there
    /// but cannot be read.</summary>
    internal static IReadOnlyList<int>? ReadPorts(string path) => ReadLines(path) is { } lines ? [.. Ports(lines)] : null;

    private static IEnumerable<int> Ports(IEnumerable<string> lines) => lines
        .Select(l => int.TryParse(l, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1024 and <= 65535 ? port : 0)
        .Where(p => p != 0);

    // the lines, trimmed and without blank ones: none when the file is missing, null when it cannot be read
    private static IReadOnlyList<string>? ReadLines(string path)
    {
        try { return [.. File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0)]; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Record(IEnumerable<int> ports, IEnumerable<string> kinds) =>
        string.Join('\n', ports.Select(p => p.ToString(CultureInfo.InvariantCulture)).Concat(kinds.Order(StringComparer.Ordinal))) + "\n";

    // written beside it, then moved over it: a failed write leaves the earlier one whole
    private static void WriteWhole(string path, string text)
    {
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>A missing file posts to nothing; one that cannot be read throws, so its move is tried again.</summary>
    private static bool FilePostsTo(string path, IReadOnlyList<int> ports, string[] endpoints)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        return ports.Any(port => PostsTo(text, port, endpoints));
    }

    // Install's filter: a file that cannot be read now is not written (the check after Install then keeps the move to do)
    private static bool PostsToNow(string path, IReadOnlyList<int> ports, string[] endpoints)
    {
        try { return FilePostsTo(path, ports, endpoints); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>True when <paramref name="text"/> posts to one of <paramref name="endpoints"/> on 127.0.0.1:<paramref name="port"/>.</summary>
    internal static bool PostsTo(string text, int port, IEnumerable<string> endpoints) => endpoints.Any(endpoint =>
    {
        var url = "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + endpoint;
        for (var i = text.IndexOf(url, StringComparison.Ordinal); i >= 0; i = text.IndexOf(url, i + 1, StringComparison.Ordinal))
        {
            // the endpoint must end there, as for ClaudeHook.IsOurs: /api/hooks/codex/permission-audit is someone else's
            var end = i + url.Length;
            if (end == text.Length || !IsPathChar(text[end])) return true;
        }
        return false;
    });

    private static bool IsPathChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '~' or '%';
}
