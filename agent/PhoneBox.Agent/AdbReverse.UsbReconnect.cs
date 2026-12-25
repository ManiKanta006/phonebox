using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Settings › Phone connection › reconnect when the computer starts (#1825): a phone that stays plugged in takes the port
/// of a computer that is still starting for a wall charger, and then only charges until the cable is plugged in again.
/// adb cannot reach it then, so the agent starts a small script on the phone (phone-usb-reconnect.sh) each time the phone
/// connects; the script outlives the connection and makes the phone detect the port again. It ends when the phone
/// restarts, or here when the setting is turned off.
/// </summary>
public sealed partial class AdbReverse
{
    private const string UsbScriptPath = "/data/local/tmp/phonebox-usb.sh";
    private const string UsbScriptPid = "/data/local/tmp/phonebox-usb.pid";
    private const string UsbScriptLog = "/data/local/tmp/phonebox-usb.log";
    /// <summary>There while the script holds Android's own wake lock, with the boot it took it in (see the script).</summary>
    private const string UsbScriptHeld = "/data/local/tmp/phonebox-usb.held";
    /// <summary>
    /// Lets go of a wake lock the script $p still held when it ended (killed outright, or slower than the wait): the app's
    /// (UsbWakeReceiver.kt, only this script asks it), and Android's own only if the script noted it took it in this boot
    /// and has ended. That one is shared by every adb shell, so one the script did not take stays. No double quotes: the
    /// tests' Windows stand-in for adb is a .cmd file.
    /// </summary>
    private const string UsbWakeRelease = "am broadcast -f 32 -a net.oxog.phonebox.deskpanel.USB_RECONNECT_WAKE -n net.oxog.phonebox.deskpanel/.UsbWakeReceiver --ez hold false >/dev/null 2>&1; "
        + $"if [ -f {UsbScriptHeld} ] && [ x$(cat {UsbScriptHeld}) = x$(cat /proc/sys/kernel/random/boot_id 2>/dev/null) ] && ! grep -q phonebox-usb.sh /proc/$p/cmdline 2>/dev/null; "
        + "then cmd power set-wakelock release PARTIAL_WAKE_LOCK >/dev/null 2>&1; fi";
    /// <summary>There while the port has the other role from the script's swap, with the boot it was swapped in (see the script).</summary>
    private const string UsbScriptSwap = "/data/local/tmp/phonebox-usb.swap";
    /// <summary>Printed by the stop command while the swap is still noted: the phone stays noted, and the next round asks again.</summary>
    internal const string UsbSwapPending = "swap-pending";
    /// <summary>
    /// A script stopped while Android still kept the other role leaves its swap noted: the phone would power the computer
    /// until the cable is pulled, and no script is left to ask the role back. So once the script $p has ended (one still
    /// ending asks itself), the role is asked back here, once per round so the command stays within adb's time; the note
    /// goes when the port has its role back, or when it is from before the phone restarted. The port is read as the
    /// script reads it: nothing from the phone's files goes into the command.
    /// </summary>
    private const string UsbSwapBack = $"if [ -f {UsbScriptSwap} ] && ! grep -q phonebox-usb.sh /proc/$p/cmdline 2>/dev/null; then "
        + $"if [ x$(cat {UsbScriptSwap}) = x$(cat /proc/sys/kernel/random/boot_id 2>/dev/null) ]; then "
        + "port=$(dumpsys usb 2>/dev/null | sed -n '/usb_ports=/,$s/^ *id=\\([A-Za-z0-9_-]*\\)$/\\1/p' | head -n 1); "
        + "if [ x$port != x ]; then dumpsys usb set-port-roles $port sink device >/dev/null 2>&1; sleep 1; fi; "
        + $"if [ x$(dumpsys usb 2>/dev/null | sed -n 's/^ *power_role=//p' | head -n 1) != xsource ]; then rm -f {UsbScriptSwap}; fi; "
        + $"else rm -f {UsbScriptSwap}; fi; fi; if [ -f {UsbScriptSwap} ]; then echo {UsbSwapPending}; fi";
    /// <summary>Stops the script (see StopUsbReconnectAsync); internal for the shell test that runs it on a simulated phone.</summary>
    internal const string UsbStopCommand = $"p=$(cat {UsbScriptPid} 2>/dev/null); if grep -q phonebox-usb.sh /proc/$p/cmdline 2>/dev/null; "
        + "then kill $p; i=0; while [ -d /proc/$p ] && [ $i -lt 5 ]; do sleep 1; i=$((i + 1)); done; fi; "
        + $"{UsbWakeRelease}; {UsbSwapBack}; rm -f {UsbScriptPath} {UsbScriptPath}.new {UsbScriptPid} {UsbScriptLog} {UsbScriptHeld}";
    /// <summary>Android 9: the first whose "dumpsys usb" names its USB-C ports the way the script reads them.</summary>
    internal const int UsbReconnectSdk = 28;

    private static readonly Lazy<(string Text, string Version)> UsbScript = new(() =>
    {
        using var reader = new StreamReader(AppPaths.Resource("phone-usb-reconnect.sh")!);
        var text = reader.ReadToEnd().ReplaceLineEndings("\n"); // the phone's shell stops at a carriage return
        return (text, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12]);
    });
    internal static string UsbScriptText => UsbScript.Value.Text;
    internal static string UsbScriptVersion => UsbScript.Value.Version;

    private readonly HashSet<string> _usbScriptAsked = []; // phones already asked since they connected (rounds only)
    /// <summary>A start that fails is tried again on the next rounds, this many times per connection, then at the next one.</summary>
    internal const int UsbScriptTries = 3;
    private readonly Dictionary<string, int> _usbScriptFailed = []; // failed starts since the phone connected
    private readonly HashSet<string> _usbSwapPending = []; // stopped, but the role is not back yet (logged once)
    // phones the script was started on, by their USB serial (the only kind it starts on: it stays the same whether or not
    // the phone is remembered for Wi-Fi ADB). The script outlives this agent, so turning the setting off must still find it.
    private readonly string _usbScriptsPath = Path.Combine(cfg.DataDir, "usb-reconnect.json");
    private HashSet<string>? _usbScripts;
    private bool _usbScriptsSaved = true;   // false: the list here has a phone usb-reconnect.json does not have yet
    private bool _usbScriptsUnreadable;     // logged once while the file cannot be read
    /// <summary>Null while usb-reconnect.json cannot be read: nothing is started or forgotten then, and it is read again next round.</summary>
    private HashSet<string>? UsbScripts => _usbScripts ??= LoadUsbScripts();

    /// <summary>Starts the script on each phone on USB that does not run this version of it yet, once per connection.</summary>
    /// <returns>False when adb did not answer in time.</returns>
    private async Task<bool> StartUsbReconnectAsync(string adb, string[] devices, HashSet<string> unreachable, CancellationToken ct)
    {
        if (!cfg.Get().Usb.Reconnect) { _usbScriptAsked.Clear(); _usbScriptFailed.Clear(); return true; }
        var answered = true;
        foreach (var d in devices.Where(d => !AgentConfig.IsNetworkSerial(d) && !_usbScriptAsked.Contains(d) && !_missingApp.Contains(d) && !unreachable.Contains(d)))
        {
            if (!_sdk.TryGetValue(d, out var sdk)) continue; // not read yet: next round
            _usbScriptAsked.Add(d);                          // a failed start below takes it out again, a few times
            if (sdk < UsbReconnectSdk)
            {
                log.LogInformation("{Device}: reconnecting when the computer starts needs Android 9 or later", d);
                continue;
            }
            try
            {
                var running = await Adb(adb, ["-s", d, "shell", $"cat /proc/$(cat {UsbScriptPid})/cmdline"], ct, anyExit: true);
                // before it starts: an agent that stops right now still knows the phone has it. Not noted on disk: not
                // started either, or turning the setting off after a restart of the agent would leave it running. One
                // already running stays noted here meanwhile, so turning the setting off still stops it.
                if (!RememberUsbScript(d)) throw new IOException("usb-reconnect.json could not be saved");
                if (running.Contains(UsbScriptVersion, StringComparison.Ordinal)) { _usbScriptFailed.Remove(d); continue; }
                await Adb(adb, ["-s", d, "shell", $"cat > {UsbScriptPath}.new && mv {UsbScriptPath}.new {UsbScriptPath} && (setsid nohup sh {UsbScriptPath} {UsbScriptVersion} >/dev/null 2>&1 </dev/null &)"],
                    ct, stdin: UsbScriptText);
                _usbScriptFailed.Remove(d);
                _stepRefused.Remove($"{d}:swap"); // a new script: turning the setting off stops it at once, whatever the old one left
                log.LogInformation("{Device}: started the script that reconnects USB when the computer starts", d);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                var failed = _usbScriptFailed[d] = _usbScriptFailed.GetValueOrDefault(d) + 1;
                if (failed < UsbScriptTries) _usbScriptAsked.Remove(d); // tried again next round
                log.LogWarning("{Device}: could not start the script that reconnects USB ({Message}){Next}", d, ex.Message,
                    failed < UsbScriptTries ? "; trying again" : "; trying again when the phone connects again");
                if (ex is TimeoutException) answered = false;
            }
        }
        return answered;
    }

    /// <summary>Stops the script on each attached phone that has it and should not: the setting is off, or the phone is no longer used.</summary>
    /// <returns>False when adb did not answer in time.</returns>
    private async Task<bool> StopUsbReconnectAsync(string adb, string[] devices, CancellationToken ct)
    {
        var on = cfg.Get().Usb.Reconnect;
        var answered = true;
        var all = _all;
        if (all.All(AgentConfig.IsNetworkSerial) || UsbScripts is not { } noted) return true; // unreadable: next round
        foreach (var d in all.Where(d => !AgentConfig.IsNetworkSerial(d) && noted.Contains(d) && !(on && devices.Contains(d))
                     && !StepRefused(d, "swap", SwapRetryMs)))
        {
            try
            {
                // The process id may have gone to another program since: only the script itself is stopped. It gives the
                // port back and lets go of its lock when it ends (a few seconds at most). The files go last, and their
                // removal is what counts: a script that was still starting, or that this could not stop, sees its own
                // file gone and ends by itself.
                // A swapped role the script could not get back is asked back before that (UsbSwapBack); while Android
                // still keeps it, the phone stays noted and is asked again after SwapRetryMs.
                if ((await Adb(adb, ["-s", d, "shell", UsbStopCommand], ct)).Contains(UsbSwapPending, StringComparison.Ordinal))
                {
                    NoteStepRefused(d, "swap");
                    if (_usbSwapPending.Add(d)) log.LogInformation("{Device}: the phone still powers the computer: asking for its USB role back", d);
                    continue;
                }
                _stepRefused.Remove($"{d}:swap");
                _usbSwapPending.Remove(d);
                noted.Remove(d);
                SaveUsbScripts();
                // turned on again meanwhile: started again at once, not at the next connection
                _usbScriptAsked.Remove(d);
                _usbScriptFailed.Remove(d);
                log.LogInformation("{Device}: stopped the script that reconnects USB", d);
            }
            catch (IOException) { } // tried again next round
            catch (TimeoutException) { answered = false; }
        }
        return answered;
    }

    /// <returns>False when usb-reconnect.json does not have the phone and could not be saved (or read); the phone stays
    /// noted here, and the file is saved again at the next try.</returns>
    private bool RememberUsbScript(string device)
    {
        if (UsbScripts is not { } noted) return false;
        if (noted.Add(device)) _usbScriptsSaved = false;
        return _usbScriptsSaved || SaveUsbScripts();
    }

    private HashSet<string>? LoadUsbScripts()
    {
        try
        {
            var noted = File.Exists(_usbScriptsPath) ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(_usbScriptsPath)) ?? [] : [];
            _usbScriptsUnreadable = false;
            return noted;
        }
        catch (JsonException ex) // damaged for good: a new list replaces it
        {
            log.LogWarning("usb-reconnect.json is damaged, starting a new one ({Message})", ex.Message);
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // not kept as an empty list: saving that would lose the phones it holds
            if (!_usbScriptsUnreadable) log.LogWarning("could not read usb-reconnect.json ({Message})", ex.Message);
            _usbScriptsUnreadable = true;
            return null;
        }
    }

    /// <summary>Written to an owner-only .tmp first and then renamed over the file, so a save that fails halfway leaves the
    /// previous list as it was.</summary>
    private bool SaveUsbScripts()
    {
        if (_usbScripts is null) return false;
        var tmp = _usbScriptsPath + ".tmp";
        try
        {
            AppPaths.WriteAllTextPrivate(tmp, JsonSerializer.Serialize(_usbScripts));
            File.Move(tmp, _usbScriptsPath, overwrite: true);
            return _usbScriptsSaved = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("could not save usb-reconnect.json ({Message})", ex.Message);
            try { File.Delete(tmp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return _usbScriptsSaved = false;
        }
    }
}
