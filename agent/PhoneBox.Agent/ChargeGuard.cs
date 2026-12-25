using System.Text.Json;

namespace PhoneBox.Agent;

/// <param name="Source">What the phone charges from: "usb", "ac", "wireless" or null (older app).</param>
/// <param name="Usb">The phone's own view of its USB link: "connected", "configured", "adb" (comma-separated), "none", or null.</param>
public sealed record PhoneBatteryReport(int Level, bool Plugged, double? Temp, long At, string? Source = null, string? Usb = null);

/// <summary>
/// Keeps the phone's battery between two levels (say 50 and 80 %) so a panel that is plugged in all the time does not
/// wear its battery out. Phones cannot stop charging on their own without root, so the power is switched where it comes
/// from: a Home Assistant smart plug (switch entity) or two shortcuts (for example uhubctl for a USB hub with switchable
/// ports, or a smart plug's command line). The phone reports its level every half minute (over USB or Wi-Fi).
/// </summary>
public sealed class ChargeGuard(ConfigStore config, HomeAssistant ha, PushStore push, AudioControl audio, ILogger<ChargeGuard> log) : BackgroundService
{
    /// <summary>A switch command is repeated at most this often if the phone's charging state does not follow.</summary>
    private const long RetryMs = 10 * 60_000;
    /// <summary>No report from the phone for this long while the power is off: switch it back on to be safe.</summary>
    private const long SilentMs = 10 * 60_000;

    private static PhoneBatteryReport? _report;
    private string? _last;      // "on" / "off"
    private long _lastAt;
    private string? _error;
    /// <summary>The failure the log already has. A failed switch is asked for again on every pass (30 s); the log says it once.</summary>
    private string? _loggedFailure;
    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private sealed record HaTarget(string? Entity, string? Url, string? Token);
    private HaTarget? _offHa;

    private static bool SameSupply(HaTarget? a, HaTarget b) => a is not null && a.Entity == b.Entity && a.Url == b.Url;
    private static HaTarget RecoveryTarget(HaTarget owner, HaTarget current) =>
        owner.Url == current.Url && current.Token is { } token ? owner with { Token = token } : owner;

    // The entity and the connection come from one settings snapshot, so a save in between cannot pair an old entity
    // with a new server.
    private static HaTarget Target(AgentConfig cfg) => new(cfg.Charge.Entity, cfg.HomeAssistant.Url, cfg.HomeAssistant.Token);

    /// <summary>Whether the supply a test asked for (its settings and server) is still the configured one.</summary>
    private static bool SameSupplySettings(ChargeConfig requested, string? requestedUrl, AgentConfig current) =>
        requested.Method == current.Charge.Method && requested.Entity == current.Charge.Entity
        && requested.OnShortcut == current.Charge.OnShortcut && requested.OffShortcut == current.Charge.OffShortcut
        && (requested.Method == "shortcuts" || requestedUrl == current.HomeAssistant.Url);

    /// <summary>Called by the phone (POST /api/phone/battery).</summary>
    public static void Report(int level, bool plugged, double? temp, string? source = null, string? usb = null) =>
        _report = new PhoneBatteryReport(Math.Clamp(level, 0, 100), plugged, temp, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            string.IsNullOrWhiteSpace(source) ? null : source.Trim().ToLowerInvariant(), string.IsNullOrWhiteSpace(usb) ? null : usb.Trim().ToLowerInvariant());

    /// <summary>The phone's latest report (over USB or Wi-Fi), or null.</summary>
    public static PhoneBatteryReport? LastReport => _report;

