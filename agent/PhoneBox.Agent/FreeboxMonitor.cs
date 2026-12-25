using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// The widget's answer. <c>State</c> is "off", "setup" (the box has not granted access yet), "ok" with the view's
/// <c>Data</c>, or "error" with <c>ErrorKind</c>. <c>At</c> is when it was made.
/// </summary>
public sealed record FreeboxAnswer(string State, string? ErrorKind, long At, object? Data);

/// <summary>Where Settings › Connect stands: "none", "pending" (waiting for the box's own confirmation), "granted", "denied", "timeout" or "error".</summary>
public sealed record FreeboxPairing(bool Paired, string State, string? ErrorKind);

/// <summary>
/// Reads a Freebox (Free's internet box, France) for the Internet box widget through Freebox OS's own API. It never
/// changes anything on the box: every path is written here, and all are reads. It only ever connects to a local address. Nothing is asked unless a phone asks for a view that a widget on an enabled page shows; an answer is
/// shared by every phone for a few seconds. The token, MAC addresses and serial numbers never leave this class. Failures are
/// kept as a kind.
/// </summary>
public sealed partial class FreeboxMonitor : IDisposable
{
    public const string WidgetType = "isp", Provider = "freebox";
    internal const string Host = "https://mafreebox.freebox.fr/", AppId = "io.github.ersinkoc.phonebox";
    internal static readonly string[] Views = ["overview", "connection", "devices", "ports", "wifi", "system", "history"];
    /// <summary>The API versions this reader knows: a newer box still serves the older ones.</summary>
    internal const int MinApi = 4, MaxApi = 16;
    /// <summary>How long an answer of the box is shared: figures that move, lists, and what hardly changes.</summary>
    internal const long LiveMs = 2_000, ListMs = 8_000, SlowMs = 60_000;
    /// <summary>After a failure the box is left alone: it blocks an address that keeps failing to sign in.</summary>
    internal const long RetryMs = 5_000, RefusedMs = 120_000;
    internal const int MaxOnline = 80, MaxOffline = 20, MaxPorts = 12, MaxAps = 6, MaxPoints = 240;
    private const int MaxJson = 8 * 1024 * 1024;

    private sealed class FreeboxException(string kind, bool own = false) : Exception(kind)
    {
        public string Kind { get; } = kind;
        /// <summary>Only the view that asked is concerned: the box itself answers.</summary>
        public bool Own { get; } = own;
    }
    private sealed record Saved(string AppToken);
    private sealed record Kept(long At, JsonElement? Value);
    private sealed record Failure(string Kind, long Until);
    private sealed record Pending(string AppToken, long TrackId);

    private readonly ConfigStore _config;
    private readonly ILogger<FreeboxMonitor> _log;
    private readonly HttpClient _http;
    private readonly Func<long> _now;
    private readonly TimeSpan _limit;
    private readonly SemaphoreSlim _gate = new(1, 1), _signIn = new(1, 1);
    private readonly ConcurrentDictionary<string, Kept> _kept = new();
    private volatile Failure? _failure;
    private volatile string? _token, _session;
    private volatile bool _tokenRead;
    private volatile Pending? _pending;
    // the access as a whole, held for each change and never while waiting for the box: the token in memory and on the disk,
    // the request under way, and the number of the newest Connect or Forget (an older one changes nothing any more)
    private readonly Lock _access = new();
    private int _api, _asked;
    private string? _model;

    public FreeboxMonitor(ConfigStore config, ILogger<FreeboxMonitor> log) : this(config, log, NewHandler()) { }

    internal FreeboxMonitor(ConfigStore config, ILogger<FreeboxMonitor> log, HttpMessageHandler handler, Func<long>? now = null, TimeSpan? limit = null)
    {
        _config = config;
        _log = log;
        _http = new HttpClient(handler) { BaseAddress = new Uri(Host), Timeout = Timeout.InfiniteTimeSpan }; // each read has its own deadline
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBox/" + AppPaths.Version);
        _now = now ?? (() => Environment.TickCount64); // not the time of day: setting the clock back must not keep an old answer
        _limit = limit ?? TimeSpan.FromSeconds(8);
    }

