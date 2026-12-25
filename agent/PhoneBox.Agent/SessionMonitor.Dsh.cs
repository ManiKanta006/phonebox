using System.Collections.Concurrent;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// DSH (DeepSeek Harness) sessions, read from the session logs it writes: one directory per session under
/// <c>$DSH_HOME/sessions/&lt;workspace&gt;/session-&lt;id&gt;/session.v4.jsonl.zstd</c>. Each file is a zstd stream of
/// JSON lines: a header, then one event per line. The log holds the prompts and replies, so reading it is opt-in, like
/// the other agents that store a conversation on disk.
/// </summary>
public sealed partial class SessionMonitor
{
    /// <summary>How far back a DSH session still shows on the phone.</summary>
    private static readonly TimeSpan DshWindow = TimeSpan.FromHours(12);

    // The files are tens of kilobytes; these bound one read in case a log is huge or damaged.
    // Read whole files: a zstd stream cut in the middle throws, which would drop the session from the list instead of
    // showing it. DSH's logs are tens of kilobytes; this ceiling only stops a runaway file.
    private const long MaxDshCompressedBytes = 8L * 1024 * 1024;
    // A large log is worked on by DSH all the time: re-decoding it on every two-second poll would cost more than the
    // display is worth. At most one fresh read per ten seconds for files over this size.
    private const long DshLargeCompressedBytes = 1L * 1024 * 1024;
    private const long DshLargeRereadMs = 10_000;
    // How much of an oversized log is read from its end: the frames DSH appended last, where the current state and the
    // newest events are.
    private const long DshTailWindowBytes = 4L * 1024 * 1024;
    private const int MaxDshChars = 4 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, (DateTime LastWrite, long Length, DshDetails Details)> _dshDetails = new();
    private readonly ConcurrentDictionary<string, long> _dshLargeReadAt = new();
    // session id -> its log file, for the phone's conversation panel
    private readonly ConcurrentDictionary<string, string> _dshPaths = new();
    private string? _dshRoot;
    private long _nextDshDiscovery;
    private string[] _dshFiles = [];

    /// <summary>What one DSH session log says, as far as the phone needs it.</summary>
    internal sealed record DshDetails(string Id, string Cwd, long CreatedAt, string? Title, string? Model, string? Effort,
        long? ContextWindow, string Status, string? WaitingFor, long? TurnStartedAt, string? Outcome, string? LastTool,
        long LastActivityAt, long? TotalTokens = null, long? InputTokens = null, long? OutputTokens = null,
        long? CachedInputTokens = null);

    /// <summary>
    /// Where DSH keeps its session logs: the configured home when there is one (so a machine with several DSH homes
    /// reads the one it means), else <c>$DSH_HOME</c>, else <c>~/.dsh</c>. A value that already ends in "sessions" is
    /// taken as the folder itself.
    /// </summary>
    internal static string DshSessionsRoot(string? configuredHome = null)
    {
        var home = configuredHome?.Trim();
        if (string.IsNullOrEmpty(home))
        {
            home = Environment.GetEnvironmentVariable("DSH_HOME")?.Trim();
            if (string.IsNullOrEmpty(home)) home = Path.Combine(Home, ".dsh");
        }
        // `dsh.home` is the same setting the plugin discovery uses; "~/dsh" must mean the user's home there too.
        var normalized = DshSourceDiscovery.NormalizeHome(home);
        if (normalized is not null) home = normalized;
        return string.Equals(Path.GetFileName(home.TrimEnd('\\', '/')), "sessions", StringComparison.OrdinalIgnoreCase)
            ? home : Path.Combine(home, "sessions");
    }

