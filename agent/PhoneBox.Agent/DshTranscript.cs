using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// The recent messages and steps of one DSH session, for the phone's session details. The session log holds them: a
/// <c>user/message</c> per prompt, an <c>assistant/message</c> per reply (its content also carries the tool calls), and a
/// <c>tool/result</c> when a call comes back. Off until the user turns on Settings › DeepSeek Harness › "Show the
/// conversation on the phone"; only a session the monitor currently sees is read.
/// </summary>
public static partial class DshTranscript
{
    private const int MaxMessages = 30;
    private const int MaxSteps = 30;
    private const int MaxTextChars = 4_000;
    private const int MaxDetailChars = 600;
    private const long MaxCompressedBytes = 8L * 1024 * 1024; // whole files: a cut zstd stream throws
    // How much of an oversized log is read from its end, where the newest turns are.
    private const long TailWindowBytes = 4L * 1024 * 1024;
    private const int MaxChars = 8 * 1024 * 1024;

    private static readonly ConversationView Empty = new([], []);
    // The log may be between frames while DSH writes it. A failed read must not replace the panel with an empty
    // answer; keep the last good view until the next complete read succeeds. The length and write time let an
    // unchanged log be answered without decoding it again.
    private sealed record CachedView(DateTime LastWrite, long Length, ConversationView View);
    private static readonly ConcurrentDictionary<string, CachedView> LastGood = new();
    // Bumped when the cache is cleared, so a read that was already in flight cannot put the old conversation back.
    private static readonly object Gate = new();
    private static long _generation;

    public static object ForPhone(bool enabled, IReadOnlyList<AgentSession> running, string id, string? logPath, long? asOf = null)
    {
        if (!enabled)
        {
            // Either switch being off drops every cached conversation, not just the one the panel last asked for.
            Clear();
            return new { enabled = false };
        }
        var live = running.FirstOrDefault(s => s.Id == id && s.Tool == "dsh");
        if (live is null || logPath is null || !File.Exists(logPath))
        {
            // A session that is no longer shown, or whose log has gone, must not bring an old conversation back
            // when the same path/read becomes available again.
            if (logPath is not null) ForgetPath(logPath);
            return new { enabled = true, messages = Empty.Messages, steps = Empty.Steps };
        }
        var view = Read(logPath, asOf);
        return new { enabled = true, messages = view.Messages, steps = view.Steps };
    }

