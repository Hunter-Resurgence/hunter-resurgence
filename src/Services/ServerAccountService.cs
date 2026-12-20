using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Resurgence.Services.Mocks;

namespace Resurgence.Services;

/// <summary>The account of the signed-in player: the account settings are the community server's: the avatar (<see cref="ServerAccountApi.AvatarChoices"/>: the game's avatars to choose from, the one imported from the player's backup while
/// they have it, and the choice, <see cref="ServerAccountApi.SetAvatar"/>), the name, the header picture, the multiplayer bans, the units, the time zone and the date and time formats; only the recruit page is the mock's. Without a session, or when the server
/// does not answer, the avatar is the default one, there is nothing to choose and a choice fails.</summary>
/// <param name="http">Base address is the server, <c>UseCookies</c> off.</param>
public sealed class ServerAccountService(HttpClient http, ServerCookie cookie, MockAccountService mock, ILogger<ServerAccountService> log) : IAccountService
{
    public event Action? Changed;

    public async Task<Account> AccountAsync() => new(Avatars.Slot((await FetchAsync(http, cookie, log))?.Current));

    /// <summary>The game's avatars the player can choose in the order of its list (while an own picture is selected, the one whose id is the head the game uses is <c>InGame</c>), then the picture taken in game and the one imported from a backup when the player has them, then the store's avatars it has not unlocked (locked, with the store item that unlocks one); the avatar-<c>id</c> slots, the picture's link for a picture.</summary>
    public async Task<IReadOnlyList<AvatarChoice>> AvatarsAsync()
    {
        if (await FetchAsync(http, cookie, log) is not { } a) return [];
        var choices = (a.Ids ?? []).Select(id => new AvatarChoice($"avatar-{id}", $"{id}", false, InGame: a.Own && a.Face == id)).ToList();
        if (a.Ingame is not null) choices.Add(new(Avatars.Slot(a.Ingame), "", false, FromGame: true, Taken: a.IngameTs is { } ts ? DateTimeOffset.FromUnixTimeSeconds(ts).UtcDateTime : null,
            Preview: a.Ingame == a.Current ? null : await PreviewAsync(a.Ingame)));
        if (a.Imported is not null) choices.Add(new(Avatars.Slot(a.Imported), "", false));
        choices.AddRange((a.Locked ?? []).Select(l => new AvatarChoice($"avatar-{l.Id}", l.Name ?? $"{l.Id}", true, l.Item)));
        return choices;
    }

    /// <summary>The in-game picture while it is not the avatar: the server serves it to its signed-in owner only, and a page's <c>&lt;img&gt;</c> (the launcher's WebView) sends no session, so the picture is read here with the cookie and drawn from its bytes
    /// (<c>data:</c>, a 242 x 242 JPEG); null when it cannot be read (the page then draws its link, which shows nothing).</summary>
    async Task<string?> PreviewAsync(string link)
    {
        if (cookie.Value is null || !Uri.TryCreate(link, UriKind.Absolute, out var u)) return null;
        try
        {
            using var request = cookie.Request(HttpMethod.Get, u.AbsolutePath);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode) return Avatars.JpegPrefix + Convert.ToBase64String(await response.Content.ReadAsByteArrayAsync());
            log.LogWarning("The server answered {Path} with {Status}: no preview of the in-game picture", u.AbsolutePath, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no preview of the in-game picture", u.AbsolutePath, e.Message);
        }
        return null;
    }

    public Task<Result> SetAvatarAsync(string id) => PostAsync(ServerAccountApi.SetAvatar, "id", Avatars.IdOf(id) ?? Avatars.PictureId(id));

