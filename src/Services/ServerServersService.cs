using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace Resurgence.Services;

/// <summary>The launch map of the community server: the reserves, their starts and the tutorials are its catalogue (<see cref="ServerCatalogApi.Reserves"/>), the loadouts are the player's
/// (<see cref="ServerAccountApi.Loadouts"/>), and a start asks the server to open the hunt (<see cref="ServerLaunchApi.Launch"/>) and hands the launch URL it answers to
/// <see cref="ILauncherBridge.StartGame"/>. The open multiplayer games are the server's list (<see cref="ServerCatalogApi.Games"/>); hosting and joining one are starts with <c>mp=host</c> and <c>mp=join</c>, and a
/// refused join fails with the message of its reason; the shooting range is a start with <c>range</c>, refused the same way. A server that does not answer is an empty map and no games, never the mock's.</summary>
/// <param name="http">Base address is the server, <c>UseCookies</c> off.</param>
/// <param name="cookie">The catalogue is the same for everyone and is asked without the session cookie; the loadouts and a start carry it.</param>
/// <param name="settings">The game's language (<see cref="IGameSettingsService.LanguageAsync"/>) goes with every start, as the form's <c>lang</c>.</param>
public sealed class ServerServersService(HttpClient http, ServerCookie cookie, ServerCache<ServerLaunchCatalogue> cache, ILauncherBridge bridge, IGameSettingsService settings, IAddonsService addons, ILogger<ServerServersService> log, StartQuestion? question = null, StartRetry? retry = null) : IServersService
{
    const string Failed = "Launch.Failed";

    /// <summary>What a placed item's <see cref="MapMarker.Until"/> is counted from.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>The server answered 401: the sign-in ended (expired, signed out elsewhere). Nothing here signs the player out; he is told to sign in again.</summary>
    const string SignedOut = "Launch.SignedOut";
    /// <summary>A start or a map of a game that got no answer: the network error, not the generic failure.</summary>
    const string Unreached = "Signin.LinkFailed";

    public async Task<IReadOnlyList<Reserve>> ReservesAsync() => [.. (await LoadAsync()).Reserves.Select(r => new Reserve(r.Id, r.Name))];

    public async Task<IReadOnlyList<MapMarker>> MarkersAsync(int reserve) => [.. await StartsAsync(reserve), .. (await PlacedAsync()).Where(p => p.Reserve == reserve).Select(p => p.Marker)];

    /// <summary>The catalogue is read once and the player's placed items are asked once for all the reserves, not once for each.</summary>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<MapMarker>>> WorldStartsAsync()
    {
        var placed = await PlacedAsync();
        return (await LoadAsync()).Reserves.ToDictionary(r => r.Id, r => (IReadOnlyList<MapMarker>)[.. r.Starts.Select(s => Marker(s)).Concat(placed.Where(p => p.Reserve == r.Id).Select(p => p.Marker)).OfType<MapMarker>().Where(m => m.Kind is MarkerKind.Lodge or MarkerKind.Tent)]);
    }

    async Task<IEnumerable<MapMarker>> StartsAsync(int reserve) =>
        (await LoadAsync()).Reserves.Where(r => r.Id == reserve).SelectMany(r => r.Starts).Select(s => Marker(s)).OfType<MapMarker>();

