using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed partial class QuotaMonitor
{
    /// <summary>The Grok CLI's auth file (read only). Tests point it at a file of their own.</summary>
    internal string GrokAuthPath { get; init; } = GrokQuota.DefaultAuthPath();

    /// <summary>Runs <c>grok usage --json</c>. Tests supply the reply so nothing starts the real CLI.</summary>
    internal Func<CancellationToken, Task<ToolProcess.Result>>? GrokUsageRun { get; init; }

    /// <summary>Where the Grok CLI is. Tests can hide it. Null uses <c>~/.grok/bin</c>, then PATH.</summary>
    internal Func<string?>? FindGrokCli { get; init; }

    private volatile QuotaProvider? _grok;
    private long _grokNextAt;
    private long _grokCliNextAt;
    private long _grokCliAppliedInterval;
    private long _grokCliLastAt;
    private bool _grokCliLastOk;
    private bool _grokHoldHttp;
    private bool _grokRefresh;
    /// <summary>auth.json as last read: an unchanged file is not opened again (#1559).</summary>
    private readonly SharedFileTextCache _grokAuthText = new();
    private int _grokFailures;
    private int _grokOffline;
    private string? _grokRefused;
    private string? _grokPlan;
    private string? _grokPlanPrint;
    private long _grokPlanAt;
    private long _grokRefusedAt;

    internal const long GrokHealthyMs = 180_000;

    /// <summary>The configured CLI interval, or 3 minutes when there is no settings file. HTTP billing stays on <see cref="GrokHealthyMs"/>.</summary>
    internal long GrokCliIntervalMsNow() => CliIntervalMs(config?.Get().CodexBar.CliIntervalMinutes);

    /// <summary>/api/refresh reads Grok again even when the CLI interval has not elapsed. An HTTP Retry-After still holds.</summary>
    internal void OnGrokManualRefresh() => _grokRefresh = true;
    private const long GrokTokenRecheckMs = 60_000;
    private const long GrokRefusedRetryMs = 1_800_000;
    private const long GrokOfflineRetryMs = 30_000;
    internal const int GrokOfflineRetries = 3;
    private const long GrokUnrecognizedMs = 900_000;
    private const long GrokMaxWaitMs = 3_605_000;
    internal const long GrokPlanCacheMs = 6 * 3_600_000;
    private const string GrokRefusedMessage = "Grok did not accept the sign-in; it will refresh when Grok runs";
    private const string GrokCliMissingMessage = "Grok CLI was not found";
    internal const string GrokCliOffMessage = "Turn on Read Grok Build quotas with the Grok CLI in Settings › AI quotas & CodexBar";
    internal const string GrokCliFailedMessage = "Could not read Grok usage from the Grok CLI";
    private static readonly TimeSpan GrokUsageTimeout = TimeSpan.FromSeconds(15);

    private enum GrokResult { Ok, Limited, Refused, Offline, Unrecognized, Failed }

    /// <summary>
    /// One pass of the usage loop for Grok. A live xAI bearer is sent to the CLI billing host and nowhere else.
    /// A Grok Build <c>cursor::session</c> is read with <c>grok usage --json</c> only when that switch is on.
    /// PhoneBox does not refresh either token, and neither token is written into the quota snapshot.
    /// </summary>
    internal async Task GrokTickAsync(long nowMs, CancellationToken ct)
    {
        // nowMs was read before this pass; the auth read and the request take time too.
        var started = Environment.TickCount64;
        // Only while an enabled page shows Grok quotas: otherwise the auth file is not read and nothing is sent.
        if (!IsGrokEnabled())
        {
            _grok = null;
            return;
        }
        // A clock set back would otherwise hold the next check for as long as it moved; a clock set forward
        // keeps a pending Retry-After instead of asking at once.
        if (_grokNextAt - nowMs > GrokMaxWaitMs) _grokNextAt = nowMs + GrokMaxWaitMs;
        if (_grokCliNextAt - nowMs > GrokMaxWaitMs) _grokCliNextAt = nowMs + GrokMaxWaitMs;
        var refresh = _grokRefresh;
        _grokRefresh = false;
        RescheduleGrokCli(nowMs);
        // The hold lasts only as long as the Retry-After that set it. An auth check after that deadline
        // may move _grokNextAt, and that ordinary wait must not keep the hold alive.
        if (_grokHoldHttp && nowMs >= _grokNextAt) _grokHoldHttp = false;
        // HTTP Retry-After still holds, including a refresh. Otherwise a refresh, or a due HTTP or CLI check, reads the sign-in.
        // While only the CLI interval is waiting, the sign-in is still read so a new xAI token can use HTTP billing.
        if (_grokHoldHttp) return;

        string? json = null;
        try
        {
            if (File.Exists(GrokAuthPath)) json = await _grokAuthText.ReadAllTextAsync(GrokAuthPath, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // the CLI may be rewriting the file; the next pass reads it
        }
        if (string.IsNullOrWhiteSpace(json))
        {
            if (!refresh && _grokNextAt != 0 && nowMs < _grokNextAt) return;
            _grok = null;
            _grokNextAt = nowMs + GrokHealthyMs;
            return;
        }

        var auth = GrokQuota.ReadAuth(json, nowMs);
        var unified = GrokQuota.HasUnifiedSession(json, nowMs);
        if (auth.Kind != GrokQuota.AuthKind.Ready || auth.SignIn is null)
        {
            if (unified)
            {
                if (!refresh && nowMs < _grokCliNextAt) return;
                await UseGrokCliOrAskToEnable(nowMs, ct);
                return;
            }
            if (!refresh && nowMs < _grokNextAt) return;
            _grok = KeepGrok(_grok?.Plan ?? "Grok", auth.Kind == GrokQuota.AuthKind.Expired
                ? "Token expired; it will refresh when Grok runs" : "Not signed in to Grok");
            _grokNextAt = nowMs + GrokTokenRecheckMs;
            return;
        }

        var signIn = auth.SignIn;
        var print = Fingerprint(signIn.Token);
        if (print == _grokRefused && nowMs - _grokRefusedAt is >= 0 and < GrokRefusedRetryMs)
        {
            if (unified)
            {
                if (!refresh && nowMs < _grokCliNextAt) return;
                await UseGrokCliOrAskToEnable(nowMs, ct);
                return;
            }
            if (!refresh && nowMs < _grokNextAt) return;
            _grok = KeepGrok(signIn.PlanFallback, GrokRefusedMessage);
            _grokNextAt = nowMs + GrokTokenRecheckMs;
            return;
        }

        if (!refresh && nowMs < _grokNextAt) return;
        var previous = _grok;
        var (result, retryAfter) = await FetchGrok(signIn, nowMs, ct);
        if (result == GrokResult.Refused && unified)
        {
            _grokRefused = print;
            _grokRefusedAt = nowMs;
            // A refresh still falls back at once. Otherwise the CLI waits out its own interval,
            // and the last CLI reading stays on the card until that deadline.
            if (refresh || nowMs >= _grokCliNextAt)
                await UseGrokCliOrAskToEnable(nowMs, ct);
            else if (previous is { Limits.Count: > 0, Error: null })
                _grok = previous;
            return;
        }
        // Retry-After counts from the answer, not from when the request left.
        var answeredMs = nowMs + Math.Max(0, Environment.TickCount64 - started);
        long next;
        switch (result)
        {
            case GrokResult.Ok:
                _grokFailures = _grokOffline = 0;
                next = nowMs + GrokHealthyMs;
                break;
            case GrokResult.Refused:
                _grokRefused = print;
                _grokRefusedAt = nowMs;
                next = nowMs + GrokTokenRecheckMs;
                break;
            case GrokResult.Offline when _grokOffline <= GrokOfflineRetries:
                next = nowMs + GrokOfflineRetryMs;
                break;
            case GrokResult.Unrecognized:
                next = nowMs + GrokUnrecognizedMs;
                break;
            case GrokResult.Limited:
                next = answeredMs + (long)Math.Clamp((retryAfter ?? TimeSpan.FromMinutes(5)).TotalMilliseconds, 0, 3_600_000);
                _grokHoldHttp = true;
                _grok = KeepGrok(signIn.PlanFallback, $"Grok is limiting quota checks; trying again at {DateTimeOffset.FromUnixTimeMilliseconds(next).ToLocalTime():HH:mm}");
                break;
            default:
                if (result != GrokResult.Offline) _grokOffline = 0;
                next = nowMs + GrokBackoffMs(++_grokFailures);
                break;
        }
        if (result != GrokResult.Limited) _grokHoldHttp = false;
        _grokNextAt = next;
    }

    private void RescheduleGrokCli(long nowMs)
    {
        var interval = GrokCliIntervalMsNow();
        if (_grokCliAppliedInterval != 0 && interval != _grokCliAppliedInterval)
            _grokCliNextAt = _grokCliLastOk ? _grokCliLastAt + interval : Math.Max(_grokCliNextAt, _grokCliLastAt + interval);
        _grokCliAppliedInterval = interval;
    }

    private async Task<(GrokResult Result, TimeSpan? RetryAfter)> FetchGrok(GrokQuota.SignIn signIn, long nowMs, CancellationToken ct)
    {
        try
        {
            using var req = GrokRequest(GrokQuota.BillingUrl, signIn.Token);
            using var res = await Http.SendAsync(req, ct);
            _grokOffline = 0;
            if (res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                return (GrokResult.Limited, RetryAfter(res.Headers.RetryAfter) ?? TimeSpan.FromMinutes(5));
            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                _grok = KeepGrok(signIn.PlanFallback, GrokRefusedMessage);
                return (GrokResult.Refused, null);
            }
            if (!res.IsSuccessStatusCode)
            {
                log.LogDebug("grok quota: HTTP {Status}", (int)res.StatusCode);
                _grok = KeepGrok(signIn.PlanFallback, $"Could not fetch quota (HTTP {(int)res.StatusCode})");
                return (GrokResult.Failed, null);
            }
            var body = await res.Content.ReadAsStringAsync(ct);
            var credits = GrokQuota.ParseCredits(body, nowMs);
            if (credits is null)
            {
                log.LogDebug("grok quota: unrecognized reply ({Length} bytes)", body.Length);
                _grok = KeepGrok(signIn.PlanFallback, "Grok sent a quota reply this version doesn't recognize");
                return (GrokResult.Unrecognized, null);
            }
            var plan = await GrokPlan(signIn.Token, nowMs, ct) ?? credits.Value.Tier ?? signIn.PlanFallback;
            List<QuotaLimit> limits = [];
            if (credits.Value.Percent is { } pct)
                limits.Add(new QuotaLimit(credits.Value.Label, pct, credits.Value.ResetsAt, credits.Value.WindowSec, "normal"));
            var error = limits.Count == 0 && !credits.Value.HasPrepaid ? "Grok did not report a usage percent" : null;
            _grok = new QuotaProvider("grok", "Grok", plan, limits, credits.Value.Extra, nowMs, error);
            return (GrokResult.Ok, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            log.LogDebug("grok quota: {Msg}", ex.Message);
            if (++_grokOffline > GrokOfflineRetries || _grok is not { Limits.Count: > 0 })
                _grok = KeepGrok(signIn.PlanFallback, "Could not reach Grok: " + ex.Message);
            return (GrokResult.Offline, null);
        }
        catch (Exception ex)
        {
            log.LogDebug("grok quota: {Msg}", ex.Message);
            _grok = KeepGrok(signIn.PlanFallback, "Could not fetch quota: " + ex.Message);
            return (GrokResult.Failed, null);
        }
    }

    /// <summary>
    /// The plan name from Grok's settings, kept for a few hours: it rarely changes, and this halves the requests.
    /// Asked again for another sign-in, and never once Grok is no longer shown (the setting can change mid-request).
    /// </summary>
    private async Task<string?> GrokPlan(string token, long nowMs, CancellationToken ct)
    {
        var print = Fingerprint(token);
        if (_grokPlan is { } cached && print == _grokPlanPrint && nowMs - _grokPlanAt is >= 0 and < GrokPlanCacheMs)
            return cached;
        if (!IsGrokEnabled()) return print == _grokPlanPrint ? _grokPlan : null;
        var plan = await PlanFromSettings(token, ct);
        if (plan is not null)
        {
            _grokPlan = plan;
            _grokPlanPrint = print;
            _grokPlanAt = nowMs;
        }
        return plan ?? (print == _grokPlanPrint ? _grokPlan : null);
    }

    /// <summary>The plan name is optional. Two seconds is the whole budget, so a stuck call cannot hold the usage we already have.</summary>
    private async Task<string?> PlanFromSettings(string token, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var req = GrokRequest(GrokQuota.SettingsUrl, token);
            using var res = await Http.SendAsync(req, budget.Token);
            if (!res.IsSuccessStatusCode) return null;
            var body = await res.Content.ReadAsStringAsync(budget.Token);
            return GrokQuota.ParseSettingsPlan(body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            log.LogDebug("grok plan: {Msg}", ex.Message);
            return null;
        }
    }

    private static HttpRequestMessage GrokRequest(string url, string token)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("x-xai-token-auth", "xai-grok-cli");
        req.Headers.Accept.ParseAdd("application/json");
        return req;
    }

    private static long GrokBackoffMs(int failures) =>
        (long)TimeSpan.FromMinutes(Math.Min(15, Math.Pow(2, Math.Clamp(failures, 1, 10) - 1))).TotalMilliseconds;

    private QuotaProvider KeepGrok(string plan, string error) =>
        _grok is { Limits.Count: > 0 } prev ? prev with { Plan = plan, Error = error }
            : new QuotaProvider("grok", "Grok", plan, [], null, null, error);

    /// <summary>
    /// Grok Build keeps the live sign-in in <c>cursor::session</c>. That token is not a billing bearer, so the
    /// plan window comes from the CLI, and only when the Grok CLI switch is on. The token is not passed to the
    /// process, logged, or put on the card.
    /// </summary>
    private async Task UseGrokCliOrAskToEnable(long nowMs, CancellationToken ct)
    {
        if (!IsGrokCliEnabled())
        {
            _grok = KeepGrok(_grok?.Plan ?? "Grok", GrokCliOffMessage);
            _grokCliNextAt = nowMs + GrokTokenRecheckMs;
            return;
        }
        await FinishGrokCli(nowMs, ct);
    }

    private async Task FinishGrokCli(long nowMs, CancellationToken ct)
    {
        var result = await FetchGrokCli(nowMs, ct);
        _grokCliLastAt = nowMs;
        _grokCliLastOk = result == GrokResult.Ok;
        _grokCliNextAt = result switch
        {
            GrokResult.Ok => nowMs + GrokCliIntervalMsNow(),
            GrokResult.Unrecognized => nowMs + Math.Max(GrokUnrecognizedMs, GrokCliIntervalMsNow()),
            _ => nowMs + Math.Max(GrokBackoffMs(++_grokFailures), GrokCliIntervalMsNow()),
        };
        if (result == GrokResult.Ok) _grokFailures = 0;
    }

    private async Task<GrokResult> FetchGrokCli(long nowMs, CancellationToken ct)
    {
        // The billing request can take long enough for the page or the switch to change. Recheck before starting grok.
        if (!IsGrokEnabled() || !IsGrokCliEnabled())
        {
            if (IsGrokEnabled() && !IsGrokCliEnabled())
                _grok = KeepGrok(_grok?.Plan ?? "Grok", GrokCliOffMessage);
            else
                _grok = null;
            return GrokResult.Failed;
        }
        try
        {
            ToolProcess.Result run;
            if (GrokUsageRun is { } injected)
                run = await injected(ct);
            else
            {
                var path = FindGrokCli?.Invoke() ?? DefaultGrokCli();
                if (path is null)
                {
                    _grok = KeepGrok(_grok?.Plan ?? "Grok", GrokCliMissingMessage);
                    return GrokResult.Failed;
                }
                var start = new ProcessStartInfo(path);
                start.ArgumentList.Add("usage");
                start.ArgumentList.Add("--json");
                run = await ToolProcess.RunAsync(start, GrokUsageTimeout, ct, stdin: "");
            }

            if (LooksUnsigned(run.Output) || LooksUnsigned(run.Error))
            {
                _grok = KeepGrok(_grok?.Plan ?? "Grok", "Not signed in to Grok");
                return GrokResult.Failed;
            }

            var reading = GrokQuota.ParseUsage(run.Output);
            if (reading is null)
            {
                log.LogDebug("grok quota: CLI usage reply was not recognized ({Exit}, {Length} bytes)", run.ExitCode, run.Output.Length);
                _grok = KeepGrok(_grok?.Plan ?? "Grok", run.ExitCode != 0
                    ? GrokCliFailedMessage
                    : "Grok sent a quota reply this version doesn't recognize");
                return run.ExitCode != 0 ? GrokResult.Failed : GrokResult.Unrecognized;
            }

            List<QuotaLimit> limits = [];
            if (reading.Value.Percent is { } pct)
                limits.Add(new QuotaLimit(reading.Value.Label, pct, reading.Value.ResetsAt, reading.Value.WindowSec, "normal"));
            var error = limits.Count == 0 ? "Grok did not report a usage percent" : null;
            _grok = new QuotaProvider("grok", "Grok", reading.Value.Tier ?? _grok?.Plan ?? "Grok", limits, reading.Value.Extra, nowMs, error);
            return GrokResult.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogDebug("grok quota: CLI usage failed ({Msg})", ex.Message);
            _grok = KeepGrok(_grok?.Plan ?? "Grok", GrokCliFailedMessage);
            return GrokResult.Failed;
        }
    }

    private static bool LooksUnsigned(string? text) =>
        !string.IsNullOrEmpty(text) && text.Contains("not signed in", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The Grok installer's own folder first: another program named grok on PATH must not be started.
    /// PATH is only the fallback when that folder has no grok file. A file that cannot start stays unused,
    /// and PATH is not searched in its place.
    /// </summary>
    private static string? DefaultGrokCli()
    {
        var root = Environment.GetEnvironmentVariable("GROK_HOME");
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok");
        var candidate = Path.Combine(root, "bin", OperatingSystem.IsWindows() ? "grok.exe" : "grok");
        if (File.Exists(candidate)) return ToolProcess.CanStart(candidate) ? candidate : null;
        return ToolProcess.Find("grok");
    }
}
