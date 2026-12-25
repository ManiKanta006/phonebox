using PhoneBox.Agent;
using Xunit;

/// <summary>
/// The WorkBuddy hook covers both editions (中国版 ~/.workbuddy, 国际版
/// ~/.workbuddy-ai): each file is installed to, read and removed from on its own,
/// the 国际版's is written only while its own folder exists, and a machine with
/// either edition prompts from it. Fixtures live in a temp home and pass their own
/// paths — the static SettingsPaths name the real home and are only read here.
/// </summary>
public sealed class WorkBuddyHookEditionsTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("phonebox-hook-editions-").FullName;
    private readonly string _cnFile;
    private readonly string _globalFile;

    public WorkBuddyHookEditionsTests()
    {
        _cnFile = Path.Combine(_home, ".workbuddy", "settings.json");
        _globalFile = Path.Combine(_home, ".workbuddy-ai", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_cnFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(_globalFile)!);
        WorkBuddyHook.ForgetCached();
    }

    public void Dispose()
    {
        WorkBuddyHook.ForgetCached();
        try { Directory.Delete(_home, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private string[] Paths => [_cnFile, _globalFile];

    /// <summary>The static list names both editions' files, the 中国版's first —
    /// the one the status endpoint's answer keeps naming.</summary>
    [Fact]
    public void SettingsPathsCoverBothEditions()
    {
        Assert.Equal(2, WorkBuddyHook.SettingsPaths.Length);
        Assert.EndsWith(".workbuddy" + Path.DirectorySeparatorChar + "settings.json", WorkBuddyHook.SettingsPaths[0]);
        Assert.EndsWith(".workbuddy-ai" + Path.DirectorySeparatorChar + "settings.json", WorkBuddyHook.SettingsPaths[1]);
        Assert.Equal(WorkBuddyHook.SettingsPaths[0], WorkBuddyHook.SettingsPath);
        // the paths are the real home's: the list is read only (Installed, the port move), never asserted on here
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), WorkBuddyHook.SettingsPaths[0]);
    }

    [Fact]
    public void InstallsIntoBothEditionsFiles()
    {
        // one file already holds an unrelated hook or setting: kept
        File.WriteAllText(_cnFile, """{"hooks":{"SessionStart":[]},"other":"keep"}""");
        File.WriteAllText(_globalFile, """{"sandbox":true}""");

        Assert.Null(WorkBuddyHook.Configure(true, 8765, 90, Paths, _cnFile));
        Assert.True(ClaudeHook.Installed(_cnFile, WorkBuddyHook.Endpoint));
        Assert.True(ClaudeHook.Installed(_globalFile, WorkBuddyHook.Endpoint));
        Assert.Contains("SessionStart", File.ReadAllText(_cnFile));
        Assert.Contains("other", File.ReadAllText(_cnFile));
        Assert.Contains("sandbox", File.ReadAllText(_globalFile));

        Assert.Null(WorkBuddyHook.Configure(false, 8765, 90, Paths, _cnFile));
        Assert.False(ClaudeHook.Installed(_cnFile, WorkBuddyHook.Endpoint));
        Assert.False(ClaudeHook.Installed(_globalFile, WorkBuddyHook.Endpoint));
        // the user's own content survives a remove
        Assert.Contains("other", File.ReadAllText(_cnFile));
    }

    [Fact]
    public void TheGlobalFileIsCreatedOnlyWhileItsFolderExists()
    {
        Directory.Delete(Path.GetDirectoryName(_globalFile)!);

        // the 国际版's folder is gone: the install still answers null (the 中国版's
        // file was written) and does not bring the folder back
        Assert.Null(WorkBuddyHook.Configure(true, 8765, 90, Paths, _cnFile));
        Assert.True(ClaudeHook.Installed(_cnFile, WorkBuddyHook.Endpoint));
        Assert.False(Directory.Exists(Path.GetDirectoryName(_globalFile)!));

        // the edition installed later: an Install now writes its file
        Directory.CreateDirectory(Path.GetDirectoryName(_globalFile)!);
        Assert.Null(WorkBuddyHook.Configure(true, 8765, 90, Paths, _cnFile));
        Assert.True(ClaudeHook.Installed(_globalFile, WorkBuddyHook.Endpoint));
    }

    [Fact]
    public void ABrokenOtherFileDoesNotStopTheEditionThatWorks()
    {
        // the 国际版's file is not a JSON object: its install fails, the 中国版's
        // still gets the hook, and the first error comes back
        File.WriteAllText(_globalFile, "not json");

        Assert.NotNull(WorkBuddyHook.Configure(true, 8765, 90, Paths, _cnFile));
        Assert.True(ClaudeHook.Installed(_cnFile, WorkBuddyHook.Endpoint));
    }

    [Fact]
    public void InstalledSpansTheEditions()
    {
        Assert.False(WorkBuddyHook.Installed(Paths));

        // only the 国际版's file has it: still installed
        Assert.Null(ClaudeHook.Configure(true, 8765, 90, _globalFile, WorkBuddyHook.Endpoint));
        Assert.True(WorkBuddyHook.Installed(Paths));
        Assert.False(ClaudeHook.Installed(_cnFile, WorkBuddyHook.Endpoint));
    }

    [Fact]
    public void ThePortMoveOnlyWritesFilesOnTheOldPort()
    {
        File.WriteAllText(_globalFile, "{}");

        // only the 国际版's file posts to the old port: with only on, just that one is rewritten
        Assert.Null(ClaudeHook.Configure(true, 8765, 90, _globalFile, WorkBuddyHook.Endpoint));

        Assert.Null(WorkBuddyHook.Configure(true, 9999, 90, Paths, _cnFile, only: p => p == _globalFile));
        Assert.True(ClaudeHook.Installed(_globalFile, WorkBuddyHook.Endpoint));
        Assert.False(ClaudeHook.Installed(_cnFile, WorkBuddyHook.Endpoint));
        // the rewrite really moved the port
        Assert.Contains("127.0.0.1:9999", File.ReadAllText(_globalFile));
    }
}
