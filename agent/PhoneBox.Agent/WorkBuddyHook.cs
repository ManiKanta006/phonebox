namespace PhoneBox.Agent;

/// <summary>
/// WorkBuddy answers the same PermissionRequest hook Claude Code does — each edition's
/// settings file has the same shape, so the install/remove logic is the Claude one
/// pointed at the WorkBuddy paths. The endpoint is its own one: WorkBuddy's prompts must follow
/// WorkBuddy's switches (phoneApprovals, onlyWhenAway, timeoutSec), never Claude's.
/// Both editions are covered (the 中国版's <c>~/.workbuddy/settings.json</c>, the 国际版's
/// <c>~/.workbuddy-ai/settings.json</c>), so a machine with both installed prompts from either one.
/// </summary>
public static class WorkBuddyHook
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Each edition's settings file, 中国版 first: both are installed to, read and
    /// removed from, and the order keeps a single-edition (CN) machine reading exactly
    /// what it read before. The folders come from the editions' own registry, so
    /// the two never drift apart.</summary>
    public static readonly string[] SettingsPaths =
    [
        Path.Combine(Home, WorkBuddyEdition.Cn.Folder, "settings.json"),
        Path.Combine(Home, WorkBuddyEdition.Global.Folder, "settings.json"),
    ];

    /// <summary>The 中国版's file: the status endpoint's answer names it, as it did before
    /// the 国际版 was covered too.</summary>
    public static readonly string SettingsPath = SettingsPaths[0];

    public const string Endpoint = "/api/hooks/workbuddy/permission";
    /// <summary>WorkBuddy's Elicitation hook: its endpoint exists and reads its switch, but
    /// no hook is written into the settings file — the shape of an Elicitation entry there is
    /// unknown, so it is set up by hand (see docs/WORKBUDDY.md).</summary>
    public const string ElicitationEndpoint = "/api/hooks/workbuddy/elicitation";

    internal static bool Allowed(AgentConfig cfg) =>
        cfg.WorkBuddy.PhoneApprovals &&
        cfg.Widgets(enabledPagesOnly: true).Any(w => w.Type == "sessions" && w.Bool("workBuddyApprovals") == true);

    public static bool Installed() => Installed(SettingsPaths);

    internal static bool Installed(IEnumerable<string> paths) => paths.Any(p => ClaudeHook.Installed(p, Endpoint));

    private static readonly Lock CacheLock = new();
    private static bool _cachedInstalled;
    private static long _cachedAt = long.MinValue;
    internal const long CacheMs = 5000;

    /// <summary>
    /// <see cref="Installed"/> read at most once every <see cref="CacheMs"/>: the "work" feed asks on every tick for
    /// every stream, and each read parses the editions' settings.json files. An Install or Remove from the settings
    /// page clears it; an edit by hand shows within a few seconds. The settings page's own status read stays uncached.
    /// </summary>
    public static bool InstalledCached() => InstalledCached(Environment.TickCount64, Installed);

    internal static bool InstalledCached(long nowMs, Func<bool> read)
    {
        lock (CacheLock)
        {
            if (_cachedAt != long.MinValue && nowMs - _cachedAt < CacheMs) return _cachedInstalled;
            _cachedInstalled = read();
            _cachedAt = nowMs;
            return _cachedInstalled;
        }
    }

    internal static void ForgetCached() { lock (CacheLock) _cachedAt = long.MinValue; }

    /// <summary>Installs or removes the hook in each edition's settings file. The 中国版's is
    /// written, and created when missing, as before; the 国际版's only while its own folder
    /// exists — an edition that is not installed gets no folder made for it. With
    /// <paramref name="only"/> (the port move) an install writes only the files that match it.
    /// Returns an error message, or null on success.</summary>
    public static string? Configure(bool install, int port, int timeoutSec, Func<string, bool>? only = null)
    {
        var error = Configure(install, port, timeoutSec, SettingsPaths, SettingsPath, only);
        ForgetCached();
        return error;
    }

    internal static string? Configure(bool install, int port, int timeoutSec, IReadOnlyList<string> paths,
        string creatable, Func<string, bool>? only = null) =>
        // every file is tried, so one broken settings.json doesn't leave the other edition
        // without the hook (the same rule Claude's ConfigureAll follows); the first error wins
        paths.Where(p => (!install || p == creatable || Directory.Exists(Path.GetDirectoryName(p))) &&
                         (!install || only is null || only(p)))
            .Select(p => ClaudeHook.Configure(install, port, timeoutSec, p, Endpoint)).ToList()
            .FirstOrDefault(e => e is not null);
}
