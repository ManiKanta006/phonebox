using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;

namespace PhoneBox.Agent;

/// <summary>Read-only Microsoft source for Task board. Only a visible board asks for data.
/// Desktop Settings drives device authorization. Only the protected refresh token survives a restart.</summary>
internal sealed class MicrosoftTodo(string file, IDataProtector protector, HttpClient http, TimeProvider clock) : IDisposable
{
    private const string Authority = "https://login.microsoftonline.com/common/oauth2/v2.0/";
    private const string Lists = "https://graph.microsoft.com/v1.0/me/todo/lists";
    private const string Scope = "offline_access Tasks.Read";
    // An owner registration could supply a default here. A user's own app always takes precedence.
    private static readonly Guid? DefaultClientId = null;
    private sealed record Login(Guid Client, string Refresh);
    private sealed record Pending(Guid Client, Guid Attempt, string Code, DateTimeOffset Until, int Interval);
    internal sealed record Card(string Name, string List, DateOnly? Date, bool Star, bool Done, string? Completed);
    internal static void ConfigureProtection(IServiceCollection services) =>
        services.AddDataProtection().SetApplicationName("PhoneBox");

    private Login? SavedLogin()
    {
        try
        {
            if (!File.Exists(file)) return null;
            var login = JsonSerializer.Deserialize<Login>(protector.Unprotect(File.ReadAllBytes(file)));
            return login != null && login.Client != Guid.Empty && !string.IsNullOrEmpty(login.Refresh) ? login : null;
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException
            or IOException or UnauthorizedAccessException) { return null; }
    }

    private readonly SemaphoreSlim gate = new(1);
    // Only desktop sign-in uses gate. Never hold state across a network wait.
    private readonly object state = new();
    private CancellationTokenSource? refresh;
    private Task reading = Task.CompletedTask;
    private Pending? pending;
    private DateTimeOffset nextPoll, renew;
    private string? access;
    private sealed class Cache(bool completed)
    {
        internal bool Completed => completed;
        internal DateTimeOffset NextRead;
        internal Card[]? Cards;
    }
    private Cache open = new(false), finished = new(true);
    private DateTimeOffset Now => clock.GetUtcNow();

    public void Dispose()
    {
        lock (state) Clear();
        http.Dispose();
    }

    private void Clear()
    {
        if (refresh != null) _ = refresh.CancelAsync();
        refresh = null;
        reading = Task.CompletedTask;
        pending = null;
        access = null;
        open = new(false);
        finished = new(true);
    }

    private void Save(Login login)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid();
        try
        {
            var bytes = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(login));
            using (var stream = AppPaths.CreateNewPrivate(temp)) stream.Write(bytes);
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    private async Task<JsonNode> Identity(string endpoint, Dictionary<string, string> fields, CancellationToken ct)
    {
        using var body = new FormUrlEncodedContent(fields);
        using var response = await http.PostAsync(Authority + endpoint, body, ct);
        // A pending sign-in and an expired grant are both returned as HTTP 400.
        if (response.StatusCode != HttpStatusCode.BadRequest) response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonNode>(ct) ?? throw new InvalidDataException();
    }

    private void Accept(Guid client, JsonNode token, string? previous = null)
    {
        var refresh = (string?)token["refresh_token"] ?? previous;
        var bearer = (string?)token["access_token"];
        if (string.IsNullOrEmpty(refresh) || string.IsNullOrEmpty(bearer)) throw new InvalidDataException();
        if (refresh != previous || OperatingSystem.IsWindows()) Save(new Login(client, refresh));
        // Refreshing the existing account must not cancel another sign-in awaiting confirmation.
        access = bearer;
        renew = Now.AddSeconds(((int?)token["expires_in"] ?? 60) - 60);
    }