    public async Task<HeaderChoices> HeaderPicturesAsync()
    {
        if (cookie.Value is null) return new(null, []);
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.HeaderChoices);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerHeaders>() is { } h)
                return new(h.Current, [.. (h.Pictures ?? []).Select(p => new HeaderPicture(p.File, p.Title))]);
            log.LogWarning("The server answered {Path} with {Status}: no header pictures", ServerAccountApi.HeaderChoices, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no header pictures", ServerAccountApi.HeaderChoices, e.Message);
        }
        return new(null, []);
    }

    public Task<Result> SetHeaderPictureAsync(string file) => PostAsync(ServerAccountApi.SetHeader, "file", file, announce: false);

    public async Task<IReadOnlyList<GameBan>> GameBansAsync()
    {
        if (cookie.Value is null) return [];
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.Bans);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerGameBans>() is { Bans: { } bans })
                return [.. bans.Select(b => new GameBan(b.Handle, DateTimeOffset.FromUnixTimeSeconds(b.Ts).UtcDateTime, Avatars.Slot(b.Avatar)))];
            log.LogWarning("The server answered {Path} with {Status}: no bans", ServerAccountApi.Bans, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no bans", ServerAccountApi.Bans, e.Message);
        }
        return [];
    }

    public Task<Result> UnbanAsync(string handle) => PostAsync($"{ServerAccountApi.Bans}/unban", "handle", handle, announce: false);

    public async Task<IReadOnlyList<SignedInDevice>?> DevicesAsync()
    {
        var sent = cookie.Value;  // the one this request carries: a 401 drops this one, never a sign-in made while it was in flight
        if (sent is null) return [];
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.Devices, sent);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerDevices>() is { Devices: { } devices })
                return [.. devices.Select(d => new SignedInDevice(d.Id, d.Kind ?? "", d.Label, d.Lang, DateTimeOffset.FromUnixTimeSeconds(d.First).UtcDateTime, DateTimeOffset.FromUnixTimeSeconds(d.Last).UtcDateTime, d.Current, d.Launcher))];
            cookie.Refused(response, sent);
            log.LogWarning("The server answered {Path} with {Status}: no devices", ServerAccountApi.Devices, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no devices", ServerAccountApi.Devices, e.Message);
        }
        return null;
    }

    public Task<Result> RevokeDeviceAsync(string id) => PostAsync($"{ServerAccountApi.Devices}/revoke", "id", id, announce: false);

    public async Task<Result> SignOutEverywhereAsync()
    {
        if (cookie.Value is null) return Result.Fail("Store.Oops");
        try
        {
            using var request = cookie.Request(HttpMethod.Post, $"{ServerAccountApi.Devices}/signout-all");
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode) return Result.Success;
            log.LogWarning("The server refused {Path} ({Status})", $"{ServerAccountApi.Devices}/signout-all", (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", $"{ServerAccountApi.Devices}/signout-all", e.Message);
        }
        return Result.Fail("Store.Oops");
    }

    public Task<Result> SetImperialAsync(bool imperial) => PostAsync(ServerAccountApi.Settings, "use_imperial", imperial ? "1" : "0");

    public Task<Result> SetTimeZoneAsync(string zone) => PostAsync(ServerAccountApi.Settings, "time_zone", zone);

    public Task<Result> SetDateFormatAsync(string format) => PostAsync(ServerAccountApi.Settings, "date_format", format);

    public Task<Result> SetTimeFormatAsync(string format) => PostAsync(ServerAccountApi.Settings, "time_format", format);

    /// <summary><c>GET /account/harvest-card</c>; the default card without a session or an answer.</summary>
    public Task<HarvestCardSettings> HarvestCardAsync() => InCardOrder(GetHarvestCard, HarvestCardSettings.Default);

    async Task<HarvestCardSettings> GetHarvestCard(string? sent)
    {
        if (sent is null) return HarvestCardSettings.Default;
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.HarvestCard, sent);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<HarvestCardSettings>() is { } card) return card;
            log.LogWarning("The server answered {Path} with {Status}: the default harvest card", ServerAccountApi.HarvestCard, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): the default harvest card", ServerAccountApi.HarvestCard, e.Message);
        }
        return HarvestCardSettings.Default;
    }

    public Task<Result> SetHarvestCardAsync(HarvestCardSettings? card) => InCardOrder(sent =>
        card is null ? PostAsync(sent, ServerAccountApi.HarvestCard, "reset", "1", announce: false) : PostAsync(sent, ServerAccountApi.HarvestCard, "card", System.Text.Json.JsonSerializer.Serialize(card, CardJson), announce: false), Result.Fail("Store.Oops"));

    /// <summary><c>GET /account/trophy-feed</c>; true (the default) without a session or an answer.</summary>
    public async Task<bool> TrophyFeedAsync()
    {
        if (cookie.Value is null) return true;
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.TrophyFeed);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>() is { } body) return body["post"]?.GetValue<bool>() ?? true;
            log.LogWarning("The server answered {Path} with {Status}: the trophy feed stays on", ServerAccountApi.TrophyFeed, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): the trophy feed stays on", ServerAccountApi.TrophyFeed, e.Message);
        }
        return true;
    }

    public Task<Result> SetTrophyFeedAsync(bool post) => PostAsync(ServerAccountApi.TrophyFeed, "post", post ? "1" : "0", announce: false);

    // the card's saves and reads go to the server one after another
    // the card's saves and reads go to the server one after another in the order they were asked: a change still on its way cannot land after a later Reset, and a read sees every save asked before it.
    // Each carries the session of the moment it was asked and is dropped (answers `stale`) when the holder has another by its turn: a sign-out and a new sign-in never send the old account's edit as the new one.
    readonly object cardLock = new();
    Task cardTail = Task.CompletedTask;

    Task<T> InCardOrder<T>(Func<string?, Task<T>> call, T stale)
    {
        lock (cardLock)
        {
            var (before, asked) = (cardTail, cookie.Value);
            var run = Run();
            cardTail = run;
            return run;

            async Task<T> Run()
            {
                await Task.WhenAny(before);  // however it ended
                return cookie.Value == asked ? await call(asked) : stale;
            }
        }
    }

    static readonly System.Text.Json.JsonSerializerOptions CardJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>A one-field form to the server as the signed-in player; <see cref="Changed"/> after it was accepted (the bar and the pages take the new avatar, units, time zone, date format or time format).</summary>
    Task<Result> PostAsync(string path, string field, string value, bool announce = true) => PostAsync(cookie.Value, path, field, value, announce);

    async Task<Result> PostAsync(string? sent, string path, string field, string value, bool announce = true)
    {
        if (sent is null) return Result.Fail("Store.Oops");
        try
        {
            using var request = cookie.Request(HttpMethod.Post, path, sent);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Content = new FormUrlEncodedContent([KeyValuePair.Create(field, value)]);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                cookie.ForgetSession();  // the avatar, the units, the zone and the date and time formats are in the session read
                if (announce) Changed?.Invoke();
                return Result.Success;
            }
            log.LogWarning("The server refused {Path} ({Status})", path, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", path, e.Message);
        }
        return Result.Fail("Store.Oops");
    }

    /// <summary>The player's avatar and choices; null without a session, or when the server does not answer.</summary>
    internal static async Task<ServerAvatars?> FetchAsync(HttpClient http, ServerCookie cookie, ILogger log)
    {
        if (cookie.Value is null) return null;
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.AvatarChoices);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<ServerAvatars>();
            log.LogWarning("The server answered {Path} with {Status}: no avatars", ServerAccountApi.AvatarChoices, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no avatars", ServerAccountApi.AvatarChoices, e.Message);
        }
        return null;
    }

    public async Task<NameChange?> NameChangeAsync()
    {
        if (cookie.Value is null) return null;
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.Rename);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerNameChange>() is { } n)
                return new(n.Handle, n.CooldownDays, At(n.NextAt), n.Blocked, n.Formerly);
            log.LogWarning("The server answered {Path} with {Status}: no rename state", ServerAccountApi.Rename, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no rename state", ServerAccountApi.Rename, e.Message);
        }
        return null;
    }

    static DateTimeOffset? At(long? unix) => unix is { } s ? DateTimeOffset.FromUnixTimeSeconds(s) : null;

    public async Task<RenameOutcome> RenameAsync(string handle, bool check)
    {
        if (cookie.Value is null) return new("error");
        try
        {
            using var request = cookie.Request(HttpMethod.Post, ServerAccountApi.Rename);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Content = new FormUrlEncodedContent([KeyValuePair.Create("handle", handle), .. check ? [KeyValuePair.Create("check", "1")] : Array.Empty<KeyValuePair<string, string>>()]);
            using var response = await http.SendAsync(request);
            if (response.StatusCode is System.Net.HttpStatusCode.OK or System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.TooManyRequests
                && await response.Content.ReadFromJsonAsync<ServerRename>() is { Status.Length: > 0 } r)
            {
                if (r.Applied) { cookie.ForgetSession(); Changed?.Invoke(); }
                return new(r.Status, At(r.Until), r.Applied, At(r.NextAt));
            }
            log.LogWarning("The server refused {Path} ({Status})", ServerAccountApi.Rename, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", ServerAccountApi.Rename, e.Message);
        }
        return new("error");
    }

    public Task<Recruiting> RecruitingAsync() => mock.RecruitingAsync();
}