    /// <summary>
    /// The connection to the box: only to a local address, the one the computer's own network leaves by. The box's name is
    /// never looked up for it: it leads to a public address of Free's (212.27.38.253) that a Freebox answers in Free's place,
    /// and that anywhere else is on the internet. The certificate must still be one for that name (<see cref="FreeboxTrust"/>).
    /// </summary>
    internal static SocketsHttpHandler NewHandler(Func<IEnumerable<IPAddress>>? gateways = null) => new()
    {
        ConnectCallback = async (ctx, token) =>
        {
            var local = (gateways ?? Gateways)().Where(KlipperConfig.IsLocal).Distinct().ToList();
            if (local.Count == 0) throw new KlipperMonitor.NotLocalException(); // before anything is sent
            for (var i = 0; ; i++)
            {
                var socket = new Socket(local[i].AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(local[i], ctx.DnsEndPoint.Port), token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException) when (i < local.Count - 1) { socket.Dispose(); } // the next way out, of a computer on two networks
                catch { socket.Dispose(); throw; }
            }
        },
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.All,
        SslOptions = FreeboxTrust.Options(),
    };

    /// <summary>The routers of the networks this computer is on, IPv4 first; tunnels and dial-up links lead to no box at home.</summary>
    private static List<IPAddress> Gateways()
    {
        var found = new List<IPAddress>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp) continue;
            found.AddRange(ni.GetIPProperties().GatewayAddresses.Select(g => g.Address).Where(a => !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any)));
        }
        return [.. found.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)];
    }

    // ---------------------------------------------------------------- the token the box granted

    /// <summary>freebox-token.json next to the settings file (a settings file itself named so gets a sidecar), readable by this user only.</summary>
    internal string TokenPath
    {
        get
        {
            var settings = Path.GetFullPath(_config.Path);
            var path = Path.Combine(Path.GetDirectoryName(settings) ?? AppPaths.ConfigDir, "freebox-token.json");
            return string.Equals(path, settings, StringComparison.OrdinalIgnoreCase) ? settings + ".freebox-token.json" : path;
        }
    }

    private string? Token()
    {
        if (_tokenRead) return _token;
        lock (_access) // else a first read could bring back what Forget deletes meanwhile
        {
            if (_tokenRead) return _token;
            try { _token = JsonSerializer.Deserialize<Saved>(File.ReadAllText(TokenPath))?.AppToken is { Length: > 0 and <= 512 } t ? t : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { _token = null; }
            _tokenRead = true;
            return _token;
        }
    }

    /// <summary>Saves or deletes the token; only under <see cref="_access"/>. The one before stays until the new one is whole on the disk.</summary>
    private void Keep(string? token)
    {
        var temp = TokenPath + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(TokenPath)!);
        if (token is null)
        {
            File.Delete(TokenPath); // first: nothing about the other file may stop it
            Discard(temp);
        }
        else
        {
            File.Delete(temp); // an interrupted save's
            try
            {
                // owner-only on Windows too, where a settings folder of the user's choice may let others read
                using (var file = AppPaths.CreateNewPrivate(temp))
                {
                    file.Write(JsonSerializer.SerializeToUtf8Bytes(new Saved(token)));
                    file.Flush(flushToDisk: true);
                }
                File.Move(temp, TokenPath, overwrite: true);
            }
            catch { Discard(temp); throw; }
        }
        _token = token;
        _tokenRead = true;
        Forget();
    }

    /// <summary>Deletes what an interrupted save left, which holds a token too, as far as it can.</summary>
    private void Discard(string temp)
    {
        try { File.Delete(temp); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogWarning("freebox: could not delete a leftover file: {Kind}", e.GetType().Name); }
    }

    /// <summary>Drops everything read with a token, and the session opened with it.</summary>
    private void Forget() { _session = null; _failure = null; _kept.Clear(); }

    // ---------------------------------------------------------------- what the phone gets

    /// <summary>The Internet box widgets on enabled pages that show a view of this provider (the only one yet, so a widget need not name it).</summary>
    private static List<WidgetConfig> Showing(AgentConfig c, string view) =>
        c.Widgets(enabledPagesOnly: true).Where(w => w.Type == WidgetType && (w.Str("provider") ?? Provider) == Provider && ViewOf(w.Str("show")) == view).ToList();

    /// <summary>Whether a widget on an enabled page shows this view; of the history, exactly this one over this time.</summary>
    private static bool Shown(AgentConfig c, Asked asked) => Showing(c, asked.View)
        .Any(w => asked.View != "history" || (KindOfHistory(w.Str("history")), SpanOf(w.Str("period"))) == (asked.History, asked.Period));

    private sealed record Asked(string View, string History, string Period);
    private static string KindOfHistory(string? text) => text is "ports" or "temp" ? text : "net";
    private static string SpanOf(string? text) => text is "hour" or "week" ? text : "day";
    private static string ViewOf(string? text) => Views.Contains(text) ? text! : Views[0];

    /// <param name="show">The view; anything unknown is the overview.</param>
    /// <param name="history">What the history view draws: net, ports or temp.</param>
    /// <param name="period">hour, day or week.</param>
    public async Task<FreeboxAnswer> Snapshot(string? show, string? history, string? period, CancellationToken ct)
    {
        var asked = new Asked(ViewOf(show), KindOfHistory(history), SpanOf(period));
        if (Refused(asked) is { } refused) return refused;
        await _gate.WaitAsync(ct);
        try
        {
            if (Refused(asked) is { } late) return late; // turned off while it waited
            if (_failure is { } f && _now() < f.Until) return Answer("error", f.Kind);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(_limit);
            try
            {
                var data = await Read(asked, limit.Token);
                if (_failure is not null) { _failure = null; _log.LogInformation("freebox: ok"); }
                return Refused(asked) ?? new("ok", null, Wall(), data);
            }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (Exception e)
            {
                if (Refused(asked) is { } gone) return gone; // forgotten or turned off during the read
                var kind = KindOf(e, limit.Token);
                // this box lacks this one view, or its record is too slow or too long to read: the others go on
                if (kind == "missing" || e is FreeboxException { Own: true }) return Answer("error", kind);
                if (_failure?.Kind != kind) _log.LogInformation("freebox: error {Kind}", kind);
                _failure = new(kind, _now() + (kind is "auth" or "rate" or "appsDenied" ? RefusedMs : RetryMs));
                if (kind is not ("auth" or "rate" or "appsDenied")) _api = 0; // another box or a new firmware may answer next
                return Answer("error", kind);
            }
        }
        finally { _gate.Release(); }
    }

    private FreeboxAnswer? Refused(Asked asked)
    {
        var c = _config.Get();
        if (c.Isp.Freebox.Enabled && Shown(c, asked)) return Token() is null ? Answer("setup") : null;
        if (!c.Isp.Freebox.Enabled) Forget(); // nothing of the box is kept once it is off
        return Answer("off");
    }

    private static long Wall() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static FreeboxAnswer Answer(string state, string? errorKind = null) => new(state, errorKind, Wall(), null);

    private Task<object> Read(Asked asked, CancellationToken ct) => asked.View switch
    {
        "connection" => Connection(ct),
        "devices" => Devices(ct),
        "ports" => Ports(ct),
        "wifi" => Wifi(ct),
        "system" => BoxSystem(ct),
        "history" => History(asked.History, asked.Period, ct),
        _ => Overview(ct),
    };

    // ---------------------------------------------------------------- the views

    private async Task<object> Overview(CancellationToken ct)
    {
        var line = Need(await Get("connection/", LiveMs, ct));
        var system = await Get("system/", SlowMs, ct);
        var hosts = await Hosts(ct);
        return new
        {
            up = Str(line, "state") == "up",
            state = Word(Str(line, "state")),
            rateDown = Num(line, "rate_down"),
            rateUp = Num(line, "rate_up"),
            maxDown = Num(line, "bandwidth_down"), // bits a second, as the box gives it; the rates are bytes a second
            maxUp = Num(line, "bandwidth_up"),
            online = hosts.Count(h => Bool(h, "active") == true),
            uptime = Num(system, "uptime_val"),
            temp = Sensors(system).Select(s => (double?)s.Value).Max(),
            model = Model(system),
        };
    }

    private async Task<object> Connection(CancellationToken ct)
    {
        var line = Need(await Get("connection/", LiveMs, ct));
        var media = Word(Str(line, "media"));
        // only a fibre line has a module to ask about
        var fibre = media == "ftth" ? await Get("connection/ftth/", SlowMs, ct) : null;
        // an address only goes to the phone when a widget was told to show it
        var addresses = Showing(_config.Get(), "connection").Any(w => w.Bool("ip") == true);
        return new
        {
            up = Str(line, "state") == "up",
            state = Word(Str(line, "state")),
            type = Word(Str(line, "type")),
            media,
            rateDown = Num(line, "rate_down"),
            rateUp = Num(line, "rate_up"),
            maxDown = Num(line, "bandwidth_down"),
            maxUp = Num(line, "bandwidth_up"),
            bytesDown = Num(line, "bytes_down"),
            bytesUp = Num(line, "bytes_up"),
            ipv4 = addresses ? Address(Str(line, "ipv4")) : null,
            ipv6 = addresses ? Address(Str(line, "ipv6")) : null,
            fibre = fibre is null ? null : new
            {
                link = Bool(fibre, "link"),
                signal = Bool(fibre, "sfp_has_signal"),
                // hundredths of a dBm; a module without a power report has none
                rx = Bool(fibre, "sfp_has_power_report") == false ? null : Num(fibre, "sfp_pwr_rx") / 100,
                tx = Bool(fibre, "sfp_has_power_report") == false ? null : Num(fibre, "sfp_pwr_tx") / 100,
            },
        };
    }

    private sealed record Device(string Name, string? Type, bool Online, long? Seen, string? Link, double? Down, double? Up,
        double? BytesDown, double? BytesUp, double? Signal, double? LinkRate, double? Connected);

    private async Task<object> Devices(CancellationToken ct)
    {
        var hosts = await Hosts(ct);
        var stations = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in (await Aps(ct)).Select(a => a.Id))
            foreach (var s in Items(await Get($"wifi/ap/{id}/stations/", LiveMs, ct)))
                if (Str(s, "mac") is { } mac) stations[mac] = s;
        // a wired device has no rate of its own: when it is alone on its port, the port's is its rate
        var wired = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Items(await Get("switch/status/", ListMs, ct)).Where(p => Str(p, "link") == "up").Take(MaxPorts))
            if (Num(p, "id") is >= 0 and < 10_000 and var port && Items(Prop(p, "mac_list")).Select(m => Str(m, "mac")).ToList() is [{ } only]
                && await Get($"switch/port/{(int)port}/stats", LiveMs, ct) is { } stats) wired[only] = stats;
        var all = hosts.Select(h => Of(h, stations, wired)).ToList();
        var left = Showing(_config.Get(), "devices").Any(w => w.Bool("offline") == true); // else they never leave this computer
        return new
        {
            online = all.Count(d => d.Online),
            total = all.Count,
            devices = all.Where(d => d.Online).OrderByDescending(d => (d.Down ?? 0) + (d.Up ?? 0)).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Take(MaxOnline)
                .Concat(all.Where(d => left && !d.Online).OrderByDescending(d => d.Seen ?? 0).Take(MaxOffline)).ToList(),
        };
    }

    /// <summary>
    /// A device, with its figures as it sees them: what the box or a repeater sends (tx) is its download. The Wi-Fi station
    /// of the box itself says the most; a newer box also gives the figures of the access point a device is behind.
    /// </summary>
    private static Device Of(JsonElement host, Dictionary<string, JsonElement> stations, Dictionary<string, JsonElement> wired)
    {
        var mac = Str(Prop(host, "l2ident"), "id") ?? "";
        JsonElement? s = stations.TryGetValue(mac, out var station) ? station : null;
        JsonElement? port = s is null && wired.TryGetValue(mac, out var alone) ? alone : null;
        var ap = Prop(host, "access_point");
        var online = Bool(host, "active") == true;
        if (!online) { s = null; ap = null; port = null; } // the last figures of a device that left are not current
        var seen = Num(host, "last_activity") ?? Num(host, "last_time_reachable");
        return new(Text(Str(host, "primary_name"), 60) ?? Text(Str(host, "vendor_name"), 60) ?? "?", Word(Str(host, "host_type")), online,
            seen is > 0 ? (long)(seen.Value * 1000) : null,
            s is not null ? "wifi" : Str(ap, "connectivity_type") is "wifi" or "ethernet" ? Str(ap, "connectivity_type") : null,
            Num(s, "tx_rate") ?? Num(ap, "tx_rate") ?? Num(port, "tx_bytes_rate"), Num(s, "rx_rate") ?? Num(ap, "rx_rate") ?? Num(port, "rx_bytes_rate"),
            Num(s, "tx_bytes") ?? Num(ap, "tx_bytes"), Num(s, "rx_bytes") ?? Num(ap, "rx_bytes"),
            Num(s, "signal") ?? Num(Prop(ap, "wifi_information"), "signal"),
            Num(Prop(s, "last_tx"), "bitrate") is > 0 and var tenths ? tenths / 10 : null, // Mbit/s
            Num(s, "conn_duration"));
    }

    private async Task<List<JsonElement>> Hosts(CancellationToken ct)
    {
        var hosts = new List<JsonElement>();
        // the box's own list of networks: the home's, and the guests' when there is one
        foreach (var name in Items(await Get("lan/browser/interfaces/", SlowMs, ct)).Select(i => Word(Str(i, "name"))).OfType<string>().Take(4))
            hosts.AddRange(Items(await Get($"lan/browser/{name}/", ListMs, ct)));
        return hosts;
    }

    private async Task<object> Ports(CancellationToken ct)
    {
        var ports = new List<object>();
        foreach (var p in Items(Need(await Get("switch/status/", ListMs, ct))).OrderBy(p => Num(p, "id")).Take(MaxPorts))
        {
            if (Num(p, "id") is not { } number || number is < 0 or >= 10_000) continue;
            var id = (int)number;
            var up = Str(p, "link") == "up";
            var stats = up ? await Get($"switch/port/{id}/stats", LiveMs, ct) : null;
            ports.Add(new
            {
                id,
                name = Text(Str(p, "name"), 30),
                up,
                speed = up && double.TryParse(Str(p, "speed"), out var mbps) ? mbps : up ? Num(p, "speed") : null, // Mbit/s
                half = up && Str(p, "duplex") == "half",
                // from the device's side, like everywhere in the widget: the port sends what the device downloads
                down = Num(stats, "tx_bytes_rate"),
                upload = Num(stats, "rx_bytes_rate"),
                errors = Num(stats, "rx_err_packets"),
                devices = Items(Prop(p, "mac_list")).Select(m => Text(Str(m, "hostname"), 60)).OfType<string>().Distinct().Take(4).ToList(),
            });
        }
        return new { ports };
    }

    private async Task<List<(int Id, JsonElement Ap)>> Aps(CancellationToken ct) =>
        Items(await Get("wifi/ap/", ListMs, ct)).Where(a => Num(a, "id") is >= 0 and < 10_000).Select(a => ((int)Num(a, "id")!.Value, a)).Take(MaxAps).ToList();

    private async Task<object> Wifi(CancellationToken ct)
    {
        var enabled = Bool(await Get("wifi/config/", SlowMs, ct), "enabled");
        var bss = Items(await Get("wifi/bss/", ListMs, ct)).ToList();
        var aps = await Aps(ct);
        if (enabled is null && aps.Count == 0) throw new FreeboxException("missing"); // no Wi-Fi in this box
        var bands = new List<Func<bool, object>>();
        foreach (var (id, ap) in aps)
        {
            var status = Prop(ap, "status");
            var channel = Num(status, "primary_channel");
            var usage = Items(await Get($"wifi/ap/{id}/channel_usage/", SlowMs, ct))
                .Where(u => Num(u, "channel") is not null).Select(u => new { channel = Num(u, "channel"), busy = Num(u, "rx_busy_percent") }).Take(40).ToList();
            // what the box saw at its last scan: asking for a new one would cut the Wi-Fi, so this never does
            var near = Items(await Get($"wifi/ap/{id}/neighbors/", SlowMs, ct)).ToList();
            var mine = bss.Where(b => Num(b, "phy_id") == id || Str(b, "phy_id") == id.ToString()).ToList();
            bands.Add(names => new
            {
                band = Word(Str(Prop(ap, "config"), "band")) ?? Word(Str(ap, "name")),
                state = Word(Str(status, "state")),
                channel,
                width = Num(status, "channel_width") ?? (double.TryParse(Str(status, "channel_width"), out var w) ? w : null),
                busy = usage.FirstOrDefault(u => u.channel == channel)?.busy,
                usage,
                networks = mine.Select(b => Text(Str(Prop(b, "config"), "ssid") ?? Str(Prop(b, "shared_bss_params"), "ssid"), 40)).OfType<string>().Distinct().Take(4).ToList(),
                devices = mine.Sum(b => Num(Prop(b, "status"), "sta_count") ?? 0),
                neighbors = near.Count,
                near = near.Where(_ => names).OrderByDescending(n => Num(n, "signal") ?? double.MinValue).Take(6)
                    .Select(n => new { name = Text(Str(n, "ssid"), 40), channel = Num(n, "channel"), signal = Num(n, "signal") }).ToList(),
            });
        }
        // other people's names, only when a widget asks for them: decided last, so an option turned off during the read counts
        var asks = Showing(_config.Get(), "wifi").Any(w => w.Bool("near") == true);
        return new { enabled, bands = bands.Select(b => b(asks)).ToList() };
    }

    private async Task<object> BoxSystem(CancellationToken ct)
    {
        var s = Need(await Get("system/", ListMs, ct));
        return new
        {
            model = Model(s),
            firmware = Text(Str(s, "firmware_version"), 40),
            uptime = Num(s, "uptime_val"),
            temps = Sensors(s).Select(x => new { name = x.Name, value = x.Value }).ToList(),
            fans = Fans(s).Select(x => new { name = x.Name, value = x.Value }).ToList(),
        };
    }

    /// <summary>The box's temperatures: a list with names on a newer box, fixed fields on an older one.</summary>
    private static List<(string Name, double Value)> Sensors(JsonElement? s) => Named(s, "sensors",
        [("temp_cpum", "CPU M"), ("temp_cpub", "CPU B"), ("temp_sw", "Switch"), ("temp_hdd", "HDD")]);

    private static List<(string Name, double Value)> Fans(JsonElement? s) => Named(s, "fans", [("fan_rpm", "Fan")]);

    private static List<(string Name, double Value)> Named(JsonElement? s, string list, (string Field, string Name)[] older)
    {
        var named = Items(Prop(s, list)).Where(x => Num(x, "value") is not null)
            .Select(x => (Text(Str(x, "name"), 40) ?? Text(Str(x, "id"), 40) ?? "?", Num(x, "value")!.Value)).Take(8).ToList();
        return named.Count > 0 ? named : older.Where(o => Num(s, o.Field) is not null).Select(o => (o.Name, Num(s, o.Field)!.Value)).ToList();
    }

    private string? Model(JsonElement? system) => Text(Str(Prop(system, "model_info"), "pretty_name"), 60) ?? _model;

    /// <summary>The box's own record of the last hour, day or week, thinned to what a tile can show.</summary>
    private async Task<object> History(string kind, string span, CancellationToken ct)
    {
        var db = kind == "ports" ? "switch" : kind;
        var seconds = span switch { "hour" => 3600L, "week" => 7 * 86400L, _ => 86400L };
        var end = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // a GET with a query: the box takes a POST here for a change of its settings, which PhoneBox has no right to
        var answer = Need(await Get($"rrd/?db={db}&date_start={end - seconds}&date_end={end}", SlowMs, ct, key: $"rrd/{db}/{span}"));
        var rows = Items(Prop(answer, "data")).Where(r => Num(r, "time") is not null).ToList();
        var names = rows.Count == 0 ? [] : rows[^1].EnumerateObject().Select(p => p.Name).Where(n => Wanted(kind, n))
            .OrderBy(n => n[(n.IndexOf('_') + 1)..], StringComparer.Ordinal).ToList();
        // temp1 to temp3 are the older names of the same sensors: only for a box that has no others
        if (names.Exists(n => !OldSensor().IsMatch(n) && rows.Exists(r => Num(r, n) is not null))) names.RemoveAll(n => OldSensor().IsMatch(n));
        names = names.Take(12).ToList();
        var step = Math.Max(1, (int)Math.Ceiling(rows.Count / (double)MaxPoints));
        var groups = rows.Chunk(step).ToList();
        return new
        {
            history = kind,
            period = span,
            times = groups.Select(g => (long)(Num(g[^1], "time")!.Value * 1000)).ToList(),
            series = names.Select(n => (Name: n, Known: rows.Select(r => Num(r, n)).OfType<double>().ToList())).Select(x => new
            {
                name = x.Name,
                // from the box's own rows: the line's points are means, which flatten a short burst
                peak = x.Known.Count > 0 ? x.Known.Max() : (double?)null,
                last = x.Known.Count > 0 ? x.Known[^1] : (double?)null,
                values = groups.Select(g => g.Select(r => Num(r, x.Name)).OfType<double>().ToList() is { Count: > 0 } v ? Math.Round(v.Average(), 1) : (double?)null).ToList(),
            }).ToList(),
        };
    }

    private static bool Wanted(string kind, string name) => kind switch
    {
        "net" => name is "rate_down" or "rate_up",
        "ports" => PortSeries().IsMatch(name),
        // a fan's speed has another scale
        _ => name != "time" && !name.Contains("fan") && WordShape().IsMatch(name),
    };

    // ---------------------------------------------------------------- Settings › Connect

    /// <summary>Asks the box for access. The box shows the request on its own front, and only someone standing there can accept it.</summary>
    internal async Task<FreeboxPairing> Pair(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_limit);
        try
        {
            int asked;
            lock (_access) { asked = ++_asked; _pending = null; }
            _api = 0;
            var r = await Send("login/authorize/", null, new { app_id = AppId, app_name = "PhoneBox", app_version = AppPaths.Version, device_name = Environment.MachineName }, limit.Token);
            if (Str(r, "app_token") is not { Length: > 0 and <= 512 } token || Num(r, "track_id") is not { } track) throw new FreeboxException("notFreebox");
            lock (_access)
            {
                if (_asked != asked) return new(Token() is not null, "none", null); // forgotten, or asked again, meanwhile
                _pending = new(token, (long)track);
                return new(Token() is not null, "pending", null);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception e) { return new(Token() is not null, "error", KindOf(e, limit.Token)); }
    }

    /// <summary>Whether the box is connected, and where a request under way stands. A granted token is saved here.</summary>
    internal async Task<FreeboxPairing> Pairing(CancellationToken ct)
    {
        if (_pending is not { } p) return new(Token() is not null, "none", null);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_limit);
        try
        {
            var state = Str(await Send($"login/authorize/{p.TrackId}", null, null, limit.Token), "status");
            if (state == "pending") return new(Token() is not null, "pending", null);
            await _gate.WaitAsync(limit.Token); // a read under way still uses the access before
            try
            {
                lock (_access)
                {
                    if (!ReferenceEquals(_pending, p)) return new(Token() is not null, "none", null); // answered elsewhere, forgotten, or asked again
                    if (state == "granted")
                    {
                        // the request stays until its token is saved: after a full disk the next look at Settings tries again
                        try { Keep(p.AppToken); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            _log.LogWarning("freebox: could not save the access: {Kind}", e.GetType().Name);
                            return new(Token() is not null, "error", "storage");
                        }
                    }
                    _pending = null;
                    return state == "granted" ? new(true, "granted", null)
                        : new(Token() is not null, state is "denied" or "timeout" ? state : "error", state is "denied" or "timeout" ? null : "auth");
                }
            }
            finally { _gate.Release(); }
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception e)
        {
            var kind = KindOf(e, limit.Token);
            return kind is "timeout" or "network" or "refused" ? new(Token() is not null, "pending", null) : new(Token() is not null, "error", kind);
        }
    }

    /// <summary>Forgets the token on this computer. The box keeps listing the application until it is removed in Freebox OS.</summary>
    internal async Task Disconnect()
    {
        lock (_access) // at once, so a Connect pressed from now on is the newer one, and stays
        {
            _asked++;
            _pending = null;
            Keep(null);
        }
        await _gate.WaitAsync(); // even if the page is gone: a read under way may have kept something of the old access since
        try { Forget(); }
        finally { _gate.Release(); }
    }

    // ---------------------------------------------------------------- requests and answers

    /// <summary>
    /// One answer of the box, shared for <paramref name="ttl"/>. Null when this box has no such thing (no Wi-Fi card, an
    /// older firmware), so a view shows the rest; a failure that concerns every read is thrown.
    /// </summary>
    private async Task<JsonElement?> Get(string path, long ttl, CancellationToken ct, string? key = null)
    {
        key ??= path;
        if (_kept.TryGetValue(key, out var kept) && _now() - kept.At < ttl) return kept.Value;
        JsonElement? value;
        try { value = await Signed(path, ct); }
        catch (FreeboxException e) when (e.Kind == "none") { value = null; }
        _kept[key] = new(_now(), value);
        return value;
    }

    private async Task<JsonElement?> Signed(string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var session = await Session(ct);
            try { return await Send(path, session, null, ct); }
            // a session ends by itself after a while: one new one, then the refusal is real
            catch (FreeboxException e) when (e.Kind == "session")
            {
                Interlocked.CompareExchange(ref _session, null, session);
                if (attempt > 0) throw new FreeboxException("auth");
            }
        }
    }

    private async Task<string> Session(CancellationToken ct)
    {
        if (_session is { } open) return open;
        await _signIn.WaitAsync(ct);
        try
        {
            if (_session is { } now) return now;
            var token = Token() ?? throw new FreeboxException("auth");
            if (Str(await Send("login/", null, null, ct), "challenge") is not { Length: > 0 } challenge) throw new FreeboxException("notFreebox");
            // the token itself is never sent: only this proof of it, good for one challenge. HMAC-SHA1 is what the box asks for
            var password = Convert.ToHexStringLower(HMACSHA1.HashData(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(challenge)));
            var answer = await Send("login/session/", null, new { app_id = AppId, app_version = AppPaths.Version, password }, ct);
            return _session = Str(answer, "session_token") is { Length: > 0 } s ? s : throw new FreeboxException("notFreebox");
        }
        finally { _signIn.Release(); }
    }

    /// <summary>The API's major version: the box's own, within those this reader knows.</summary>
    private async Task<int> Api(CancellationToken ct)
    {
        if (_api > 0) return _api;
        using var req = new HttpRequestMessage(HttpMethod.Get, "api_version");
        var (code, doc) = await Exchange(req, ct);
        using (doc)
        {
            if (code != 200 || !int.TryParse(Str(doc.RootElement, "api_version")?.Split('.')[0], out var major)) throw new FreeboxException("notFreebox");
            if (major < MinApi) throw new FreeboxException("version");
            _model = Text(Str(doc.RootElement, "box_model_name"), 60);
            return _api = Math.Min(major, MaxApi);
        }
    }

    private async Task<JsonElement?> Send(string path, string? session, object? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, $"api/v{await Api(ct)}/{path}");
        if (session is not null) req.Headers.TryAddWithoutValidation("X-Fbx-App-Auth", session);
        if (body is not null) req.Content = JsonContent.Create(body);
        int code;
        JsonDocument doc;
        try { (code, doc) = await Exchange(req, ct); }
        // the box's record can be too long, or too slow for the deadline; a connection that fails ends sooner (ConnectTimeout) and concerns every view
        catch (Exception e) when (path.StartsWith("rrd/", StringComparison.Ordinal) && (e is FreeboxException || ct.IsCancellationRequested))
        {
            throw new FreeboxException(e is FreeboxException f ? f.Kind : "timeout", own: true);
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (Bool(root, "success") == true) return Prop(root, "result")?.Clone();
            throw new FreeboxException(Str(root, "error_code") switch
            {
                "auth_required" => "session",
                "invalid_token" or "pending_token" or "denied_from_external_ip" => "auth",
                "ratelimited" => "rate",
                "new_apps_denied" or "apps_denied" => "appsDenied",
                null when Bool(root, "success") is null => "notFreebox",
                _ when code >= 500 => "server",
                _ => "none",
            });
        }
    }

    private async Task<(int Code, JsonDocument Doc)> Exchange(HttpRequestMessage req, CancellationToken ct)
    {
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (res.Content.Headers.ContentLength > MaxJson) throw new FreeboxException("other");
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var body = new MemoryStream();
        var chunk = new byte[16384];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (body.Length + n > MaxJson) throw new FreeboxException("other");
            body.Write(chunk, 0, n);
        }
        return ((int)res.StatusCode, JsonDocument.Parse(body.ToArray()));
    }

    private static string KindOf(Exception e, CancellationToken limit)
    {
        if (e is FreeboxException f) return f.Kind;
        for (Exception? x = e; x is not null; x = x.InnerException) if (x is KlipperMonitor.NotLocalException) return "notLocal";
        if (limit.IsCancellationRequested) return "timeout";
        if (e is JsonException) return "notFreebox";
        return WebsiteMonitor.ErrorKind(e) is "dns" or "refused" ? "network" : WebsiteMonitor.ErrorKind(e);
    }

    private static JsonElement? Need(JsonElement? value) => value ?? throw new FreeboxException("missing");

    // an answer of another shape has no such value, rather than an exception
    private static JsonElement? Prop(JsonElement? o, string name) => o is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) ? v : null;
    private static string? Str(JsonElement? o, string name) => Prop(o, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static double? Num(JsonElement? o, string name) => Prop(o, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;
    private static bool? Bool(JsonElement? o, string name) => Prop(o, name) is { ValueKind: JsonValueKind.True or JsonValueKind.False } v ? v.GetBoolean() : null;
    private static IEnumerable<JsonElement> Items(JsonElement? a) => a is { ValueKind: JsonValueKind.Array } x ? x.EnumerateArray() : [];
    private static string? Text(string? text, int max) => JellyfinMonitor.Clean(text, max);
    /// <summary>A code word of the API, such as "ftth" or "2d4g"; also what makes a name safe in a path.</summary>
    private static string? Word(string? text) => text is not null && WordShape().IsMatch(text) ? text : null;
    private static string? Address(string? text) => IPAddress.TryParse(text, out var ip) ? ip.ToString() : null;

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,32}\z")] private static partial Regex WordShape();
    [GeneratedRegex(@"\A[rt]x_[0-9]{1,2}\z")] private static partial Regex PortSeries();
    [GeneratedRegex(@"\Atemp[0-9]\z")] private static partial Regex OldSensor();

    public void Dispose() { _http.Dispose(); _gate.Dispose(); _signIn.Dispose(); }
}