    /// <param name="asOf">The <see cref="Generation"/> read before the switches were, so a clear between the two counts too.</param>
    public static ConversationView Read(string path, long? asOf = null)
    {
        var generation = asOf ?? Generation();
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                ForgetPath(path);
                return Empty;
            }
            if (LastGood.TryGetValue(path, out var hit)
                && hit.Length == info.Length && hit.LastWrite == info.LastWriteTimeUtc)
                return hit.View;
            using var file = SharedFile.OpenRead(path);
            // A log that fits is read whole; a larger one is read from its last frames, where the newest turns are, so
            // the panel shows the current conversation instead of the beginning of a long one.
            string text;
            var truncated = false;
            if (file.Length <= MaxCompressedBytes)
            {
                var head = DshZstd.Read(file, 0, MaxChars, out var limitReached);
                truncated = limitReached;
                text = limitReached ? DshZstd.ReadLast(file, 0, MaxChars) : head;
            }
            else
            {
                truncated = true;
                var from = DshZstd.FrameStartAtOrAfter(file, file.Length - TailWindowBytes);
                text = DshZstd.ReadLast(file, from > 0 ? from : 0, MaxChars);
            }
            var view = Parse(text.Split('\n'));
            // A tail can begin inside one huge line (a large tool argument, for example) and yield nothing readable.
            // Do not replace a conversation the user was already reading with an empty answer for the same session.
            if (truncated && view.Messages.Count == 0 && view.Steps.Count == 0)
            {
                lock (Gate)
                {
                    if (_generation != generation) return Empty;
                    if (LastGood.TryGetValue(path, out var prior)
                        && (prior.View.Messages.Count > 0 || prior.View.Steps.Count > 0))
                    {
                        LastGood[path] = new CachedView(info.LastWriteTimeUtc, info.Length, prior.View);
                        return prior.View;
                    }
                }
            }
            lock (Gate)
            {
                if (_generation != generation) return Empty;
                if (LastGood.Count > 128) LastGood.Clear();
                LastGood[path] = new CachedView(info.LastWriteTimeUtc, info.Length, view);
            }
            return view;
        }
        catch
        {
            return LastGood.TryGetValue(path, out var last) ? last.View : Empty;
        }
    }

    internal static long Generation() { lock (Gate) return _generation; }

    /// <summary>Forget one session's cached conversation, for when that session is no longer shown.</summary>
    internal static void ForgetPath(string path)
    {
        lock (Gate)
        {
            LastGood.TryRemove(path, out _);
            _generation++;
        }
    }

    /// <summary>Forget every cached conversation, for when either sharing switch is turned off.</summary>
    internal static void Clear()
    {
        lock (Gate)
        {
            LastGood.Clear();
            _generation++;
        }
    }

    internal static ConversationView Parse(IEnumerable<string> lines)
    {
        var messages = new List<ConversationMessage>();
        var steps = new List<(string Id, string Tool, string? Detail, long At)>();
        var pending = new HashSet<string>(); // tool calls that have not come back yet
        var seen = new HashSet<string>(); // DSH logs a call twice: inside the assistant message and as its own event

        foreach (var line in lines)
        {
            if (line.Length == 0) continue;
            if (!line.Contains("\"user/message\"", StringComparison.Ordinal)
                && !line.Contains("\"assistant/message\"", StringComparison.Ordinal)
                && !line.Contains("\"tool/call\"", StringComparison.Ordinal)
                && !line.Contains("\"tool/result\"", StringComparison.Ordinal)
                && !line.Contains("\"turn/end\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var rec = doc.RootElement;
                if (rec.ValueKind != JsonValueKind.Object) continue;
                var type = JStr(rec, "type");
                var at = rec.TryGetProperty("time", out var tm) && tm.ValueKind == JsonValueKind.Number
                    && tm.TryGetInt64(out var t) ? t : 0;
                if (!rec.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;
                switch (type)
                {
                    case "user/message":
                        // a prompt typed by the user; injected context and subagent traffic carry another source kind
                        if (data.TryGetProperty("source", out var source) && JStr(source, "kind") is { } kind && kind != "user") break;
                        Add("user", data.TryGetProperty("content", out var uc) ? Text(uc) : null, at);
                        break;
                    case "assistant/message":
                        if (!data.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) break;
                        if (!msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) break;
                        foreach (var block in content.EnumerateArray())
                        {
                            switch (JStr(block, "type"))
                            {
                                case "text":
                                    Add("assistant", JStr(block, "text"), at);
                                    break;
                                case "tool-call":
                                    AddStep(JStr(block, "id"), JStr(block, "name"), JStr(block, "arguments"), at);
                                    break;
                            }
                        }
                        break;
                    case "tool/call":
                        AddStep(JStr(data, "callId"), JStr(data, "name"), JStr(data, "arguments"), at);
                        break;
                    case "tool/result":
                        // the id of the call this answers sits on the result's own message, not on the event data
                        var done = data.TryGetProperty("message", out var resultMsg) ? JStr(resultMsg, "toolCallId") : null;
                        done ??= JStr(data, "toolCallId");
                        if (done is not null) pending.Remove(done);
                        break;
                    case "turn/end":
                        pending.Clear(); // a turn that ended cannot have a tool call still running
                        break;
                }
            }
            catch (JsonException) { /* a line still being written */ }
        }

        return new ConversationView(
            messages.Skip(Math.Max(0, messages.Count - MaxMessages)).ToList(),
            steps.Skip(Math.Max(0, steps.Count - MaxSteps))
                .Select(s => new ConversationStep(s.Tool, s.Detail, s.At, pending.Contains(s.Id))).ToList());

        void AddStep(string? id, string? name, string? arguments, long at)
        {
            id ??= Guid.NewGuid().ToString("N");
            if (!seen.Add(id)) return;
            steps.Add((id, name is { Length: > 0 } ? name : "tool", Detail(arguments, name), at));
            pending.Add(id);
        }

        void Add(string role, string? text, long at)
        {
            text = Clean(text);
            if (text is null) return;
            messages.Add(new ConversationMessage(role, text, at));
            if (role == "user") pending.Clear(); // a new prompt means the turn before it is over
        }
    }

    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        return t.Length > MaxTextChars ? t[..MaxTextChars] + "…" : t;
    }

    /// <summary>The text blocks of one content array, joined.</summary>
    private static string? Text(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind != JsonValueKind.Array) return null;
        var parts = new List<string>();
        foreach (var block in content.EnumerateArray())
            if (JStr(block, "type") == "text" && JStr(block, "text") is { Length: > 0 } text) parts.Add(text);
        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    /// <summary>
    /// What `/api/work/conversation` answers for a DSH session: both switches, the rows the monitor is showing (which
    /// is where a session's state comes from) and the log path it recorded.
    /// </summary>
    public static object ForEndpoint(ConfigStore cfg, SessionMonitor sessions, string id)
    {
        var asOf = Generation(); // before the switches: one turned off from here on also stops this answer's cache
        var dsh = cfg.Get().Dsh;
        return ForPhone(dsh.Sessions && dsh.ShareConversation, sessions.Snapshot(), id, sessions.DshLogPath(id), asOf);
    }

    /// <summary>
    /// One line describing what a tool call does: DSH passes its arguments as a JSON string, and the field that names
    /// the work differs per tool, so the common ones are read by name. The result is a file name, the program a
    /// command starts with, or a web host — never a command line (it can carry a token) and never an argument.
    /// </summary>
    private static string? Detail(string? arguments, string? tool = null)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return null;
        JsonElement input;
        try
        {
            using var doc = JsonDocument.Parse(arguments);
            input = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
        if (input.ValueKind != JsonValueKind.Object) return null;
        var file = JStr(input, "file_path") ?? JStr(input, "path") ?? JStr(input, "notebook_path");
        if (file is { Length: > 0 })
        {
            var name = Path.GetFileName(file.TrimEnd('\\', '/'));
            return name.Length > 0 ? name : null;
        }
        if (JStr(input, "url") is { Length: > 0 } url)
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;
        if (JStr(input, "command") is { Length: > 0 } command)
            return tool is not null && (tool.Equals("pwsh", StringComparison.OrdinalIgnoreCase) || tool.Equals("powershell", StringComparison.OrdinalIgnoreCase))
                ? PowerShellProgram().Match(command) is { Success: true } first ? first.Groups[1].Value : null
                : ClaudeTranscript.Program(command);
        return null;
    }

    // PowerShell's assignments, blocks and expressions are not a shell's: only a command that starts with a plain name is
    // named, and anything else ("$x=1; ...", "& {...}", "FOO=1 secret") names nothing rather than an argument.
    [GeneratedRegex(@"\A\s*([A-Za-z][A-Za-z0-9_.-]{0,63})(?=[\s;|]|\z)")] private static partial Regex PowerShellProgram();

    private static string? JStr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
