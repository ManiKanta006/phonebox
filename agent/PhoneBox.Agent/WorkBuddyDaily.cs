using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// What WorkBuddy did today, as four numbers. Counts only: a task's subject and a changed file's path both say
/// what someone is working on, and this line is drawn before anyone asks for it — so no name and no folder leaves
/// this computer. There is no failure figure either: a task file carries only pending | in_progress | completed,
/// so a "failed" count would be a number nothing on disk supports.
/// </summary>
/// <param name="Capped">True when one pass hit the read limit, so the counts are short until the next pass.</param>
public readonly record struct WorkBuddyToday(int TasksDone, int Files, long Additions, long Deletions, bool Capped = false);

/// <summary>
/// Adds up the two folders WorkBuddy already writes — ~/.workbuddy/tasks and ~/.workbuddy/changes-index — over one
/// local day. Kept apart from <see cref="WorkBuddyTasks"/> and <see cref="WorkBuddyChanges"/> because those answer
/// per chat and this answers for the whole machine: a day's totals need every chat's list, not one row's.
/// </summary>
public static class WorkBuddyDaily
{
    private static readonly object Gate = new();

    // WorkFeed.Build runs every other second on the live stream, and one walk here reads every
    // task file plus every changes-index record — megabytes on a real home. The answer is held
    // for this long before one walk is spent on it again; a new day recounts at once.
    private static readonly TimeSpan Rescan = TimeSpan.FromSeconds(30);
    private static readonly Dictionary<string, Reading> Cache = new(StringComparer.OrdinalIgnoreCase);

    // Parsed files are kept by their write time and length, the same stamp WorkBuddyChanges
    // keeps, so a recount after <see cref="Rescan"/> re-reads nothing that has not moved.
    private static readonly Dictionary<string, FileCached> FileCache = new(StringComparer.Ordinal);
    private static readonly Queue<(string Path, long Ticks)> Order = new();
    private const long MaxRecordBytes = 4 * 1024 * 1024;
    private const int MaxCachedFiles = 512;

    /// <summary>How many files one pass reads before it stops and marks its counts with a "+".</summary>
    public const int MaxReadsPerPass = 300;

    private sealed record Reading(DateTime Day, string Stamp, long ReadAt, WorkBuddyToday Value);
    private sealed record FileCached(DateTime Day, long Ticks, long Length, int Tasks, int Files, long Additions, long Deletions);