    internal IEnumerable<AgentSession> ReadDsh(string? sessionsRoot = null, bool titles = false, string? home = null)
    {
        var root = sessionsRoot ?? DshSessionsRoot(home);
        if (!Directory.Exists(root)) yield break;
        var cutoff = DateTime.UtcNow - DshWindow;
        if (_dshRoot != root || Environment.TickCount64 >= _nextDshDiscovery)
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 2,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            _dshFiles = new DirectoryInfo(root).EnumerateFiles("session.v4.jsonl.zstd", options)
                .Where(f => f.LastWriteTimeUtc > cutoff).Select(f => f.FullName).ToArray();
            _dshRoot = root;
            _nextDshDiscovery = Environment.TickCount64 + 30_000;
        }
        var files = _dshFiles.Select(p => new FileInfo(p)).Where(f => f.Exists && f.LastWriteTimeUtc > cutoff).ToArray();
        var active = files.Select(f => f.FullName).ToHashSet();
        foreach (var stale in _dshDetails.Keys.Where(p => !active.Contains(p))) _dshDetails.TryRemove(stale, out _);
        foreach (var stale in _dshLargeReadAt.Keys.Where(p => !active.Contains(p))) _dshLargeReadAt.TryRemove(stale, out _);
        foreach (var stale in _dshPaths.Where(kv => !active.Contains(kv.Value)).ToList())
            if (_dshPaths.TryRemove(stale.Key, out _)) DshTranscript.ForgetPath(stale.Value);