    /// <summary>The starts of the game's reserve and the host's placed items there (<see cref="ServerCatalogApi.GamePlaced"/>): the host's tents can be picked as the start (<see cref="JoinAsync"/>), its other items are shown only (<see cref="MapMarker.Only"/>). Without markers when the server does not give them, with the message key of
    /// the reason: the 403's <c>why</c> (<see cref="ServerPlacedRefusal"/>; a password it has was not given or is wrong, <see cref="ServerCatalogApi.GamePassword"/>, percent-encoded), else <c>Signin.LinkFailed</c> (no answer), <c>Launch.SignedOut</c> for an ended sign-in (401) or the generic <c>Launch.Failed</c> (a broken reply, a game that is gone, any other status).</summary>
    public async Task<JoinMap> JoinMarkersAsync(long server, int reserve, string? password)
    {
        if (cookie.Value is null) return new(null, Failed);
        var path = ServerCatalogApi.GamePlaced(server);
        try
        {
            using var request = cookie.Request(HttpMethod.Get, path);
            if (password is { Length: > 0 }) request.Headers.Add(ServerCatalogApi.GamePassword, Uri.EscapeDataString(password));
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerPlaced>() is { Items: not null } placed)
                return new([.. await StartsAsync(reserve), .. placed.Items.Where(i => i.Reserve == reserve && i.Id is > 0 and <= int.MaxValue).Select(Placed).OfType<MapMarker>().Select(m => m.Kind == MarkerKind.Tent ? m : m with { Only = true })]);
            log.LogWarning("The server answered {Path} with {Status}: no map of the game", path, (int)response.StatusCode);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) return new(null, SignedOut);
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden && await response.Content.ReadFromJsonAsync<ServerPlacedRefusal>() is { Why: { } why } && PlacedRefusals.TryGetValue(why, out var key))
                return new(null, key);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no map of the game", path, e.Message);
            return new(null, e is System.Text.Json.JsonException ? Failed : Unreached);
        }
        return new(null, Failed);
    }

    /// <summary>The 403's reasons (<see cref="ServerPlacedRefusal"/>) and the message each has, the join's own where it has one.</summary>
    static readonly Dictionary<string, string> PlacedRefusals = new()
    {
        ["password"] = "Join.WrongPassword", ["full"] = "Join.Full", ["friends"] = "Join.NotAllowed", ["hunterscore"] = "Join.NotAllowed", ["starting"] = "Join.HostNotReady", ["punch"] = "Join.HostNotReady", ["network"] = "Join.HostNetwork", ["banned"] = "Join.Banned",
    };

    /// <summary>The open games of the server (<see cref="ServerCatalogApi.Games"/>, for a signed-in player: the browser's host and the session cookie); none when signed out (the server is not asked) or when it does not answer. A player is placed on the map where the server says (<c>mapX</c>, <c>mapY</c>), and not when it does not.</summary>
    public async Task<IReadOnlyList<GameServer>> ServersAsync()
    {
        if (cookie.Value is null) return [];
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerCatalogApi.Games);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerGame[]>() is { } games)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                return [.. games.Where(g => g.Reserve is not null).Select(g => Game(g, now))];
            }
            log.LogWarning("The server answered {Path} with {Status}: no games", ServerCatalogApi.Games, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no games", ServerCatalogApi.Games, e.Message);
        }
        return [];
    }

    /// <summary>The host is the game's own handle; the game's age is the time since it was created. A host can set any Hunter Score limit: it is kept within 0 to 99999, and no limit is that whole range, as the list shows it. A player's place is the server's percent of the map, as sent. The distance is the server's word for it (<c>short</c>, <c>medium</c>, <c>long</c>), none for anything else or no field.</summary>
    static GameServer Game(ServerGame g, long now) => new(g.Id, g.Name ?? "", g.Description ?? "", Whole(g.Reserve!.Id), g.Clients?.Length ?? 0, Whole(g.Max), g.Handle ?? "", g.Password, g.Distance switch { "short" => Distance.Short, "medium" => Distance.Medium, "long" => Distance.Long, _ => null },
        Whole(now - g.Started), Whole(g.Min ?? 0, 99999), Whole(g.MaxScore ?? 99999, 99999),
        [.. (g.Clients ?? []).Select(c => new GamePlayer(c.Handle ?? "", Whole(c.Hunterscore), c.MapX, c.MapY, Avatars.Slot(c.Avatar)))], g.Why, g.Language ?? "", g.Event, g.EventDiffers, g.JoinsFail);

    static int Whole(long n, int max = int.MaxValue) => (int)Math.Clamp(n, 0, max);

    public async Task<IReadOnlyList<Tutorial>> TutorialsAsync() => [.. (await LoadAsync()).Tutorials.Select(t => new Tutorial(t.Id, t.Name, "", t.Reserve))];

    public async Task<IReadOnlyList<Loadout>?> LoadoutsAsync()
    {
        if (cookie.Value is null) return [];
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.Loadouts);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerLoadout[]>() is { } loadouts)
                return [.. loadouts.Select(l => new Loadout(l.Id, l.Name))];
            log.LogWarning("The server answered {Path} with {Status}: no loadouts", ServerAccountApi.Loadouts, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no loadouts", ServerAccountApi.Loadouts, e.Message);
        }
        return null;
    }

    /// <summary>The player's own placed items (<see cref="ServerAccountApi.Placed"/>) with the reserve of each; none when signed out or when the server does not answer.</summary>
    async Task<(int Reserve, MapMarker Marker)[]> PlacedAsync()
    {
        if (cookie.Value is null) return [];
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.Placed);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerPlaced>() is { Items: not null } placed)
                return [.. placed.Items.Where(i => i.Id is > 0 and <= int.MaxValue).Select(i => (i.Reserve, Marker: Placed(i))).Where(p => p.Marker is not null).Select(p => (p.Reserve, p.Marker!))];
            log.LogWarning("The server answered {Path} with {Status}: no placed items", ServerAccountApi.Placed, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no placed items", ServerAccountApi.Placed, e.Message);
        }
        return [];
    }

    /// <summary>A placed item's marker id is its negated guid, which no location number is. A variant this launcher has no picture for is a plain item of its kind.</summary>
    MapMarker? Placed(ServerPlacedItem i)
    {
        MarkerKind? kind = i.Kind switch
        {
            "tent" => MarkerKind.Tent,
            "caller" => MarkerKind.Caller,
            "groundblind" => MarkerKind.GroundBlind,
            "waterfowlblind" => MarkerKind.WaterfowlBlind,
            "treestand" => MarkerKind.TreeStand,
            "tripod" => MarkerKind.Tripod,
            "deployabletower" => MarkerKind.DeployableTower,
            "climbing" => MarkerKind.Climbing,
            "decoy" => MarkerKind.Decoy,
            "bait" => MarkerKind.Bait,
            "feeder" => MarkerKind.Feeder,
            "tripodrest" => MarkerKind.TripodRest,
            "target" => MarkerKind.Target,
            "shootingmat" => MarkerKind.ShootingMat,
            "flag" => MarkerKind.Flag,
            _ => null,
        };
        if (kind is not { } k)
            return null;
        var variant = Known(k, i.Variant);
        DateTimeOffset? until = variant is not null && i.Left is { } left ? Clock.GetUtcNow().AddSeconds(left) : null;  // seconds left, not the end time: the player's clock may be wrong
        return new(-(int)i.Id, k, i.Name, i.X, i.Y, Variant: variant, Until: until);
    }

    public Task<Result> StartSingleAsync(int reserve, int marker, int minutes, int loadout) =>
        LaunchAsync([("reserve", $"{reserve}"), Start(marker), ("time", $"{minutes}"), ("loadout", $"{loadout}")]);

    public Task<Result> StartTutorialAsync(int id) => LaunchAsync([("tutorial", $"{id}")]);

    /// <summary>From the catalogue, so it shows or goes within <see cref="ServerCache{T}.Lifetime"/> of the server's switch.</summary>
    public async Task<int?> RangeAsync() => (await LoadAsync()).Range?.Reserve;

    public Task<Result> StartRangeAsync() => LaunchAsync([("range", "1")]);

    public Task<Result> CreateAsync(NewGame game, int reserve, int marker, int minutes, int loadout)
    {
        List<(string, string)> form = [("mp", "host"), ("reserve", $"{reserve}"), Start(marker), ("time", $"{minutes}"), ("loadout", $"{loadout}"),
            ("name", game.Name), ("description", game.Description), ("public_game", game.FriendsOnly ? "0" : "1"), ("free_players", "1"), ("max_players", $"{game.MaxPlayers}")];
        if (game.Language.Length > 0) form.Add(("language", game.Language));
        if (game.MinScore is { } min && game.MaxScore is { } max) form.AddRange([("hs_min", $"{min}"), ("hs_max", $"{max}")]);
        if (game.Password is { Length: > 0 } password) form.Add(("password", password));
        return LaunchAsync([.. form]);
    }

    /// <summary>The game has its reserve and start time, so a join sends neither. A tent marker of a join map (a negative id, the negated guid) is a tent of the game's host: <c>host_tent</c> says so, and the server checks it.</summary>
    public async Task<Result> JoinAsync(long server, int marker, string? password, int loadout)
    {
        List<(string, string)> form = [("mp", "join"), ("network_id", $"{server}"), Start(marker), ("loadout", $"{loadout}")];
        if (marker < 0) form.Add(("host_tent", "1"));
        // species_content (a content folder with an archive: hr_core mounts it with the species fixes where they apply, docs/hr-core.md; a host whose game has the content's species lets only such a launcher join) and, with it, what the content step mounted are the last fields read: LaunchAsync's `late`
        if (password is { Length: > 0 }) form.Add(("password", password));
        joinSession = null;
        var started = await LaunchAsync([.. form], url => joinSession = SessionOf(url), late: content => bridge.HasContentFolder ? [("species_content", "1"), .. content] : []);
        // the game is patched at its start, so only now is known whether it loads a lodge the host allows: the door page then shows this player the other players' lodges (#1311)
        if (started.Ok && bridge.JoinsLodges && joinSession is { } session) await ReportStartAsync(ServerLaunchApi.LodgeJoin, "lodge_join", session);
        return started;
    }

    string? joinSession;

    /// <summary>What the species report decides, from the server's answer (<c>Status</c> 0: none; <c>Said</c>: a success whose body says the report was taken) and <paramref name="ok"/> (the game's own: its fixes applied). Fixes not applied end a start that <paramref name="stops"/> (a join of a host that has content or may have), and any start whose report got 409 (the server already holds another answer for this launch). A report not taken ends a start that stops, and any with 409, as not confirmed; a solo or host start, or a join of a host without content, runs.</summary>
    static SpeciesVerdict SpeciesVerdictOf((int Status, bool Said) report, bool ok, bool stops)
    {
        var conflict = report.Status == 409;
        if (!ok) return stops || conflict ? SpeciesVerdict.FixesFailed : SpeciesVerdict.Run;
        return conflict || stops && !report.Said ? SpeciesVerdict.NotConfirmed : SpeciesVerdict.Run;
    }

    /// <summary>How long a report may hold a start: the game waits for it (<see cref="GameLaunch.SpeciesReport"/>).</summary>
    static readonly TimeSpan ReportWithin = TimeSpan.FromSeconds(5);

    static readonly System.Text.RegularExpressions.Regex SessionInUrl = new("/([0-9a-f]{40})/lang/");

    static string? SessionOf(string url) => SessionInUrl.Match(url) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>Tells the server, on <paramref name="path"/> (<see cref="ServerLaunchApi.LodgeJoin"/>: the game started for the join of <paramref name="session"/> has every lodge patch applied; <see cref="ServerLaunchApi.SpeciesContent"/>: the game of the start has the content folder mounted with the species fixes, or <paramref name="ok"/> false: it does not); a failure or no answer within <see cref="ReportWithin"/> only leaves the server without the answer, which it takes as a no. Returns the answer's status (0: none) and whether its body says <paramref name="key"/> true.</summary>
    async Task<(int Status, bool Said)> ReportStartAsync(string path, string key, string session, bool ok = true, (string, string)[]? more = null)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ReportWithin);
            using var request = cookie.Request(HttpMethod.Post, path);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Content = new FormUrlEncodedContent([KeyValuePair.Create("session", session), KeyValuePair.Create("ok", ok ? "1" : "0"), .. (more ?? []).Select(f => KeyValuePair.Create(f.Item1, f.Item2))]);
            using var response = await http.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("The server refused {Path} ({Status})", path, (int)response.StatusCode);
                return ((int)response.StatusCode, false);
            }
            // taken only when the answer says so: the server answers 200 with the key false for a report it did not take
            using var answer = await System.Text.Json.JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
            return ((int)response.StatusCode, answer.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && answer.RootElement.TryGetProperty(key, out var said) && said.ValueKind == System.Text.Json.JsonValueKind.True);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", path, e.Message);
        }
        return (0, false);
    }

    /// <summary><c>content_version</c> and <c>addons</c> of a join and of a start's report: neither when nothing is mounted, no <c>addons</c> when none is.</summary>
    static (string, string)[] ContentFields(MountedContent? mounted) => mounted switch
    {
        null => [],
        { Addons: [] } => [("content_version", $"{mounted.Version}")],
        _ => [("content_version", $"{mounted.Version}"), ("addons", string.Join(',', mounted.Addons))],
    };

    /// <summary>Starts in a row whose optional part did not run, since the launcher opened.</summary>
    int partFailures;

    /// <summary>The last <see cref="ReportStartResultAsync"/>; tests wait for it.</summary>
    internal Task StartReport { get; private set; } = Task.CompletedTask;

    /// <summary>The report of <see cref="ServerLaunchApi.SpeciesContent"/> that follows a start, sent once and without holding it. <paramref name="fields"/> name the start (<c>session</c>, <c>ok</c> and what was mounted, the same as the species report's, so the server takes it as that answer again; empty: the start says nothing) and <c>part</c>, whether its optional part ran (<see cref="Result.Part"/>).
    /// <paramref name="closed"/> (<see cref="ILauncherBridge.TakeClosedReport"/>) is only counted by the server; without a good answer it is not done (<see cref="ILauncherBridge.ClosedReportAnswered"/>). Nothing else changes.</summary>
    async Task ReportStartResultAsync(string userSession, (string, string)[] fields, ClosedDayReport? closed)
    {
        var counted = false;
        if (closed is not null) fields = [.. fields, ("closed", closed.Value)];
        try
        {
            using var timeout = new CancellationTokenSource(ReportWithin);
            using var request = cookie.Request(HttpMethod.Post, ServerLaunchApi.SpeciesContent, userSession);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Content = new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Item1, f.Item2)));
            using var response = await http.SendAsync(request, timeout.Token);
            // 409: this launch's species answer differs from its first one; the server has counted and kept the rest
            counted = response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.Conflict;
            if (!counted) log.LogWarning("The server refused {Path} ({Status})", ServerLaunchApi.SpeciesContent, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", ServerLaunchApi.SpeciesContent, e.Message);
        }
        finally { if (closed is not null) bridge.ClosedReportAnswered(closed, counted); }
    }

    /// <summary>#1970: once the game this start launched has exited, for any reason (menu quit, window close, crash), tells the server to end the account's open hunt (<see cref="ServerAccountApi.HuntEnd"/>) so the store sells and the page stops saying a hunt is on without the heartbeat timeout. <paramref name="session"/> is a token of the start's launch: the server ends the hunt only while that launch is still the latest. The bridge's watch is shared with the UI's; no watch (null: a game this launcher did not start) makes no call. A failure or no answer leaves the heartbeat timeout to end it; a launcher that is killed never calls it.</summary>
    internal Task HuntEnd { get; private set; } = Task.CompletedTask;

    async Task EndHuntWhenGameExitsAsync(string userSession, string session)
    {
        try
        {
            if (await bridge.WhenGameExitsAsync() is null) return;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            return;
        }
        await EndHuntAsync(userSession, session);
    }

    async Task EndHuntAsync(string userSession, string session)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ReportWithin);
            using var request = cookie.Request(HttpMethod.Post, ServerAccountApi.HuntEnd, userSession);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Content = new FormUrlEncodedContent([KeyValuePair.Create("session", session)]);
            using var response = await http.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) log.LogWarning("The server refused {Path} ({Status})", ServerAccountApi.HuntEnd, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", ServerAccountApi.HuntEnd, e.Message);
        }
    }

    static readonly Dictionary<string, string> Refusals = new() { ["launcher_too_old"] = "Launch.TooOld", ["hunt_running"] = "Launch.HuntRunning", ["the shooting range is not offered"] = "Launch.NoRange", ["content_missing"] = "Join.ContentMissing", ["password"] = "Join.WrongPassword", ["full"] = "Join.Full", ["not_allowed"] = "Join.NotAllowed", ["host_not_ready"] = "Join.HostNotReady", ["host_network"] = "Join.HostNetwork", ["banned"] = "Join.Banned" };

    /// <summary>A placed tent's marker id is its negated guid (<see cref="Placed"/>).</summary>
    static (string, string) Start(int marker) => marker < 0 ? ("tent", $"{-marker}") : ("lodge", $"{marker}");

    static MapMarker? Marker(ServerStart s) => s.Kind switch
    {
        "lodge" => new MapMarker(s.Id, MarkerKind.Lodge, s.Name, s.X, s.Y, Description: s.Description),
        "campsite" => new MapMarker(s.Id, MarkerKind.Campsite, s.Name, s.X, s.Y),
        "tower" => new MapMarker(s.Id, MarkerKind.Tower, s.Name, s.X, s.Y),
        "interest" => new MapMarker(s.Id, MarkerKind.Interest, s.Name, s.X, s.Y, Variant: Known(MarkerKind.Interest, s.Variant)),
        "powerline" => new MapMarker(s.Id, MarkerKind.PowerLine, s.Name, s.X, s.Y),
        "windturbine" => new MapMarker(s.Id, MarkerKind.WindTurbine, s.Name, s.X, s.Y),
        _ => null,
    };

    /// <summary>The variant if the launcher knows it for the kind, else null: the marker is a plain one.</summary>
    static string? Known(MarkerKind kind, string? variant) => MapMarker.Variants.TryGetValue(kind, out var known) && known.Contains(variant) ? variant : null;

    /// <param name="late">Fields that depend on the PC and are read as late as possible (a walk of the content folder, off the UI thread): after the refusal check, right before the request, so whatever a start prepares first (a download of the content) counts. It gets the fields that say what the content step mounted.</param>
    async Task<Result> LaunchAsync((string, string)[] form, Action<string>? urlKnown = null, Func<(string, string)[], (string, string)[]>? late = null)
    {
        // one start at a time: while one waits on its question, or starts again after it, a second Play gets no launch of its own, which would take over the first one's hunt
        if (Interlocked.Exchange(ref launching, 1) == 1) return Result.Fail("Launch.AlreadyStarting");
        try
        {
            // a start Windows blocked is tried again by itself: the tries are counted over the whole start, Start again included
            var blocked = 0;
            long? since = null;
            StartQuestion.Answer? answer = null;
            Result? overdue = null;  // the last block, as the start ends when its next try comes too late
            var account = cookie.Value;  // who pressed Play
            while (true)
            {
                var asked = new Asked { Answer = answer };
                if (overdue is not null)
                {
                    var (first, gaveUp) = (since!.Value, overdue);
                    asked.GiveUp = () => retry!.Closing ? Result.Fail(Result.Declined) : Time.GetElapsedTime(first) > RetryWithin ? gaveUp : null;
                }
                var result = await LaunchOnceAsync(form, asked, urlKnown, late);
                if (asked.GaveUp) return result;  // no try was made: nothing to count
                if (asked.Answer == StartQuestion.Answer.StartAgain)
                {
                    (answer, overdue) = (null, null);  // the player asked for this start: no minute of an earlier block ends it
                    continue;
                }
                if (result.Exit is not { ExitCode: GameExit.WindowsBlocked } exit) return result;
                since ??= Time.GetTimestamp();
                if (retry is null || ++blocked >= StartRetry.Tries || Time.GetElapsedTime(since.Value) + RetryPauses[blocked - 1] > RetryWithin)
                    return result with { Exit = exit with { TriedAgain = blocked > 1 } };
                log.LogInformation("Windows blocked the start, try {Next} of {Tries} in {Seconds} s", blocked + 1, StartRetry.Tries, (int)RetryPauses[blocked - 1].TotalSeconds);
                answer = asked.Answer;  // "Play anyway" is not asked again
                // also given up: a player who signed out or in as another in the pause
                if (!await retry.PauseAsync(Delay(RetryPauses[blocked - 1])) || cookie.Value != account) return Result.Fail(Result.Declined);
                overdue = result with { Exit = exit with { TriedAgain = blocked > 1 } };
            }
        }
        finally
        {
            retry?.End();
            Volatile.Write(ref launching, 0);
        }
    }

    static readonly TimeSpan[] RetryPauses = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(20)];
    /// <summary>No further try starts later than this after the first block.</summary>
    static readonly TimeSpan RetryWithin = TimeSpan.FromSeconds(60);

    int launching;

    /// <summary>What one launch's question was answered; null: not asked.</summary>
    sealed class Asked
    {
        public StartQuestion.Answer? Answer;
        /// <summary>Asked of a try after a block when it has come to its start: what the start ends with when the try is not to be made; null: make it.</summary>
        public Func<Result?>? GiveUp;
        public bool GaveUp;
    }

    async Task<Result> LaunchOnceAsync((string, string)[] form, Asked asked, Action<string>? urlKnown, Func<(string, string)[], (string, string)[]>? late)
    {
        if (cookie.Value is not { } session) return Result.Fail(Failed);
        // a start the launcher refuses anyway (another game runs) leaves no trace on the server (#1832); a process list is slow, so off the UI thread
        if (await Task.Run(bridge.RefuseStart) is { } refused) return refused;
        // the add-on switches as the server answers them now (none when it does not): the content step puts the add-ons' packages in place by them
        string[] on = [.. (await addons.GetAsync() ?? []).Where(a => a.On).Select(a => a.Id)];
        // the content packages first: a download holds the start, which must not age the launch below (its grace and token)
        var mounted = await Task.Run(() => bridge.PrepareStart(on));
        // what the download took long enough for: a game that started meanwhile or a lost start lock refuses again, before the server opens a hunt that the launcher would then refuse; and a player who signed out and in again is another player: this Play is the old session's
        if (await Task.Run(bridge.RefuseStart) is { } refusedNow) return refusedNow;
        if (cookie.Value != session) return Result.Fail(Failed);
        if (asked.GiveUp?.Invoke() is { } end)
        {
            asked.GaveUp = true;
            return end;
        }
        // one set for the join and the report: what was mounted, whatever the switches are by then
        var content = ContentFields(mounted);
        if (late is not null) form = [.. form, .. await Task.Run(() => late(content))];
        try
        {
            using var request = cookie.Request(HttpMethod.Post, ServerLaunchApi.Launch, session);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            var sent = form.Append(("lang", await settings.LanguageAsync()));  // the game's language rides on every start
            request.Content = new FormUrlEncodedContent(sent.Select(f => KeyValuePair.Create(f.Item1, f.Item2)));
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerLaunch>() is { Url.Length: > 0 } launch)
            {
                var answered = response.Headers.Date is { } date ? DateTimeOffset.UtcNow - date : (TimeSpan?)null;
                var made = await GameLaunchOf(launch);
                if (made.Value is not { } game) return Result.Fail(made.Error!);
                game = game with { ClockAhead = answered };
                if (launch.DayEnd == false) game = game with { NoDayEnd = true };  // an evening start of a seasonal event: the day must not end at 19:00
                urlKnown?.Invoke(launch.Url);
                // off the UI thread: the launcher may wait for Steam to sign in
                // a game whose report does not say the content folder patch is off for want of a folder (applied; refused, skipped or not run with the closed part count as not applied) tells the server whether it has the species fixes, between the patches and the game's first code (GameLaunch.SpeciesReport), so before its first connect
                // a join of a host whose game got the content is refused by the server at the connect unless this game has the species: it does not run without them (Launch.SpeciesFixes). A server that does not say whether the host has content gets the same
                var stops = form.Contains(("mp", "join")) && launch.HostContent != false;
                // a game that runs without the content (not ok) has mounted no version and no add-on
                var launchSession = SessionOf(launch.Url);
                bool? species = null;  // what the species report said; the server keeps a launch's first answer
                if (launchSession is not null) game = game with { SpeciesReport = ok => { species ??= ok; return SpeciesVerdictOf(ReportStartAsync(ServerLaunchApi.SpeciesContent, "species_content", launchSession, ok, ok ? content : []).GetAwaiter().GetResult(), ok, stops); } };
                // asked once per launch: the bridge's own second try (without Steam) keeps the answer
                if (question is not null && launch.StartPartMessage != false)
                    game = game with { PartMissing = () => (asked.Answer ??= question.Ask(partFailures > 0)) == StartQuestion.Answer.PlayAnyway };
                var started = await Task.Run(() => bridge.StartGame(game));
                if (started.Ok && launchSession is not null) HuntEnd = EndHuntWhenGameExitsAsync(session, launchSession);
                // every start reports, also a refused one: one whose optional part did or did not run, and a hunt with special animals that the missing or failed closed file ended
                var part = started.Part;
                var closed = bridge.TakeClosedReport();
                (string, string)[] fields = launchSession is not null && (started.Ok || part is not null)
                    ? [("session", launchSession), ("ok", species == true ? "1" : "0"), .. species == true ? content : [], .. part is { Length: > 0 } ? new[] { ("part", part) } : []]
                    : [];
                if (fields.Length > 0 || closed is not null) StartReport = ReportStartResultAsync(session, fields, closed);
                if (part is not (null or "started")) partFailures++;
                else if (started.Ok) partFailures = 0;
                // the launcher ended this game itself, so its hunt is ended at once: the next start may fail and then nothing else would
                // so is the hunt of a game Windows blocked: the next try has a launch and a hunt of its own
                if ((asked.Answer is StartQuestion.Answer.StartAgain or StartQuestion.Answer.Cancel || started.Exit is { ExitCode: GameExit.WindowsBlocked }) && launchSession is not null) await EndHuntAsync(session, launchSession);
                if (asked.Answer == StartQuestion.Answer.Cancel)
                {
                    question!.Cancelled();
                    return Result.Fail(Result.Declined);
                }
                return started;
            }
            log.LogWarning("The server refused {Path} ({Status})", ServerLaunchApi.Launch, (int)response.StatusCode);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) return Result.Fail(SignedOut);  // the server answers 401 only to a session it does not take any more
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden && await response.Content.ReadFromJsonAsync<ServerRefusal>() is { Error: "locked" })
                return Result.Fail("Account.Locked");  // the operator locked the account (docs/server.md#account-locks)
            // a refused join or range start says why; any other refusal is the generic failure
            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest && await response.Content.ReadFromJsonAsync<ServerRefusal>() is { Error: { } why } && Refusals.TryGetValue(why, out var key))
                return Result.Fail(key, why == "launcher_too_old" && http.BaseAddress is { } site ? new Uri(site, "/download").AbsoluteUri : null);  // the website's Download page, the one place the Setup is linked
            if ((int)response.StatusCode >= 500) return Result.Fail(Unreached);  // a restart, a deploy: the server's host answers, the server does not
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", ServerLaunchApi.Launch, e.Message);
            return Result.Fail(e is System.Text.Json.JsonException ? Failed : Unreached);
        }
        return Result.Fail(Failed);
    }

    /// <summary>Waits between payload attempts; tests replace it so they do not sleep.</summary>
    internal Func<TimeSpan, Task> Delay { get; set; } = Task.Delay;

    /// <summary>The clock of the minute in which a blocked start is tried again.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    static readonly TimeSpan[] PayloadWaits = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    (string Sha256, byte[] Blob)? payloadCache;

    /// <summary>The start the launch answer describes; a failure when the server sent a malformed seed or launch id, or (when <see cref="ILauncherBridge.AcceptsPayload"/>) a malformed payload hash (<see cref="Failed"/>), or the payload could not be fetched (<c>Launch.StartFile</c>): the game is never started half-configured.
    /// A launcher whose hr_core accepts no payload neither fetches nor checks the named one: the game starts with the seed and launch id alone.</summary>
    async Task<Result<GameLaunch>> GameLaunchOf(ServerLaunch launch)
    {
        byte[]? seed = null;
        if (launch.Seed is { } s)
        {
            if (s.Length != 32 || !s.All(Uri.IsHexDigit))
            {
                log.LogWarning("The server sent a malformed seed, the start is refused");
                return Result<GameLaunch>.Fail(Failed);
            }
            seed = Convert.FromHexString(s);
        }
        if (launch.LaunchId is { } id && (id.Length is 0 or > 63 || id.Any(c => c is < ' ' or > '~')))
        {
            log.LogWarning("The server sent a malformed launch id, the start is refused");
            return Result<GameLaunch>.Fail(Failed);
        }
        if (launch.Payload is not { } payload) return Result<GameLaunch>.Success(new(launch.Url, seed, launch.LaunchId));
        if (!bridge.AcceptsPayload)
        {
            log.LogWarning("The server named a payload, but hr_core.dll accepts none: the game starts without it");
            return Result<GameLaunch>.Success(new(launch.Url, seed, launch.LaunchId));
        }
        var sha = payload.Sha256;
        if (sha is not { Length: 64 } || !sha.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            log.LogWarning("The server sent a malformed payload hash, the start is refused");
            return Result<GameLaunch>.Fail(Failed);
        }
        if (await PayloadAsync(sha) is not { } blob) return Result<GameLaunch>.Fail("Launch.StartFile");
        return Result<GameLaunch>.Success(new(launch.Url, seed, launch.LaunchId, blob));
    }

    /// <summary>The payload blob of <paramref name="sha256"/>: the last one fetched is kept, so starting again makes no request. At most three attempts; a transport error, a timeout, a refusal or a body of another hash fails one.</summary>
    async Task<byte[]?> PayloadAsync(string sha256)
    {
        if (payloadCache is { } cached && cached.Sha256 == sha256) return cached.Blob;
        var reason = "";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var request = cookie.Request(HttpMethod.Get, ServerLaunchApi.Payload + sha256);
                using var response = await http.SendAsync(request);
                if (!response.IsSuccessStatusCode) reason = $"status {(int)response.StatusCode}";
                else
                {
                    var blob = await response.Content.ReadAsByteArrayAsync();
                    if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(blob)) == sha256)
                    {
                        payloadCache = (sha256, blob);
                        return blob;
                    }
                    reason = "the body has another hash";
                }
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                reason = e.Message;
            }
            if (attempt == PayloadWaits.Length) break;
            await Delay(PayloadWaits[attempt]);
        }
        log.LogWarning("The payload {Sha256} could not be fetched ({Reason}), the start is refused", sha256, reason);
        return null;
    }

    async Task<ServerLaunchCatalogue> LoadAsync() =>
        await cache.LoadAsync(http, cookie.Host, ServerCatalogApi.Reserves, c => c is { Reserves: not null, Tutorials: not null } && c.Reserves.All(r => r.Starts is not null), log)
        ?? new([], []);
}