    /// <summary>The totals for the day <paramref name="now"/> falls on, read from this machine's own clock.
    /// Reads both the CN edition (~/.workbuddy) and the Global edition (~/.workbuddy-ai) and merges their
    /// counts, so a user running both editions sees one combined today card. <paramref name="zone"/> exists for
    /// the tests: a CI machine runs in UTC and would not catch a zone bug.</summary>
    public static WorkBuddyToday Read(string? homeDir = null, DateTime? now = null, TimeZoneInfo? zone = null)
    {
        var home = homeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length == 0) return default;
        var at = now ?? DateTime.Now;
        var day = at.Date;
        // Both editions: CN (~/.workbuddy) and Global (~/.workbuddy-ai). A user running both sees one
        // combined card; a single-edition user reads only their own folder (the missing one returns zero).
        var editions = new[] {
            (Tasks: Path.Combine(home, ".workbuddy", "tasks"), Changes: Path.Combine(home, ".workbuddy", "changes-index")),
            (Tasks: Path.Combine(home, ".workbuddy-ai", "tasks"), Changes: Path.Combine(home, ".workbuddy-ai", "changes-index")),
        };
        // the changes-index folder holds its records one level deep, so one GetFiles names them:
        // a new record lands there and the walk is spent at once, while the Rescan cap above keeps
        // a frame from paying for it more than twice a minute. The tasks folders are deeper
        // (one folder per chat), so listing them every frame would cost one walk per chat —
        // a new task waits out the Rescan instead.
        var stamp = string.Join("|", editions.Select(e => FolderStamp(e.Changes)));
        lock (Gate)
        {
            if (Cache.TryGetValue(home, out var hit) && hit.Day == day && hit.Stamp == stamp
                && at.Ticks - hit.ReadAt < Rescan.Ticks)
                return hit.Value;
            var value = Count(editions, day, zone ?? TimeZoneInfo.Local);
            Cache[home] = new Reading(day, stamp, at.Ticks, value);
            return value;
        }
    }

    private static WorkBuddyToday Count((string Tasks, string Changes)[] editions, DateTime day, TimeZoneInfo zone)
    {
        var start = Midnight(day, zone);
        var end = Midnight(day.AddDays(1), zone);
        // the UTC instant of local midnight: the skips below compare it with files' UTC write times
        var midnightUtc = TimeZoneInfo.ConvertTimeToUtc(day, zone);
        var totalTasks = 0;
        var totalFiles = 0;
        long totalAdditions = 0;
        long totalDeletions = 0;
        var reads = 0;
        var capped = false;
        foreach (var (tasks, changes) in editions)
        {
            totalTasks += TasksDoneBetween(tasks, start, end, day, midnightUtc, ref reads, ref capped);
            var (files, additions, deletions) = ChangesBetween(changes, start, end, day, midnightUtc, ref reads, ref capped);
            totalFiles += files;
            totalAdditions += additions;
            totalDeletions += deletions;
        }
        return new WorkBuddyToday(totalTasks, totalFiles, totalAdditions, totalDeletions, capped);
    }

    /// <summary>
    /// Midnight in <paramref name="zone"/>, as epoch milliseconds. "Today" is the day the person holding the
    /// phone is in: a turn run at 00:30 belongs to the day the card puts it under. The offset is asked of the
    /// zone rather than assumed, so the two midnights of a DST change are the real ones and not 24 fixed hours.
    /// </summary>
    private static long Midnight(DateTime local, TimeZoneInfo zone) =>
        new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUnixTimeMilliseconds();

    private static int TasksDoneBetween(string root, long start, long end, DateTime day, DateTime midnightUtc,
        ref int reads, ref bool capped)
    {
        string[] chats;
        // no tasks folder at all means WorkBuddy never ran here: a definite zero, not a failure to report upwards
        try { chats = Directory.GetDirectories(root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { return 0; }
        var done = 0;
        foreach (var chat in chats)
        {
            string[] files;
            // a chat folder removed between the listing and this read is that same "no list"; it must not cost the
            // other fifty chats their tasks
            try { files = Directory.GetFiles(chat, "*.json"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { continue; }
            foreach (var file in files)
            {
                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                    // a task file last written before midnight cannot hold today's completion: one stat
                    // skips it. The comparison is against the UTC instant of that midnight — the file's
                    // write time is UTC, and against the wall-clock date a file written at 05:00 in
                    // UTC+8 (21:00 of the day before, UTC) would be wrongly skipped.
                    if (info.LastWriteTimeUtc < midnightUtc) continue;
                    if (info.Length > MaxRecordBytes) continue;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                var ticks = info.LastWriteTimeUtc.Ticks;
                var length = info.Length;
                // the length rides along with the time: a filesystem with coarse timestamps can land two
                // writes in the same tick, and an edited record of the same length is rare but a rewritten one is not
                if (FileCache.TryGetValue(file, out var hit) && hit.Day == day && hit.Ticks == ticks && hit.Length == length)
                {
                    done += hit.Tasks;
                    continue;
                }
                // one pass reads a bounded number of files, so a frame never walks a huge home: the counts
                // so far stand and the card marks them with a "+" until the next pass finishes the walk
                if (reads >= MaxReadsPerPass) { capped = true; continue; }
                reads++;
                var tasks = CountTaskFile(file, start, end);
                if (!FileCache.ContainsKey(file)) Evict();
                FileCache[file] = new FileCached(day, ticks, length, tasks, 0, 0, 0);
                Order.Enqueue((file, ticks));
                if (Order.Count > MaxCachedFiles * 4) Prune();
                done += tasks;
            }
        }
        return done;
    }

    private static int CountTaskFile(string file, long start, long end)
    {
        // one task caught mid-write must not zero the whole day
        JsonDocument doc;
        try { doc = JsonDocument.Parse(SharedFile.ReadAllBytes(file)); }
        catch { return 0; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return 0;
            // "completed" alone is not enough: a task finished last week still says completed, and only the
            // last write tells today's apart from it
            if (Str(doc.RootElement, "status") != "completed") return 0;
            var at = Num(doc.RootElement, "updatedAt");
            return at >= start && at < end ? 1 : 0;
        }
    }

    private static (int Files, long Additions, long Deletions) ChangesBetween(string root, long start, long end,
        DateTime day, DateTime midnightUtc, ref int reads, ref bool capped)
    {
        string[] records;
        try { records = Directory.GetFiles(root, "*.json"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { return (0, 0, 0); }
        var files = 0;
        long additions = 0;
        long deletions = 0;
        foreach (var record in records)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(record);
                // a record last written before midnight cannot hold today's changes: one stat skips it
                if (info.LastWriteTimeUtc < midnightUtc) continue;
                if (info.Length > MaxRecordBytes) continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            var ticks = info.LastWriteTimeUtc.Ticks;
            var length = info.Length;
            if (FileCache.TryGetValue(record, out var hit) && hit.Day == day && hit.Ticks == ticks && hit.Length == length)
            {
                files += hit.Files;
                additions += hit.Additions;
                deletions += hit.Deletions;
                continue;
            }
            if (reads >= MaxReadsPerPass) { capped = true; continue; }
            reads++;
            var (f, a, d) = CountChangeFile(record, start, end);
            if (!FileCache.ContainsKey(record)) Evict();
            FileCache[record] = new FileCached(day, ticks, length, 0, f, a, d);
            Order.Enqueue((record, ticks));
            if (Order.Count > MaxCachedFiles * 4) Prune();
            files += f;
            additions += a;
            deletions += d;
        }
        return (files, additions, deletions);
    }

    private static (int Files, long Additions, long Deletions) CountChangeFile(string record, long start, long end)
    {
        // one record being rewritten must not cost the rest of the day its totals
        JsonDocument doc;
        try { doc = JsonDocument.Parse(SharedFile.ReadAllBytes(record)); }
        catch { return (0, 0, 0); }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (0, 0, 0);
            if (!doc.RootElement.TryGetProperty("changes", out var entries) || entries.ValueKind != JsonValueKind.Array) return (0, 0, 0);
            var files = 0;
            long additions = 0;
            long deletions = 0;
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var at = Num(entry, "createdAt");
                if (at < start || at >= end) continue;
                var count = (int)Math.Min(int.MaxValue, Num(entry, "fileCount"));
                var add = Num(entry, "additions");
                var del = Num(entry, "deletions");
                // the totals the tool wrote win, but zero is not a total: an entry that predates the fields, or
                // one whose sums did not survive, still contributes what its own file list says (the same rule
                // WorkBuddyChanges reads a single turn by)
                if (count <= 0 || add <= 0 || del <= 0)
                {
                    var (listed, listedAdd, listedDel) = SumFiles(entry);
                    if (count <= 0) count = listed;
                    if (add <= 0) add = listedAdd;
                    if (del <= 0) del = listedDel;
                }
                files += count;
                additions += add;
                deletions += del;
            }
            return (files, additions, deletions);
        }
    }

    private static (int Count, long Additions, long Deletions) SumFiles(JsonElement entry)
    {
        if (!entry.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return (0, 0, 0);
        var count = 0;
        long additions = 0;
        long deletions = 0;
        foreach (var file in files.EnumerateArray())
        {
            if (file.ValueKind != JsonValueKind.Object) continue;
            count++;
            additions += Num(file, "additions");
            deletions += Num(file, "deletions");
        }
        return (count, additions, deletions);
    }

    /// <summary>Drops the oldest entry until there is room for one more. <see cref="Count"/> runs under
    /// <see cref="Gate"/>, so the cache needs no lock of its own.</summary>
    private static void Evict()
    {
        while (FileCache.Count >= MaxCachedFiles && Order.TryDequeue(out var old))
        {
            // an entry re-read since it was queued carries a newer stamp, and its own queue slot is still behind this
            // one: dropping it here would lose a fresh parse, so only the stale stamp is removed
            if (FileCache.TryGetValue(old.Path, out var hit) && hit.Ticks == old.Ticks) FileCache.Remove(old.Path);
        }
    }

    /// <summary>Rebuilds <see cref="Order"/> from the live entries, newest last, so it cannot grow past what the
    /// cache holds.</summary>
    private static void Prune()
    {
        var live = Order.Where(o => FileCache.TryGetValue(o.Path, out var hit) && hit.Ticks == o.Ticks).ToList();
        Order.Clear();
        foreach (var slot in live) Order.Enqueue(slot);
    }

    /// <summary>The changes-index folder's file names, as a stamp. A filesystem's directory timestamp
    /// has coarse granularity (and on Windows a nonexistent path reports 1601-01-01 instead of failing),
    /// so the list, not the folder's write time, tells a new record from an unchanged folder.</summary>
    private static string FolderStamp(string dir)
    {
        if (!Directory.Exists(dir)) return "";
        try
        {
            var files = Directory.GetFiles(dir, "*.json");
            Array.Sort(files, StringComparer.Ordinal);
            return string.Join(",", files.Select(Path.GetFileName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}