    /// <param name="androidLimit">Android limits charging itself (see <see cref="AdbReverse.AndroidLimitsChargeAsync"/>).</param>
    public object Status(bool androidLimit = false) => new
    {
        phone = _report,
        power = _last,
        switchedAt = _lastAt == 0 ? (long?)null : _lastAt,
        error = _error,
        androidLimit,
    };

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // read once, under the gate: a test from the settings meanwhile could write a note of its own
        await _switchGate.WaitAsync(ct);
        try
        {
            var (off, held) = ReadNote();
            if (held)
            {
                // there, but not readable now (held by a scan): battery care waits for it, and each check reads it again
                log.LogWarning("charge guard: the note of a power left off by the last run can't be read yet; trying again");
            }
            else if (off is not null)
            {
                // the agent stopped (or crashed) with the power off: on again first, then battery care goes on as usual
                log.LogInformation("charge guard: the power was left off by the last run; switching it back on");
                try { await RestoreRecordedAsync(off); }
                catch (Exception ex) { log.LogWarning("charge guard: {Msg}", ex.Message); }
            }
        }
        finally
        {
            // not on yet: each check asks again before anything else, whatever the battery level says (Check). Set
            // before the gate opens, so a check waiting for it already sees it.
            _recovering = File.Exists(OffPath);
            _switchGate.Release();
        }
        await Task.Delay(5000, ct);
        while (!ct.IsCancellationRequested)
        {
            try { await Check(); }
            catch (Exception ex) { log.LogWarning("charge guard: {Msg}", ex.Message); }
            await Task.Delay(30_000, ct);
        }
    }

    // What battery care switched off, kept on disk until it is on again: a restart or a crash in between must not leave
    // the phone's power cut for good. Never the Home Assistant token: the restore takes the one in the settings, and only
    // for the same server (RecoveryTarget), so a plug on a server that changed meanwhile waits for it and is logged.
    private sealed record OffRecord(string Method, string? Entity, string? Url, string? OnShortcut);
    /// <summary>How long a stop waits to switch the power back on: shutdown is not held up for longer.</summary>
    internal TimeSpan StopRestoreLimit { get; init; } = TimeSpan.FromSeconds(4);
    private string OffPath => config.Path + ".charge-off.json";
    /// <summary>The last run left the power off and the start could not switch it on yet: battery care waits for it.</summary>
    private bool _recovering;

    /// <returns>The note, or null when there is none or it can't be read now (the file is still there then).</returns>
    private OffRecord? ReadOff() => ReadNote().Note;

    /// <summary>The note, and whether one is there that can't be read now (Held): never taken for no note.</summary>
    private (OffRecord? Note, bool Held) ReadNote()
    {
        try
        {
            if (!File.Exists(OffPath)) return (null, false);
            if (JsonSerializer.Deserialize<OffRecord>(File.ReadAllText(OffPath)) is { } note && Valid(note)) return (note, false);
            throw new JsonException("no switch in it");
        }
        catch (JsonException ex)
        {
            // damaged: it can name no switch to switch on again, ever. Said, and removed, so battery care goes on.
            log.LogWarning("charge guard: the note of a power left off is damaged ({Msg}); if the phone's power is off, switch it on by hand", ex.Message);
            try { File.Delete(OffPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return (null, File.Exists(OffPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, File.Exists(OffPath)); } // held now
    }

    /// <summary>A note names a switch that can be switched on again: an entity and its server, or an "on" shortcut.</summary>
    private static bool Valid(OffRecord r) => r.Method == "shortcuts"
        ? !string.IsNullOrWhiteSpace(r.OnShortcut)
        : r.Method == "ha" && !string.IsNullOrWhiteSpace(r.Entity) && !string.IsNullOrWhiteSpace(r.Url);

    /// <returns>Whether it is on disk (or gone, for null).</returns>
    private bool WriteOff(OffRecord? record)
    {
        try
        {
            if (record is null) { File.Delete(OffPath); return true; }
            var tmp = OffPath + ".tmp";
            AppPaths.WriteAllTextPrivate(tmp, JsonSerializer.Serialize(record)); // owner-only, like the other state files: it names the server
            File.Move(tmp, OffPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("charge guard: could not note the power state: {Msg}", ex.Message);
            return false;
        }
    }

    private static bool SameSwitch(OffRecord r, ChargeConfig c, HaTarget target) => r.Method == "shortcuts"
        ? c.Method == "shortcuts" && c.OnShortcut == r.OnShortcut
        : c.Method != "shortcuts" && r.Entity == target.Entity && r.Url == target.Url;

    /// <summary>
    /// Switches on what this battery care switched off before a restart, or before a stop that could not do it: the one
    /// that was switched off, whatever the settings say now, and nothing else.
    /// </summary>
    private async Task RestoreRecordedAsync(OffRecord r)
    {
        var cfg = config.Get();
        if (r.Method == "shortcuts")
        {
            if (!cfg.Shortcuts.Any(s => s.Id == r.OnShortcut)) { GiveUp(r, "its 'on' shortcut was removed"); return; }
            _last = "off";
            await SwitchCore(new ChargeConfig { Method = "shortcuts", OnShortcut = r.OnShortcut }, "on", Target(cfg));
            return;
        }
        // the token is the one in the settings, and so only for the server it is saved for: nothing goes to another one
        var current = Target(cfg);
        if (r.Url != current.Url || string.IsNullOrEmpty(current.Token)) { GiveUp(r, "its Home Assistant server is no longer the one in the settings"); return; }
        _last = "off";
        await SwitchCore(new ChargeConfig { Method = "ha" }, "on", new HaTarget(r.Entity, r.Url, current.Token));
    }

    /// <summary>A recorded switch the agent can no longer reach: said, and left to the user, so battery care goes on.</summary>
    private void GiveUp(OffRecord r, string why)
    {
        log.LogWarning("charge guard: battery care switched off {What} and can't switch it back on: {Why}. Switch it on by hand",
            r.Method == "shortcuts" ? $"the power with shortcut '{r.OnShortcut}' as its 'on'" : r.Entity, why);
        if (ReadOff() == r) WriteOff(null); // that note only: never a newer one of another supply
        _last = null;
        _lastAt = 0;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (ReadOff() is null) return;
        // best effort, and short: what could not be switched on now is switched on at the next start
        using var limit = new CancellationTokenSource(StopRestoreLimit);
        try
        {
            await _switchGate.WaitAsync(limit.Token);
            // read again under the gate: a switch that held it may have changed the note meanwhile
            if (ReadOff() is not { } r) { _switchGate.Release(); return; }
            // on a thread of its own, so the limit holds even for a shortcut that runs a while before it returns
            var restore = Task.Run(() => RestoreRecordedAsync(r));
            try { await restore.WaitAsync(limit.Token); }
            finally
            {
                // a restore past the limit keeps the gate until it ends: nothing else switches meanwhile, and its late
                // answer cannot remove a newer note
                if (restore.IsCompleted) _switchGate.Release();
                else _ = restore.ContinueWith(_ => _switchGate.Release(), TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) { log.LogWarning("charge guard: the power is still off; it is switched on at the next start"); }
        catch (Exception ex) { log.LogWarning("charge guard: switching the power back on at stop failed: {Msg}", ex.Message); }
    }


    /// <summary>
    /// A shortcut that can't be a switch for the phone's power: it acts on this computer's session, screens or sound. With
    /// "Lock" picked as "power off", the computer locked every ten minutes for as long as the phone stayed plugged in (#2289).
    /// </summary>
    internal static bool ActsOnComputer(Shortcut s) => new[] { s.Cmd, s.Toggle ? s.OffCmd : null }.Any(cmd =>
        cmd?.Trim().ToLowerInvariant() is "builtin:lock" or "builtin:monitor-off" or "builtin:screens" or "builtin:mute");

    /// <summary>
    /// The shortcut a battery care power switch with this id would run that acts on this computer: the key itself or one
    /// it reaches through a macro step ("shortcut:&lt;id&gt;") or a cycle, or null when none does (#2289).
    /// </summary>
    internal static Shortcut? ActsOnComputer(AgentConfig cfg, string? id)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return id is null ? null : FindActingOnComputer(cfg, id, seen, 0);
    }

    private static Shortcut? FindActingOnComputer(AgentConfig cfg, string id, Dictionary<string, int> seen, int depth)
    {
        // a deeper visit can stop at the hop limit before reaching the key, so a shorter one must still be inspected
        if (depth > 4 || (seen.TryGetValue(id, out var at) && at <= depth)) return null;
        seen[id] = depth;
        var sc = cfg.Shortcuts.FirstOrDefault(s => s.Id == id);
        if (sc is null) return null;
        if (ActsOnComputer(sc)) return sc;
        // only the list the command itself runs: a macro's steps, a cycle's keys; leftovers on another command never run
        var targets = new List<string>();
        if (sc.Cmd == "builtin:macro") targets.AddRange((sc.Steps ?? []).Select(MacroTarget).OfType<string>());
        if (sc.Cmd == "builtin:cycle") targets.AddRange(sc.Cycle ?? []);
        foreach (var target in targets)
            if (FindActingOnComputer(cfg, target, seen, depth + 1) is { } found) return found;
        return null;
    }

    /// <summary>The shortcut a macro step runs, read the way Execute reads it: split at the first colon and trim the kind.</summary>
    private static string? MacroTarget(string step)
    {
        var i = step.IndexOf(':');
        if (i <= 0 || !step[..i].Trim().Equals("shortcut", StringComparison.OrdinalIgnoreCase)) return null;
        var value = step[(i + 1)..].Trim();
        return value.Length > 0 ? value : null;
    }

    /// <summary>What to do for a battery reading: "on", "off" or null (leave the power as it is).</summary>
    public static string? Decide(ChargeConfig c, PhoneBatteryReport? r, long now, string? last, long lastAt)
    {
        if (r is null || now - r.At is < 0 or > SilentMs) return last == "off" ? "on" : null; // lost the phone: never leave it unpowered
        var retry = now - lastAt > RetryMs;
        if (r.Level >= c.Max && r.Plugged && (last != "off" || retry)) return "off";
        if (r.Level <= c.Min && !r.Plugged && (last != "on" || retry)) return "on";
        return null;
    }

    private async Task Check()
    {
        await _switchGate.WaitAsync();
        try
        {
            var cfg = config.Get();
            var c = cfg.Charge;
            var target = Target(cfg);
            if (_offHa is { } owner && (!c.Enabled || c.Method == "shortcuts" || !SameSupply(owner, target)
                || (owner.Token is not null && target.Token is null)))
            {
                // Recover the supply we cut before acting on replacement settings.
                if (await SwitchCore(new ChargeConfig { Method = "ha" }, "on", RecoveryTarget(owner, target)) is null
                    && (c.Method == "shortcuts" || !SameSupply(owner, target)))
                { _last = null; _lastAt = 0; }
                return;
            }
            // What battery care switched off and is still noted: the last run's that the start could not switch on yet, or
            // one whose settings changed since (a shortcut, which _offHa does not track). It comes back on first, whatever
            // the battery says, and battery care waits for it: never another switch meanwhile.
            var (noted, held) = ReadNote(); // once: a second read could find it held after the first did not
            if (_recovering && noted is null && !held) _recovering = false; // switched on meanwhile (a test from the settings)
            if (held) return; // a note there that can't be read now: no switch at all until it can
            if (noted is not null && (_recovering || !c.Enabled || !SameSwitch(noted, c, target)))
            {
                await RestoreRecordedAsync(noted);
                if (ReadOff() is null)
                {
                    _recovering = false;
                    if (!SameSwitch(noted, c, target)) { _last = null; _lastAt = 0; }
                }
                return;
            }
            if (!c.Enabled) { if (_last == "off") await SwitchCore(c, "on", target); return; }
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // A test "on" for another supply can leave _last at "on" while this one is still tracked off; the tracked
            // supply decides, so a phone that stops reporting still gets its power back.
            var last = SameSupply(_offHa, target) ? "off" : _last;
            if (Decide(c, _report, now, last, _lastAt) is { } action) await SwitchCore(c, action, target);
        }
        finally { _switchGate.Release(); }
    }

    public async Task<string?> Switch(ChargeConfig c, string action)
    {
        var requestedUrl = config.Get().HomeAssistant.Url;
        await _switchGate.WaitAsync();
        try
        {
            // A test that waited behind another switch must not reach a supply the settings replaced meanwhile.
            var cfg = config.Get();
            if (!SameSupplySettings(c, requestedUrl, cfg)) return "the power settings changed; test the new supply again";
            c = cfg.Charge;
            var target = Target(cfg);
            if (action == "off" && _offHa is { } owner && (c.Method == "shortcuts" || !SameSupply(owner, target)))
                if (await SwitchCore(new ChargeConfig { Method = "ha" }, "on", RecoveryTarget(owner, target)) is { } error) return error;
            // the same for a noted switch of another supply (a shortcut, or one from the last run): back on before another off
            var (noted, held) = action == "off" ? ReadNote() : (null, false);
            if (held) return "the note of the power switched off before can't be read now; try again in a moment";
            if (noted is not null && !SameSwitch(noted, c, target))
            {
                await RestoreRecordedAsync(noted);
                if (ReadOff() is not null) return _error ?? "the power switched off before is not back on yet";
            }
            return await SwitchCore(c, action, target);
        }
        finally { _switchGate.Release(); }
    }

    private const string NotNoted = "could not note the power state on disk, so the power is not switched off";

    /// <summary>
    /// Kept on disk before the off is sent, and until it is on again (OffRecord): a stop or a crash at any point after,
    /// even before Home Assistant's answer, does not leave it off. Not on disk, no off.
    /// </summary>
    private bool NoteOff(OffRecord record) => WriteOff(record);

    private async Task<string?> SwitchCore(ChargeConfig c, string action, HaTarget target)
    {
        string? error;
        var submitted = false;
        // an off asked again (the phone did not follow) while the first one's note is there: that note stays whatever happens
        var notedBefore = action == "off" && ReadOff() is { } before && SameSwitch(before, c, target);
        if (c.Method == "shortcuts")
        {
            var id = action == "on" ? c.OnShortcut : c.OffShortcut;
            var cfg = config.Get();
            var shortcut = cfg.Shortcuts.FirstOrDefault(s => s.Id == id);
            var wrong = ActsOnComputer(cfg, id);
            submitted = shortcut is not null && wrong is null;
            error = string.IsNullOrWhiteSpace(id) ? $"no shortcut set for power {action}"
                : wrong is not null ? $"'{wrong.Label}' acts on this computer and can't switch the phone's power; choose another shortcut"
                : submitted && action == "off" && !NoteOff(new OffRecord("shortcuts", null, null, c.OnShortcut)) ? NotNoted
                : Shortcuts.Run(cfg, id, log, push, audio);
            if (error == NotNoted) submitted = false;
        }
        else if (string.IsNullOrWhiteSpace(target.Entity)) error = "no Home Assistant switch set";
        else if (string.IsNullOrWhiteSpace(target.Url)) error = "no Home Assistant address set";
        else if (action == "off" && !NoteOff(new OffRecord("ha", target.Entity, target.Url, null))) error = NotNoted;
        else
        {
            var recovery = action == "on" && SameSupply(_offHa, target) ? _offHa : null;
            var result = await ha.SwitchAsync(target.Entity, action == "on",
                new HomeAssistantConfig { Url = target.Url, Token = target.Token ?? recovery?.Token });
            error = result.Error;
            submitted = result.Submitted;
            // A failed response can follow a successful switch; retain that possible off target too.
            if (action == "off" && result.Submitted) _offHa = target;
            if (action == "on" && error is null && SameSupply(_offHa, target)) _offHa = null;
        }
        // a failed "on" leaves the plug off: keep the old state so the next pass asks again (never leave the phone unpowered)
        if (error is null || (action == "off" && submitted)) _last = action;
        // noted before the request (NoteOff): an off that was never sent, as far as the agent can tell, takes its note back
        if (action == "off" && !submitted && !notedBefore && error != NotNoted && ReadOff() is { } unsent && SameSwitch(unsent, c, target))
            WriteOff(null);
        else if (action == "on" && error is null && ReadOff() is { } recorded && SameSwitch(recorded, c, target))
        {
            WriteOff(null);
            _recovering = false; // on again: a later off is a new one, not the last run's
        }
        _lastAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _error = error;
        if (error is null)
        {
            _loggedFailure = null;
            log.LogInformation("charge guard: power {Action} (phone at {Level}%)", action, _report?.Level);
        }
        else if (_loggedFailure != $"{action}: {error}")
        {
            _loggedFailure = $"{action}: {error}";
            log.LogWarning("charge guard: power {Action} failed: {Error}", action, error);
        }
        return error;
    }
}