    // Settings receives the short user code once. The device code and both tokens stay private.
    internal async Task<IResult> Account(string action, Guid? client, Guid? attempt, CancellationToken ct)
    {
        if (action == "status")
        {
            lock (state) return Results.Json(new { connected = SavedLogin() != null });
        }
        await gate.WaitAsync(ct);
        try
        {
            if (action == "disconnect")
            {
                lock (state)
                {
                    Clear();
                    File.Delete(file);
                }
                return Results.Json(new { connected = false });
            }
            if (action == "connect" && (client ?? DefaultClientId) is Guid id && id != Guid.Empty)
            {
                var result = await Identity("devicecode", new() { ["client_id"] = id.ToString(), ["scope"] = Scope }, ct);
                var userCode = (string?)result["user_code"];
                var code = (string?)result["device_code"];
                if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(userCode)) return Results.BadRequest();
                pending = new(id, Guid.NewGuid(), code, Now.AddSeconds((int)result["expires_in"]!),
                    Math.Max(5, (int?)result["interval"] ?? 5));
                nextPoll = Now.AddSeconds(pending.Interval);
                return Results.Json(new { userCode, attempt = pending.Attempt, interval = pending.Interval });
            }
            if (action != "poll" || pending is not { } p || p.Attempt != attempt) return Results.BadRequest();
            if (p.Until <= Now) { pending = null; return Results.BadRequest(); }
            if (Now < nextPoll) return Results.Json(new { interval = p.Interval });
            nextPoll = Now.AddSeconds(p.Interval);
            var token = await Identity("token", new()
            {
                ["client_id"] = p.Client.ToString(), ["device_code"] = p.Code,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            }, ct);
            var error = (string?)token["error"];
            if (error == "slow_down")
            {
                pending = p with { Interval = p.Interval + 5 };
                nextPoll = Now.AddSeconds(pending.Interval);
                return Results.Json(new { interval = pending.Interval });
            }
            if (error == "authorization_pending") return Results.Json(new { interval = p.Interval });
            pending = null;
            if (error != null) return Results.BadRequest();
            lock (state)
            {
                Clear();
                Accept(p.Client, token);
            }
            return Results.Json(new { connected = true });
        }
        catch (Exception) { return Results.StatusCode(502); } // Never relay identity errors or credentials.
        finally { gate.Release(); }
    }

    // Older agents ignore source. Remove the Trello permission even on disabled stack cards.
    internal static void RemoveTrelloOpen(WidgetConfig widget)
    {
        if (widget.Type == "trello" && widget.Str("source") == "todo") widget.Options?.Remove("open");
        if (widget.Type != "stack" || widget.Options == null || !widget.Options.TryGetValue("widgets", out var raw)) return;
        var encoded = raw.ValueKind == JsonValueKind.String;
        try
        {
            if (JsonNode.Parse(encoded ? raw.GetString()! : raw.GetRawText()) is not JsonArray items) return;
            var changed = false;
            foreach (var item in items.OfType<JsonObject>())
                if (item["type"]?.ToString() == "trello" && item["options"] is JsonObject options &&
                    options["source"]?.ToString() == "todo")
                    changed |= options.Remove("open");
            if (changed) widget.Set("widgets", encoded ? items.ToJsonString() : (object)items);
        }
        catch (JsonException) { } // Same malformed cards ignored by StackWidgets.Children.
    }

    internal static string? View(AgentConfig config, string? key)
    {
        // Pairing authenticates a shared key, not the device name. Never use PagesFor's fallback here.
        // A sub page belongs to every phone: it opens from a key on any page and has no place in a phone's selection.
        var pages = config.Pages.Where(page => page.SubPage == true || config.Phones.All(phone =>
            phone.Pages is not { Count: > 0 } || phone.Pages.Contains(page.Id)));
        var board = PanelWidgets.FindOnPages(pages, key, TrelloMonitor.WidgetType);
        return board?.Str("source") == "todo" ? board.Str("view") ?? "all" : null;
    }

    internal async Task<IResult> Panel(Func<string?> view, CancellationToken ct)
    {
        // Serialize token renewal, but fetch completed history only for a requesting Completed board.
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (view() is not { } selected) return Results.NotFound();
            Task work;
            lock (state)
            {
                if (SavedLogin() is not { } login) return Results.Json(new { enabled = false });
                var cache = selected == "completed" ? finished : open;
                if (Now < cache.NextRead)
                {
                    if (cache.Cards == null) return Results.StatusCode(503);
                    var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
                    var shown = Filter(cache.Cards, selected, today).Take(200)
                        .Select(c => new { name = c.Name, list = c.List, date = c.Date, star = c.Star, done = c.Done });
                    return Results.Json(new { enabled = true, snapshot = new { connected = true, cards = shown } });
                }
                if (refresh == null)
                {
                    refresh = new(TimeSpan.FromMinutes(2), clock);
                    reading = Refresh(view, refresh, cache, login);
                }
                work = reading;
            }
            // A panel timeout ends just this wait. Recheck authorization and cache after any shared read.
            await work.WaitAsync(ct);
        }
    }

    private async Task Refresh(Func<string?> view, CancellationTokenSource job, Cache cache, Login login)
    {
        await Task.Yield();
        var ct = job.Token;
        bool Active() => view() is { } current && (current == "completed") == cache.Completed;
        try
        {
            if (!Active()) return;
            string? bearer;
            lock (state)
            {
                if (refresh != job) return;
                ct.ThrowIfCancellationRequested();
                bearer = Now >= renew ? null : access;
            }
            if (bearer == null)
            {
                var token = await Identity("token", new()
                {
                    ["client_id"] = login.Client.ToString(), ["grant_type"] = "refresh_token",
                    ["refresh_token"] = login.Refresh, ["scope"] = Scope
                }, ct);
                lock (state)
                {
                    if (refresh != job) return;
                    ct.ThrowIfCancellationRequested();
                    if ((string?)token["error"] == "invalid_grant")
                    {
                        File.Delete(file);
                        access = null;
                        return;
                    }
                    Accept(login.Client, token, login.Refresh);
                    bearer = access;
                }
            }
            var result = await Read(http, bearer!, ct, Active, cache.Completed);
            if (!Active()) return;
            lock (state)
            {
                if (refresh != job) return;
                ct.ThrowIfCancellationRequested();
                cache.Cards = result;
                cache.NextRead = Now.AddMinutes(5);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !Active()) { }
        catch (Exception error)
        {
            lock (state)
            {
                if (refresh == job)
                {
                    if (error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }) access = null;
                    cache.Cards = null;
                    cache.NextRead = Now.AddMinutes(1);
                }
            }
        }
        finally
        {
            lock (state)
            {
                if (refresh == job) refresh = null;
                job.Dispose();
            }
        }
    }

    internal static IEnumerable<Card> Filter(Card[] tasks, string view, DateOnly today)
    {
        if (view == "completed") return tasks.Where(t => t.Done).OrderByDescending(t => t.Completed, StringComparer.Ordinal);
        return tasks.Where(t => !t.Done && (view switch
        {
            "today" => t.Date == today,
            "important" => t.Star,
            "planned" => t.Date != null,
            _ => true
        })).OrderBy(t => t.Date ?? DateOnly.MaxValue).ThenByDescending(t => t.Star);
    }

    internal static async Task<Card[]> Read(HttpClient client, string token, CancellationToken ct, Func<bool>? active = null, bool completed = false)
    {
        async Task<List<T>> Pages<T>(string path, Func<JsonNode, T> project, string query = "", int limit = int.MaxValue)
        {
            // Some personal accounts reject $select. Retain only the fields needed for the board.
            string? next = path + "?$top=100" + query;
            var endpoint = new Uri(path);
            var items = new List<T>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // 100 pages are 10,000 rows: a longer list is read that far rather than failing the whole board
            while (next != null && items.Count < limit && seen.Count < 100)
            {
                if (!Uri.TryCreate(next, UriKind.Absolute, out var uri) ||
                    uri.GetLeftPart(UriPartial.Authority) != "https://graph.microsoft.com" ||
                    Uri.UnescapeDataString(uri.AbsolutePath) != Uri.UnescapeDataString(endpoint.AbsolutePath) ||
                    !seen.Add(next))
                    throw new InvalidDataException();
                if (active?.Invoke() == false) throw new OperationCanceledException();
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await client.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                var page = await response.Content.ReadFromJsonAsync<JsonNode>(ct);
                foreach (var row in page!["value"]!.AsArray()) items.Add(project(row!));
                next = (string?)page["@odata.nextLink"];
            }
            return items;
        }

        var lists = await Pages(Lists, r => (Id: (string)r["id"]!, Name: (string)r["displayName"]!));
        using var slots = new SemaphoreSlim(4);
        var groups = await Task.WhenAll(lists.Select(async source =>
        {
            if (string.IsNullOrEmpty(source.Id) || source.Id is "." or "..") throw new InvalidDataException();
            await slots.WaitAsync(ct);
            try
            {
                var path = Lists + "/" + Uri.EscapeDataString(source.Id) + "/tasks";
                Card Project(JsonNode r)
                {
                    var due = ((string?)r["dueDateTime"]?["dateTime"])?.Split('T')[0];
                    return new Card((string?)r["title"] ?? "", source.Name,
                        DateOnly.TryParseExact(due, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
                        (string?)r["importance"] == "high", (string?)r["status"] == "completed",
                        (string?)r["completedDateTime"]?["dateTime"]);
                }

                // No list can contribute more than 200 entries to the global newest 200.
                var query = completed
                    ? "&$filter=status eq 'completed'&$orderby=completedDateTime/dateTime desc"
                    : "&$filter=status ne 'completed'";
                List<Card> rows;
                try { rows = await Pages(path, Project, query, completed ? 200 : int.MaxValue); }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented)
                {
                    // Some accounts reject OData filters or sorting. Read all pages and filter locally.
                    rows = await Pages(path, Project);
                }
                return rows.Where(card => card.Done == completed);
            }
            finally { slots.Release(); }
        }));
        var all = groups.SelectMany(g => g);
        return completed ? all.OrderByDescending(c => c.Completed, StringComparer.Ordinal).Take(200).ToArray() : all.ToArray();
    }
}