        foreach (var f in files)
        {
            var nowTick = Environment.TickCount64;
            var large = f.Length > DshLargeCompressedBytes;
            DshDetails d;
            try
            {
                _dshDetails.TryGetValue(f.FullName, out var cached);
                var fresh = cached.Details is not null && cached.LastWrite == f.LastWriteTimeUtc && cached.Length == f.Length;
                // Large files change while a turn runs; read them at most every ten seconds, using the last good
                // details in between. A file that shrank/grew is still a cache hit only until that deadline.
                var readTooSoon = large && _dshLargeReadAt.TryGetValue(f.FullName, out var lastLargeRead)
                    && nowTick - lastLargeRead < DshLargeRereadMs;
                var throttled = readTooSoon && cached.Details is not null;
                if (fresh || throttled)
                    d = cached.Details;
                else if (readTooSoon)
                    continue; // a failed first read is still inside its pause and there is no last good row to use
                else
                {
                    d = ReadDshDetails(f.FullName);
                    _dshDetails[f.FullName] = (f.LastWriteTimeUtc, f.Length, d);
                    if (large) _dshLargeReadAt[f.FullName] = nowTick;
                }
            }
            catch
            {
                // DSH is writing that frame right now, so the read can throw mid-stream: keep the last details read for
                // this log instead of dropping the row, and leave the cache untouched so the next poll reads it again.
                // A large log waits the same ten seconds after a failed read instead of retrying every poll.
                if (large) _dshLargeReadAt[f.FullName] = nowTick;
                if (!_dshDetails.TryGetValue(f.FullName, out var last)) continue;
                d = last.Details;
            }
            _dshPaths[d.Id] = f.FullName;
            // A waiting session writes nothing for as long as it waits, so give it longer than a working one before
            // treating the quiet log as no longer live. A turn that never ended is then shown as idle.
            var staleAfter = d.Status == "waiting" ? TimeSpan.FromMinutes(30) : TimeSpan.FromMinutes(10);
            var age = DateTime.UtcNow - f.LastWriteTimeUtc;
            var stale = age > staleAfter;
            var status = stale ? "idle" : d.Status;
            var project = d.Cwd.Length > 0 ? Path.GetFileName(d.Cwd.TrimEnd('\\', '/')) : "dsh";
            if (project.Length == 0) project = "dsh";
            var shortId = d.Id.StartsWith("session-", StringComparison.Ordinal) ? d.Id["session-".Length..] : d.Id;
            var tail = shortId.Length >= 4 ? shortId[..4] : shortId;
            // The name is the project and the id: the title DSH draws is the user's first prompt, so it travels only as
            // the title and only while that switch is on (the row must not carry the prompt in its name).
            var name = $"{project.ToLowerInvariant()}-{tail}";
            yield return new AgentSession("dsh:" + d.Id, "dsh", name, project, status,
                stale ? null : d.WaitingFor, d.LastActivityAt, d.CreatedAt, Model: d.Model, Effort: d.Effort,
                ContextWindow: d.ContextWindow, TurnStartedAt: stale ? null : d.TurnStartedAt, Outcome: d.Outcome,
                LastTool: d.LastTool, Title: titles ? d.Title : null, UntitledName: name, TotalTokens: d.TotalTokens,
                InputTokens: d.InputTokens, OutputTokens: d.OutputTokens, CachedInputTokens: d.CachedInputTokens);
        }
    }

    private static DshDetails ReadDshDetails(string path)
    {
        using var file = SharedFile.OpenRead(path);
        // Up to the compressed ceiling the whole log is streamed line by line: turns, approvals and token sums are
        // then complete, without keeping the decoded text. Above it only the header and the tail state are known.
        var partial = file.Length > MaxDshCompressedBytes;
        string? headerLine = null;
        string? headText = null;
        IEnumerable<string> lines;
        if (!partial)
        {
            lines = DshZstd.ReadLines(file, 0);
        }
        else
        {
            var head = DshZstd.Read(file, 0, MaxDshChars, out _);
            headText = head;
            headerLine = head.Split('\n')[0];
            var from = DshZstd.FrameStartAtOrAfter(file, file.Length - DshTailWindowBytes);
            lines = from >= 0 ? DshZstd.ReadLines(file, from) : Array.Empty<string>();
        }

        var id = ""; var cwd = ""; long createdAt = 0;
        void ReadHeader(JsonElement h)
        {
            if (JStr(h, "type") != "session") return;
            id = JStr(h, "id") ?? "";
            cwd = JStr(h, "cwd") ?? "";
            if (h.TryGetProperty("createdAt", out var ca) && ca.ValueKind == JsonValueKind.Number
                && ca.TryGetInt64(out var c)) createdAt = c;
        }
        if (headerLine is not null)
        {
            try { using var hdoc = JsonDocument.Parse(headerLine); ReadHeader(hdoc.RootElement); }
            catch (JsonException) { /* the header line is still being written */ }
        }

        string? title = null, model = null, effort = null, outcome = null, lastTool = null;
        long? contextWindow = null, turnStartedAt = null;
        var openTurn = false;
        var pendingApprovals = 0;
        long lastActivity = 0;

        // DSH reports the usage of each assistant message, so a whole-file session's totals are their sum.
        long totalTokens = 0, inputTokens = 0, outputTokens = 0, cachedTokens = 0;
        var sawUsage = false;
        // For a log over the compressed ceiling, the title and model are near the beginning, while the tail only
        // carries the current turn state. Read those two values from the retained head, then let the tail override.
        if (headText is not null)
        {
            foreach (var line in headText.Split('\n'))
            {
                if (!line.Contains("\"session/title\"", StringComparison.Ordinal)
                    && !line.Contains("\"request/header\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var hdoc = JsonDocument.Parse(line);
                    var he = hdoc.RootElement;
                    if (he.ValueKind != JsonValueKind.Object) continue;
                    if (!he.TryGetProperty("data", out var hdata) || hdata.ValueKind != JsonValueKind.Object) continue;
                    switch (JStr(he, "type"))
                    {
                        case "session/title":
                            title = JStr(hdata, "title") ?? title;
                            break;
                        case "request/header":
                            if (hdata.TryGetProperty("header", out var hh) && hh.ValueKind == JsonValueKind.Object
                                && hh.TryGetProperty("config", out var hc) && hc.ValueKind == JsonValueKind.Object)
                            {
                                model = JStr(hc, "model");
                                effort = JStr(hc, "reasoningEffort");
                            }
                            break;
                    }
                }
                catch (JsonException) { /* the retained head may end in the middle of a line */ }
            }
        }

        foreach (var line in lines)
        {
            if (line.Length == 0) continue;
            JsonDocument? lineDoc;
            try { lineDoc = JsonDocument.Parse(line); } catch { continue; }
            using var lineJson = lineDoc;
            var e = lineJson.RootElement;
            if (e.ValueKind != JsonValueKind.Object) continue;
            var type = JStr(e, "type");
            if (type is null) continue;
            if (type == "session") { ReadHeader(e); continue; }
            if (e.TryGetProperty("time", out var tm) && tm.ValueKind == JsonValueKind.Number
                && tm.TryGetInt64(out var t)) lastActivity = Math.Max(lastActivity, t);
            var data = e.TryGetProperty("data", out var d) ? d : default;
            switch (type)
            {
                case "session/title":
                    title = JStr(data, "title") ?? title;
                    break;
                case "request/header":
                    // The header names the model each request was sent with; the last one is what the session is using now
                    // (a session started on one model and continued on another must not keep showing the first).
                    if (data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("header", out var header) && header.ValueKind == JsonValueKind.Object
                        && header.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
                    {
                        model = JStr(cfg, "model");
                        effort = JStr(cfg, "reasoningEffort");
                        // maxTokens in the header is the request's output cap, not the context size.
                    }
                    break;
                case "request/context":
                    // DSH states the context size it sent the request with here; the last one is the current one.
                    if (data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("contextWindow", out var cw) && cw.ValueKind == JsonValueKind.Number
                        && cw.TryGetInt64(out var cws))
                        contextWindow = cws;
                    break;
                case "turn/start":
                    openTurn = true;
                    // A turn cannot begin while an approval is open; a large log may have an earlier ask whose
                    // decision was in the unread middle.
                    pendingApprovals = 0;
                    // the previous turn's outcome is not this one's: a turn that starts and never ends is not "completed"
                    outcome = null;
                    turnStartedAt = lastActivity > 0 ? lastActivity : null;
                    break;
                case "turn/end":
                    openTurn = false;
                    // Likewise a turn cannot end while an approval is open, so clear any ask that began before the
                    // retained frames.
                    pendingApprovals = 0;
                    turnStartedAt = null;
                    outcome = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("reason", out var reason)
                        ? JStr(reason, "kind") : null;
                    break;
                case "approval/asked":
                    pendingApprovals++;
                    break;
                case "approval/decided":
                    if (pendingApprovals > 0) pendingApprovals--;
                    break;
                case "tool/call":
                    lastTool = JStr(data, "name") ?? lastTool;
                    break;
                case "assistant/message":
                    if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("usage", out var usage)
                        && usage.ValueKind == JsonValueKind.Object)
                    {
                        var total = JLong(usage, "totalTokens");
                        var input = JLong(usage, "inputTokens");
                        var output = JLong(usage, "outputTokens");
                        var cached = JLong(usage, "cacheReadTokens");
                        if (total is not null || input is not null || output is not null || cached is not null) sawUsage = true;
                        totalTokens += total ?? 0;
                        inputTokens += input ?? 0;
                        outputTokens += output ?? 0;
                        cachedTokens += cached ?? 0;
                    }
                    break;
            }
        }

        // An approval nobody answered yet is the one state the operator has to act on, so it outranks a running turn.
        var status = pendingApprovals > 0 ? "waiting" : openTurn ? "busy" : "idle";
        return new DshDetails(id, cwd, createdAt, title, model, effort, contextWindow, status,
            pendingApprovals > 0 ? "approval" : null, turnStartedAt, outcome, lastTool, lastActivity,
            sawUsage && !partial ? totalTokens : null, sawUsage && !partial ? inputTokens : null,
            sawUsage && !partial ? outputTokens : null, sawUsage && !partial ? cachedTokens : null);
    }

    /// <summary>The log of one DSH session the monitor currently sees, for its conversation panel.</summary>
    public string? DshLogPath(string sessionId)
    {
        var key = sessionId.StartsWith("dsh:", StringComparison.Ordinal) ? sessionId["dsh:".Length..] : sessionId;
        return _dshPaths.TryGetValue(key, out var path) ? path : null;
    }

    /// <summary>Forget everything read from the DSH folder, for when the switch is turned off.</summary>
    internal void ClearDshCache()
    {
        _dshDetails.Clear();
        _dshLargeReadAt.Clear();
        _dshPaths.Clear();
        DshTranscript.Clear();
        _dshFiles = [];
        _dshRoot = null;
        _nextDshDiscovery = 0;
    }

    private static string? JStr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static long? JLong(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetInt64(out var n) ? n : null;
}
