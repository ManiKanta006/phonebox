using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// The "today" card's numbers: how much WorkBuddy got done since this machine's midnight. Every test builds its own
/// temporary home and passes an explicit <c>now</c>, so the real ~/.workbuddy and the real clock are never involved —
/// a test that read either would pass or fail depending on when and where it ran.
/// </summary>
public sealed class WorkBuddyDailyTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("phonebox-workbuddy-daily-").FullName;

    // a fixed local afternoon, so "today" and "yesterday" are unambiguous whatever the machine's zone
    private static readonly DateTime Noon = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Unspecified);

    [Fact]
    public void TodaysFinishedTasksAreCountedAndYesterdaysAreNot()
    {
        Chat("chat", ("completed", At(Noon)), ("completed", At(Noon.AddDays(-1))));

        // both files say "completed"; only the one written today is today's work
        Assert.Equal(1, WorkBuddyDaily.Read(_home, Noon).TasksDone);
    }

    [Fact]
    public void UnfinishedTasksAreNotCounted()
    {
        Chat("chat", ("completed", At(Noon)), ("in_progress", At(Noon)), ("pending", At(Noon)));

        // the card says what got done; a step in progress is not a result to report
        Assert.Equal(1, WorkBuddyDaily.Read(_home, Noon).TasksDone);
    }

    [Fact]
    public void TodaysChangesAreSummedAcrossEveryChat()
    {
        Change("chat-a", Entry(At(Noon), 2, 40, 5));
        Change("chat-b", Entry(At(Noon), 3, 10, 0));

        var today = WorkBuddyDaily.Read(_home, Noon);
        Assert.Equal(5, today.Files);
        Assert.Equal(50, today.Additions);
        Assert.Equal(5, today.Deletions);
    }

    [Fact]
    public void YesterdaysChangesAreNotAddedToToday()
    {
        Change("chat", Entry(At(Noon.AddDays(-1)), 4, 100, 20), Entry(At(Noon), 1, 7, 1));

        var today = WorkBuddyDaily.Read(_home, Noon);
        Assert.Equal(1, today.Files);
        Assert.Equal(7, today.Additions);
        Assert.Equal(1, today.Deletions);
    }

    /// <summary>The day boundary is this machine's midnight, not the UTC one: a record at 00:30 local belongs to the
    /// day the person holding the phone would call today.</summary>
    [Fact]
    public void TheBoundaryIsLocalMidnight()
    {
        var justAfter = Midnight(Noon).AddMinutes(30);
        var justBefore = Midnight(Noon).AddMinutes(-1);
        Chat("chat", ("completed", At(justAfter)), ("completed", At(justBefore)));
        Change("chat", Entry(At(justAfter), 1, 1, 0), Entry(At(justBefore), 9, 900, 90));

        var today = WorkBuddyDaily.Read(_home, Noon);
        Assert.Equal(1, today.TasksDone);
        Assert.Equal(1, today.Files);
        Assert.Equal(1, today.Additions);
        Assert.Equal(0, today.Deletions);
    }

    /// <summary>A record one millisecond before tomorrow's midnight is still today, and one at midnight is not: the
    /// window is half-open, or a record could be counted on two days in a row.</summary>
    [Fact]
    public void TheWindowEndsAtTheNextMidnight()
    {
        var lastMoment = Midnight(Noon.AddDays(1)).AddMilliseconds(-1);
        var nextDay = Midnight(Noon.AddDays(1));
        Chat("chat", ("completed", At(lastMoment)), ("completed", At(nextDay)));
        Change("chat", Entry(At(lastMoment), 1, 5, 0), Entry(At(nextDay), 1, 5, 0));

        var today = WorkBuddyDaily.Read(_home, Noon);
        Assert.Equal(1, today.TasksDone);
        Assert.Equal(1, today.Files);
        Assert.Equal(5, today.Additions);
    }

    /// <summary>The skip of files written before midnight compares UTC write times with the UTC instant
    /// of local midnight. In a +8 zone a file written at 05:00 local carries 21:00 of the day before
    /// as its UTC time — against the wall-clock date it would be skipped, and the whole morning lost.
    /// The zone is passed in, because a CI machine runs in UTC and would not notice.</summary>
    [Fact]
    public void TheEarlyMorningSurvivesTheUtcSkip()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
        DateTimeOffset There(int day, int hour, int minute) => new(2026, 11, day, hour, minute, 0, TimeSpan.FromHours(8));
        // 05:00 there: the UTC write time is the evening of the day before
        var (earlyMorning, justBefore) = (There(29, 5, 0), There(28, 23, 59));
        foreach (var (name, at, files, additions, deletions) in new[] { ("early", earlyMorning, 1, 5, 0), ("before", justBefore, 9, 900, 90) })
        {
            var ms = at.ToUnixTimeMilliseconds();
            Chat(name, ("completed", ms));
            Change(name, Entry(ms, files, additions, deletions));
            foreach (var file in Directory.GetFiles(_home, "*.json", SearchOption.AllDirectories).Where(f => f.Contains(name, StringComparison.Ordinal)))
                File.SetLastWriteTimeUtc(file, at.UtcDateTime);
        }

        var today = WorkBuddyDaily.Read(_home, Noon, zone);
        Assert.Equal(1, today.TasksDone); // the 05:00 one; the 23:59 of yesterday is out
        Assert.Equal(1, today.Files);
        Assert.Equal(5, today.Additions);
        Assert.Equal(0, today.Deletions);
    }

    [Fact]
    public void OneBrokenRecordDoesNotZeroTheDay()
    {
        Change("good", Entry(At(Noon), 2, 30, 4));
        var dir = Directory.CreateDirectory(Path.Combine(_home, ".workbuddy", "changes-index")).FullName;
        // a record caught mid-write: the day still gets the totals that did parse
        File.WriteAllText(Path.Combine(dir, "broken.json"), "{half");
        Chat("chat", ("completed", At(Noon)));
        var chatDir = Path.Combine(_home, ".workbuddy", "tasks", "chat");
        File.WriteAllText(Path.Combine(chatDir, "9.json"), "{half");

        var today = WorkBuddyDaily.Read(_home, Noon);
        Assert.Equal(2, today.Files);
        Assert.Equal(30, today.Additions);
        Assert.Equal(4, today.Deletions);
        Assert.Equal(1, today.TasksDone);
    }

    /// <summary>A record that predates the counts, or one whose sums did not survive, is added up from its own file
    /// list — otherwise an older day of work would read as "changed 0 files, +0 −0".</summary>
    [Fact]
    public void CountsFallBackToTheListedFiles()
    {
        Change("chat", $$"""
            {"id":"a","files":[
              {"filePath":"/a/one.ts","action":"modify","additions":8,"deletions":1},
              {"filePath":"/a/two.ts","action":"create","additions":4,"deletions":2}],
             "createdAt":{{At(Noon)}}}
            """);

        var today = WorkBuddyDaily.Read(_home, Noon);
        Assert.Equal(2, today.Files);
        Assert.Equal(12, today.Additions);
        Assert.Equal(3, today.Deletions);
    }

    [Fact]
    public void AMissingFolderReadsAsNothingDone()
    {
        // WorkBuddy never ran in this home: no folders at all is a plain zero, not a failure to report
        var today = WorkBuddyDaily.Read(Path.Combine(_home, "no-such-home"), Noon);
        Assert.Equal(0, today.TasksDone);
        Assert.Equal(0, today.Files);
    }

    /// <summary>The path a change names is where someone works, and a task's subject is what they are working on.
    /// Only the numbers may leave this computer.</summary>
    [Fact]
    public void OnlyNumbersAreCarried()
    {
        Chat("chat", ("completed", At(Noon)));
        Change("chat", $$"""
            {"id":"a","files":[{"filePath":"D:\\secret-folder\\private-plan.md","action":"create","additions":3,"deletions":0}],
             "fileCount":1,"additions":3,"deletions":0,"createdAt":{{At(Noon)}}}
            """);
        var chatDir = Path.Combine(_home, ".workbuddy", "tasks", "chat");
        File.WriteAllText(Path.Combine(chatDir, "1.json"), $$"""
            {"subject":"PRIVATE-SUBJECT","description":"PRIVATE","status":"completed","updatedAt":{{At(Noon)}}}
            """);

        var today = WorkBuddyDaily.Read(_home, Noon);
        Assert.Equal((1, 3L), (today.Files, today.Additions)); // the record with the path was read
        var json = JsonSerializer.Serialize(today);
        Assert.DoesNotContain("secret-folder", json);
        Assert.DoesNotContain("private-plan", json);
        Assert.DoesNotContain("PRIVATE", json);
    }

    /// <summary>The card is only built while the share switch is on, and it is absent — not a row of zeros — when it
    /// is off: four zeroes would read as "nothing done today" rather than "not shared". The home it is pointed at
    /// does not exist, which is what proves nothing is read while the switch is off.</summary>
    [Fact]
    public void TheCardIsAbsentAndUnreadWhileTheSettingIsOff()
    {
        var cfg = new ConfigStore(ConfigFile(showToday: false));
        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance, cfg) { Sessions = [Row("busy")] };

        var work = JsonSerializer.Serialize(
            WorkFeed.Build(monitor, GitHub(), cfg.Get().WorkBuddy, homeDir: Path.Combine(_home, "no-such-home")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(work);
        // a switched-off feature has nothing to say, and the phone draws no card for a null
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("today").ValueKind);
    }

    [Fact]
    public void TheCardIsBuiltWhileTheSettingIsOn()
    {
        // anchored to the real clock because Build reads it: noon of whatever day this runs on is always inside it
        var noon = DateTime.Now.Date.AddHours(12);
        Chat("chat", ("completed", At(noon)));
        Change("chat", Entry(At(noon), 2, 30, 4));
        var cfg = new ConfigStore(ConfigFile(showToday: true));
        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance, cfg) { Sessions = [Row("busy")] };

        var today = TodayOf(WorkFeed.Build(monitor, GitHub(), cfg.Get().WorkBuddy, homeDir: _home));
        Assert.Equal(1, today.GetProperty("tasksDone").GetInt32());
        Assert.Equal(2, today.GetProperty("files").GetInt32());
        Assert.Equal(30, today.GetProperty("additions").GetInt64());
        Assert.Equal(4, today.GetProperty("deletions").GetInt64());
        Assert.Equal(1, today.GetProperty("live").GetInt32());
        Assert.False(today.GetProperty("capped").GetBoolean());
    }

    /// <summary>The live count comes from the rows this frame already carries, so a card can never claim a chat the
    /// list beneath it does not show. A chat waiting on a question is stopped, not working.</summary>
    [Fact]
    public void LiveCountsTheChatsActuallyWorking()
    {
        var cfg = new ConfigStore(ConfigFile(showToday: true));
        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance, cfg)
        {
            Sessions = [Row("busy"), Row("shell"), Row("waiting"), Row("idle")],
        };

        Assert.Equal(2, TodayOf(WorkFeed.Build(monitor, GitHub(), cfg.Get().WorkBuddy, homeDir: _home)).GetProperty("live").GetInt32());
    }

    /// <summary>The frame's rows carry every tool's sessions, and the card sits on WorkBuddy's own
    /// widget: a Claude chat working must not be counted as a WorkBuddy chat working.</summary>
    [Fact]
    public void LiveCountsWorkBuddysChatsOnly()
    {
        var cfg = new ConfigStore(ConfigFile(showToday: true));
        var claude = new AgentSession("claude:1", "claude", "claude chat", "project", "busy", null, 0, 0);
        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance, cfg)
        {
            Sessions = [claude, Row("busy")],
        };

        Assert.Equal(1, TodayOf(WorkFeed.Build(monitor, GitHub(), cfg.Get().WorkBuddy, homeDir: _home)).GetProperty("live").GetInt32());
    }

    /// <summary>A pass reads a bounded number of files; a home with more than that marks its counts
    /// with a "+" and finishes the walk on the next pass, when the already-parsed files are skipped.</summary>
    [Fact]
    public void APassPastItsReadLimitCarriesAPlus()
    {
        // one more file than one pass reads, each a today change
        for (var i = 0; i <= WorkBuddyDaily.MaxReadsPerPass; i++)
            Change("chat-" + i, Entry(At(Noon), 1, 1, 0));

        var today = WorkBuddyDaily.Read(_home, Noon);
        Assert.True(today.Capped);
        Assert.Equal(WorkBuddyDaily.MaxReadsPerPass, today.Files); // what was read so far

        // the next pass reads the rest: the parsed ones are skipped, so the walk is short
        var next = WorkBuddyDaily.Read(_home, Noon.AddMinutes(1));
        Assert.False(next.Capped);
        Assert.Equal(WorkBuddyDaily.MaxReadsPerPass + 1, next.Files);
        Assert.Equal(WorkBuddyDaily.MaxReadsPerPass + 1, next.Additions);
    }

    /// <summary>A second walk over a home this size is two megabytes of JSON, and Build runs twice a second, so the
    /// answer is held. Holding it must not mean serving a stale one: a record that lands afterwards has to appear on
    /// the next frame, which is what the folder stamp is for.</summary>
    [Fact]
    public void AHeldAnswerIsNotAStaleOne()
    {
        Change("chat", Entry(At(Noon), 1, 1, 0));
        Assert.Equal(1, WorkBuddyDaily.Read(_home, Noon).Files);

        // a second record, written as a new file: the folder moves, so the totals are read again
        Change("second", Entry(At(Noon), 3, 9, 0));
        Assert.Equal(4, WorkBuddyDaily.Read(_home, Noon).Files);

        // and once the day rolls over the same files are counted against the new window, whatever was held
        Assert.Equal(0, WorkBuddyDaily.Read(_home, Noon.AddDays(1)).Files);
    }

    [Fact]
    public void ANewDayIsRecountedWithoutWaitingForTheRescan()
    {
        Chat("chat", ("completed", At(Noon)));
        Assert.Equal(1, WorkBuddyDaily.Read(_home, Noon).TasksDone);
        // the same instant re-asked on the next day: yesterday's task must fall out even though nothing on disk moved
        Assert.Equal(0, WorkBuddyDaily.Read(_home, Noon.AddDays(1)).TasksDone);
    }

    /// <summary>One config file per test: ConfigStore watches the path, so a shared one would leak settings between
    /// tests that run in parallel.</summary>
    private string ConfigFile(bool showToday)
    {
        var path = Path.Combine(_home, "config-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, "{\"workbuddy\":{\"sessions\":true,\"showToday\":" + (showToday ? "true" : "false") + "}}");
        return path;
    }

    /// <summary>Epoch milliseconds for a local time, the way the card reads it.</summary>
    private static long At(DateTime local) =>
        new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUnixTimeMilliseconds();

    /// <summary>Midnight of the day a local time falls on, so a test can name the moments either side of it.</summary>
    private static DateTime Midnight(DateTime local) => local.Date;

    private void Chat(string sessionId, params (string Status, long At)[] tasks)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_home, ".workbuddy", "tasks", sessionId)).FullName;
        for (var i = 0; i < tasks.Length; i++)
            File.WriteAllText(Path.Combine(dir, (i + 1) + ".json"), $$"""
                {"subject":"step {{i + 1}}","status":"{{tasks[i].Status}}","id":"{{i + 1}}","updatedAt":{{tasks[i].At}}}
                """);
    }

    private void Change(string conversationId, params string[] entries)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_home, ".workbuddy", "changes-index")).FullName;
        File.WriteAllText(Path.Combine(dir, conversationId + ".json"),
            "{\"version\":2,\"changes\":[" + string.Join(",", entries) + "]}");
    }

    /// <summary>One changes-index entry. The braces are concatenated rather than interpolated so the JSON stays
    /// readable beside the raw literals the tests pass in.</summary>
    private static string Entry(long at, int fileCount, long additions, long deletions) =>
        "{\"id\":\"e" + at + "\",\"files\":[],\"fileCount\":" + fileCount
        + ",\"additions\":" + additions + ",\"deletions\":" + deletions + ",\"createdAt\":" + at + "}";

    private static AgentSession Row(string status) =>
        new("workbuddy:chat-" + status, "workbuddy", "chat", "project", status, null, 0, 0);

    private static GitHubMonitor GitHub() => new(NullLogger<GitHubMonitor>.Instance);

    /// <summary>The today block as the phone reads it, after a real serialisation: the property names the wire uses
    /// are what the card is written against.</summary>
    private static JsonElement TodayOf(object work)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(work, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return doc.RootElement.GetProperty("today").Clone();
    }

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch { }
    }
}
