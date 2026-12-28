using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Resurgence.Services.Mocks;

namespace Resurgence.Services;

/// <summary>The profile of a player of the community server: the header from <c>GET /hunters/&lt;handle&gt;</c>, and the tabs in <see cref="Tabs"/>. A handle the server
/// does not know, or an answer that fails, is no profile (the page is "Page not found"), never a hunter of the mock pages.</summary>
/// <param name="http">Base address is the server, <c>UseCookies</c> off.</param>
/// <param name="zips">The same for the gallery zip alone, with <see cref="ServerProfileService.ZipTimeout"/>.</param>
public sealed class ServerProfileService(HttpClient http, HttpClient zips, ServerCookie cookie, ISessionService sessions, MockProfileService mock,
    ILogger<ServerProfileService> log, IFriendsService? friends = null) : IProfileService
{
    /// <summary>The timeout of the gallery zip's client. The server makes the whole file before it answers and may wait 30 s for its turn to read a picture, so this is far longer
    /// than the 5 s of the other calls. It ends when the answer starts: reading the file is not in it (the page bounds that).</summary>
    public static readonly TimeSpan ZipTimeout = TimeSpan.FromMinutes(2);
    /// <summary>The profile tabs that have a server source (the keys of <c>HunterProfile</c>'s tabs, and <c>expedition</c>, <c>score</c> and <c>antler</c>
    /// for the hunt and score sheet pages). A tab left out of this set stays hidden on the live site; today every tab has a source.</summary>
    public static readonly IReadOnlySet<string> Tabs = new HashSet<string> { "skills", "statistics", "trophies", "dogs", "friends", "achievements", "ranks", "gallery", "expedition", "score", "antler" };

    DateTimeOffset pausedUntil;

    public bool ReadsPaused => DateTimeOffset.UtcNow < pausedUntil;

    /// <summary>Sends the request; a 429 (the server's, or the client's own pause) is remembered for the time it names.</summary>
    async Task<HttpResponseMessage> Send(HttpRequestMessage request)
    {
        var response = await http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.TooManyRequests) pausedUntil = DateTimeOffset.UtcNow + (response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
        return response;
    }

    public async Task<Profile?> ProfileAsync(string handle)
    {
        var path = $"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}";
        try
        {
            using var request = cookie.Request(HttpMethod.Get, path);
            using var response = await Send(request);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerProfile>() is { } h)
            {
                var own = (await sessions.CurrentAsync())?.Handle is { } me && string.Equals(me, h.Handle, StringComparison.OrdinalIgnoreCase);
                // whether the signed-in player is a friend of this hunter, or has asked it to be (the header's request button)
                var (friend, pending) = !own && cookie.Value is not null && friends is not null
                    ? ((await friends.FriendsAsync()).Any(f => string.Equals(f.Handle, h.Handle, StringComparison.OrdinalIgnoreCase)), (await friends.PendingAsync()).Contains(h.Handle, StringComparer.OrdinalIgnoreCase))
                    : (false, false);
                return new(h.Handle, h.Hunterscore, h.Rank, h.Membership ?? "", Online: false, own, friend, pending, Tabs: Tabs, Avatar: Avatars.Slot(h.Avatar),
                    Background: Path.GetFileNameWithoutExtension(h.Background) is { Length: > 0 } background ? background : null,
                    Ribbon: Path.GetFileNameWithoutExtension(h.Ribbon) is { Length: > 0 } ribbon ? ribbon : null);
            }
            log.LogWarning("The server answered {Path} with {Status}: no profile", ServerSessionApi.Hunters, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no profile", ServerSessionApi.Hunters, e.Message);
        }
        return null;
    }

    /// <summary><c>GET /hunters/&lt;handle&gt;/ranks</c>: for "overview" the hunterscore and the three categories as bars of what the rows add up to (each row counts to the cap), else
    /// the rows of the kind (animals, weapons or collectables) in the server's order (the tab sorts them by the name shown), each with its whole count as level and its count up to the cap as the way to the cap (the bar fills at the cap, the number does not stop there). A failed answer is no bars.</summary>
    public async Task<IReadOnlyList<RankBar>> RanksAsync(string handle, string kind)
    {
        if (await GetRanksAsync(handle) is not { } r) return [];
        RankBar Bar(string name, IEnumerable<ServerRank> rows) => new(name, 0, Count(rows.Sum(x => Math.Min(x.Value, r.Cap))), Count(rows.Count() * r.Cap));
        if (kind != "overview")
            return [.. r.Ranks.Where(x => x.Category == kind)
                .Select(x => new RankBar(x.Name, Math.Max(0, x.Value), Count(Math.Min(x.Value, r.Cap)), Count(r.Cap), x.Id))];
        return [Bar("Hunter Score", r.Ranks), Bar("Animals", r.Ranks.Where(x => x.Category == "animals")),
                Bar("Weapons", r.Ranks.Where(x => x.Category == "weapons")), Bar("Collectables", r.Ranks.Where(x => x.Category == "collectables"))];
    }

    static int Count(long n) => (int)Math.Clamp(n, 0, int.MaxValue);

    async Task<ServerRanks?> GetRanksAsync(string handle)
    {
        var path = $"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.RanksSuffix}";
        try
        {
            using var request = cookie.Request(HttpMethod.Get, path);
            using var response = await Send(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerRanks>() is { Ranks: not null, Milestones: not null } r) return r;
            log.LogWarning("The server answered {Path} with {Status}: no ranks", ServerSessionApi.Hunters + "/<handle>" + ServerSessionApi.RanksSuffix, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no ranks", ServerSessionApi.Hunters + "/<handle>" + ServerSessionApi.RanksSuffix, e.Message);
        }
        return null;
    }
    /// <summary><c>GET /hunters/&lt;handle&gt;/achievements</c>: the categories' progress, the number unlocked and the latest. A failed answer is an empty summary.</summary>
    public async Task<AchievementSummary> AchievementSummaryAsync(string handle)
    {
        var path = $"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.AchievementsSuffix}";
        try
        {
            using var request = cookie.Request(HttpMethod.Get, path);
            using var response = await Send(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerAchievements>() is { } a)
                return new([.. (a.Categories ?? []).Select(c => new RankBar(c.Name, c.Level, c.Done, c.Total))], a.Unlocked,
                    [.. (a.Recent ?? []).Select(r => new Achievement(r.Title, r.Description, DateOnly.TryParseExact(r.Date, "yyyy-MM-dd", out var d) ? d : default))]);
            log.LogWarning("The server answered {Path} with {Status}: no achievements", path, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no achievements", path, e.Message);
        }
        return new([], 0, []);
    }
    /// <summary>The milestones of a kind (animals, weapons, exploration or day-mission) from <c>GET /hunters/&lt;handle&gt;/ranks</c>: the steps reached of each row's thresholds. A failed answer is none.</summary>
    public async Task<IReadOnlyList<Milestone>> MilestonesAsync(string handle, string kind) => await GetRanksAsync(handle) is { } r
        ? [.. r.Milestones.Where(m => m.Category == kind).Select(m => new Milestone(m.Title, m.Steps.Count(s => m.Value >= s), [.. m.Steps.Select(Count)], Count(m.Value), m.Icon, m.StepTitle ?? "", m.StepText ?? ""))]
        : [];
    /// <summary><c>GET /hunters/&lt;handle&gt;/challenges</c>: every challenge of the server's list, each with whether the hunter completed it and the completion day (none when not done or the row has no date). A failed answer is none, never the mock's.</summary>
    public async Task<IReadOnlyList<Challenge>> ChallengesAsync(string handle) =>
        await GetAsync<ServerChallenges>($"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.ChallengesSuffix}", "challenges") is { Rows: not null } c
            ? [.. c.Rows.Select(r => new Challenge(r.Title, r.Description, DateOnly.TryParseExact(r.Date, "yyyy-MM-dd", out var d) ? d : null, r.Done))]
            : [];
    /// <summary><c>GET /hunters/&lt;handle&gt;/skills</c>: the species with their spotting and tracking rings, or the weapons grouped by their category with a shooting ring. A failed answer is no skills.</summary>
    public async Task<IReadOnlyList<Skill>> SkillsAsync(string handle, string kind)
    {
        var path = $"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.SkillsSuffix}";
        try
        {
            using var request = cookie.Request(HttpMethod.Get, path);
            using var response = await Send(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerSkills>() is { } s)
                return kind == "weapons"
                    ? [.. (s.Weapons ?? []).Select(w => new Skill(w.Name, w.Group, [Ring("Shooting", w.Value)], null, w.Id, w.Variation, w.Finishes))]
                    : [.. (s.Species ?? []).Select(x => new Skill(x.Name, null, [Ring("Spotting", x.Spotting), Ring("Tracking", x.Tracking ?? 1)], x.Image))];
            log.LogWarning("The server answered {Path} with {Status}: no skills", path, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no skills", path, e.Message);
        }
        return [];
    }

    /// <summary>A skill number (level plus the fraction of its span) as a ring: its level and the percent of the span done.</summary>
    static SkillRing Ring(string label, double value) => new(label, (int)value, (int)Math.Floor(Math.Round((value - Math.Floor(value)) * 100, 6)));
    /// <summary>The lifetime statistics from <c>GET /hunters/&lt;handle&gt;/statistics</c> (JSON of <see cref="Totals"/>); empty ones when the server does not answer.</summary>
    public async Task<Totals> TotalsAsync(string handle)
    {
        var path = $"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}/statistics?collectables=1";
        try
        {
            using var request = cookie.Request(HttpMethod.Get, path);
            using var response = await Send(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<Totals>() is { Weapons: not null, Animals: not null, Collectables: not null } totals) return totals;
            log.LogWarning("The server answered {Path} with {Status}: empty statistics", ServerSessionApi.Hunters + "/<handle>/statistics", (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): empty statistics", ServerSessionApi.Hunters + "/<handle>/statistics", e.Message);
        }
        return new([], [], [], 0, 0);
    }
    /// <summary><c>GET /hunters/&lt;handle&gt;/score/&lt;kill&gt;</c>: the score sheet of a kill (the server decides its kind, score or antler), or for <paramref name="kind"/> antler <c>GET /hunters/&lt;handle&gt;/antler/&lt;id&gt;</c>: the short sheet of a shed antler;
    /// null when there is none or the server does not answer.</summary>
    public async Task<ScoreSheet?> SheetAsync(string handle, string kind, long id) =>
        kind == "antler" ? await GetAsync<ServerAntler>($"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.AntlerSuffix}/{id}", "shed antler sheet") is { } a
            ? new("shed", a.Species, [], [], [], [], "", false, "", 0, "", "", "", "", 0, "", 0, 0, "", 0, Utc(a.Ts), a.ExpeditionId, a.Score, null, Define: a.Define, Double: a.Double)
            : null
        : await GetAsync<ServerSheet>($"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.ScoreSuffix}/{id}", "score sheet") is { } s
            ? new(s.Worked?.Kind ?? s.Kind, s.Species, s.Worked?.Facts ?? s.Facts ?? [], s.Worked?.Rows ?? s.Rows ?? [], [.. (s.Worked?.Abnormal ?? s.Abnormal ?? []).Select(a => (a.Right, a.Left))], s.Worked?.Sums ?? s.Sums ?? [], s.Weapon, s.Scope, s.Ammo, s.DistanceM, s.State, s.BodyPart, s.Stance, s.Platform,
                s.WeightKg, s.Type, s.WoundTime, s.Integrity, s.ShotLocation, s.Shots, Utc(s.When), s.ExpeditionId, s.Score, s.HarvestValue, s.Gender ?? "", s.Reserve, s.Hits ?? [], s.Photo, s.ShotRows ?? [], s.Sponsors ?? [], s.Ethical ?? true, s.HasScore ?? true, s.IntegrityExact, s.Texture ?? "", (s.Worked?.Crown ?? s.Crown) is { } crown ? [.. crown.Select(a => (a.Right, a.Left))] : null, Carcass: s.Carcass)
            : null;
    /// <summary><c>GET /hunters/&lt;handle&gt;/gallery?page=n&amp;lang=</c> (the interface's language: the texts of the harvest card links): one page of 24 photos, each with the full picture's address. A failed answer is an empty page.</summary>
    public async Task<Page<Photo>> GalleryAsync(string handle, int page)
    {
        var path = $"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.GallerySuffix}?page={page}&lang={Uri.EscapeDataString(System.Globalization.CultureInfo.CurrentUICulture.Name)}";
        try
        {
            using var request = cookie.Request(HttpMethod.Get, path);
            using var response = await Send(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerGalleryPage>() is { } g)
                return new([.. (g.Rows ?? []).Select(r => new Photo(r.Id, r.Animal, !r.Imported && double.TryParse(r.Label, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var score) && double.IsFinite(score) && score >= 0 ? score : 0, r.Url, r.Thumbnail, r.Kill, r.Share, r.Hunter, r.Imported ? new ImportedPhoto(r.Reserve ?? "", r.Date ?? "") : null, r.CardShare,
                    r.Taken is { } taken ? DateTimeOffset.FromUnixTimeSeconds(taken).UtcDateTime : null, r.X, r.Y, r.DetailsShared))], g.Page, g.Pages, g.Total);
            log.LogWarning("The server answered {Path} with {Status}: no photos", path, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no photos", path, e.Message);
        }
        return new([], 1, 1);
    }
    /// <summary><c>POST /account/gallery/delete</c> as the signed-in player: a photo of their own gallery. Fails without a session or for a photo that is not theirs.</summary>
    public Task<Result> DeleteGalleryImageAsync(long id) => PostGalleryAsync(ServerAccountApi.GalleryDelete, "id", id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary><c>POST /account/settings</c> (<c>photo_details</c>) as the signed-in player. Fails without a session.</summary>
    public Task<Result> SetPhotoDetailsAsync(bool shared) => PostGalleryAsync(ServerAccountApi.Settings, "photo_details", shared ? "1" : "0");

    async Task<Result> PostGalleryAsync(string path, string field, string value)
    {
        if (cookie.Value is null) return Result.Fail("Mis.Failed");
        try
        {
            using var request = cookie.Request(HttpMethod.Post, path);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Content = new FormUrlEncodedContent([KeyValuePair.Create(field, value)]);
            using var response = await Send(request);
            if (response.IsSuccessStatusCode) return Result.Success;
            log.LogWarning("The server refused {Path} ({Status})", path, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", path, e.Message);
        }
        return Result.Fail("Mis.Failed");
    }
    /// <summary><c>POST /account/harvests/&lt;kill&gt;/taxidermize</c> as the signed-in player (<see cref="ServerAccountApi.Harvests"/>): the server's refusals are told plainly (a wallet too low, bought already, too late).</summary>
    public async Task<Result<TaxidermyDone>> TaxidermizeAsync(long killId, string product, string currency)
    {
        if (cookie.Value is null) return Result<TaxidermyDone>.Fail("Taxidermy.Failed");
        var path = $"{ServerAccountApi.Harvests}/{killId}{ServerAccountApi.TaxidermizeSuffix}";
        try
        {
            using var request = cookie.Request(HttpMethod.Post, path);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Content = JsonContent.Create(new { product, currency });
            using var response = await Send(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerTaxidermized>() is { } d) return Result<TaxidermyDone>.Success(new(d.Done, d.Ems, d.Gms));
            log.LogWarning("The server refused {Path} ({Status})", path, (int)response.StatusCode);
            return Result<TaxidermyDone>.Fail(response.StatusCode switch
            {
                HttpStatusCode.PaymentRequired => currency == "gms" ? "Taxidermy.NotEnoughGms" : "Taxidermy.NotEnoughEms",
                HttpStatusCode.Conflict => "Taxidermy.Already",
                HttpStatusCode.Gone => "Taxidermy.TooLate",
                _ => "Taxidermy.Failed",
            });
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", path, e.Message);
        }
        return Result<TaxidermyDone>.Fail("Taxidermy.Failed");
    }
    /// <summary><c>GET /account/gallery/zip</c> as the signed-in player: their own gallery as a zip. Fails with <c>Prof.GalleryBusy</c> when the server makes too many, else <c>Mis.Failed</c> (the handle is not asked: only the own gallery is downloaded).</summary>
    public async Task<Result<Stream>> GalleryZipAsync(string handle)
    {
        if (cookie.Value is null) return Result<Stream>.Fail("Mis.Failed");
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.GalleryZip);
            var response = await zips.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);  // not Send: a busy zip pauses no page's reads
            // the file is not taken into memory: the caller reads it as it arrives, and disposing the stream ends the request
            if (response.IsSuccessStatusCode) return Result<Stream>.Success(await response.Content.ReadAsStreamAsync());
            response.Dispose();
            if (response.StatusCode == HttpStatusCode.TooManyRequests) return Result<Stream>.Fail("Prof.GalleryBusy");
            log.LogWarning("The server answered {Path} with {Status}: no gallery file", ServerAccountApi.GalleryZip, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no gallery file", ServerAccountApi.GalleryZip, e.Message);
        }
        return Result<Stream>.Fail("Mis.Failed");
    }
    /// <summary><c>GET /hunters/&lt;handle&gt;/trophies?page=n</c>: one page of 24. A failed answer is an empty page.</summary>
    public async Task<Page<Trophy>> TrophiesAsync(string handle, int page)
    {
        var path = $"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.TrophiesSuffix}?page={page}";
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.InLanguage(path));
            using var response = await Send(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerTrophies>() is { } t)
                return new([.. (t.Rows ?? []).Select(r => new Trophy(r.Name, DateOnly.TryParse(r.Date, out var day) ? day : default, r.CompetitionId, r.Competition, r.Image))], t.Page, t.Pages, t.Total);
            log.LogWarning("The server answered {Path} with {Status}: no trophies", path, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no trophies", path, e.Message);
        }
        return new([], 1, 1);
    }
    /// <summary><c>GET /hunters/&lt;handle&gt;/dogs</c>: each owned dog with its level and skills. A failed answer is no dogs.</summary>
    public async Task<IReadOnlyList<Dog>> DogsAsync(string handle)
    {
        var path = $"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.DogsSuffix}";
        try
        {
            using var request = cookie.Request(HttpMethod.Get, path);
            using var response = await Send(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerDogs>() is { } d)
                return [.. (d.Dogs ?? []).Select(x => new Dog(x.Id, x.Name, x.Type, x.Variation, x.Level, x.Percent, [.. (x.Skills ?? []).Select(s => new DogSkill(s.Skill, s.Title, s.Type, s.Level))], x.Ribbons))];
            log.LogWarning("The server answered {Path} with {Status}: no dogs", path, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no dogs", path, e.Message);
        }
        return [];
    }
    /// <summary><c>GET /hunters/&lt;handle&gt;/friends?page=n</c>: one page of 20. A failed answer is an empty page.</summary>
    public async Task<Page<ProfileFriend>> FriendsAsync(string handle, int page)
    {
        var path = $"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.FriendsSuffix}?page={page}";
        try
        {
            using var request = cookie.Request(HttpMethod.Get, path);
            using var response = await Send(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerFriendsPage>() is { } f)
                return new([.. (f.Rows ?? []).Select(r => new ProfileFriend(r.Handle, r.Hunterscore, Avatars.Slot(r.Avatar)))], f.Page, f.Pages, f.Total);
            log.LogWarning("The server answered {Path} with {Status}: no friends", path, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no friends", path, e.Message);
        }
        return new([], 1, 1);
    }
    /// <summary><c>GET /hunters/&lt;handle&gt;/hunts/&lt;id|latest&gt;</c>: a hunt with its statistics and kills; null when the server does not know it or does not answer. A hunt that is open (no end) has the statistics of its events so far, <c>Seconds</c> the time since it started and no distance.</summary>
    public async Task<Expedition?> ExpeditionAsync(string handle, long? id) =>
        await GetAsync<ServerHunt>($"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.HuntsSuffix}/{(id?.ToString() ?? "latest")}", "hunt") is { } h
            ? new(h.Id, h.Reserve, h.Lodge, Utc(h.Start), h.End is { } end ? Utc(end) : null, h.Weapons ?? [], h.Animals ?? [],
                [.. (h.Collectables ?? []).Select(p => new Pickup(p.Name, p.Score, Utc(p.Ts)))],
                [.. (h.Achievements ?? []).Select(a => new Achievement(a.Title, a.Description, DateOnly.FromDateTime(Utc(h.End ?? h.Start)), a.Icon, a.Value))],
                h.DistanceKm, (int)Math.Clamp(h.Seconds, 0, int.MaxValue), [.. (h.Antlers ?? []).Select(a => new ShedAntler(a.Species, a.Double, a.Score, a.Define, a.Ts > 0 ? Utc(a.Ts) : null, a.Id))],
                [.. (h.Kills ?? []).Select(k => new Kill(k.Id, k.Species, k.Weapon, k.Ammo, k.DistanceM, k.Score, k.WeightKg, Utc(k.When), k.Taxidermy is { } t ? new(t.End.ToUniversalTime(), t.Ems, t.Gms, t.Skull, t.Done) : null, k.Sheet, k.HarvestValue, k.Shots, k.WeaponsUsed, k.Define, k.Gender, k.Texture, k.ScoreType, k.SpeciesId, k.Organs, k.Carcass))], h.LodgeUnknown, h.CollectableTypes, h.HarvestGm)
            : null;
    /// <summary><c>GET /hunters/&lt;handle&gt;/hunts?page=n</c>: one page of 40. A failed answer is an empty page.</summary>
    public async Task<Page<HistoryRow>> HistoryAsync(string handle, int page) =>
        await GetAsync<ServerHunts>($"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.HuntsSuffix}?page={page}", "hunts") is { } h
            ? new([.. (h.Rows ?? []).Select(r => new HistoryRow(r.Id, Utc(r.Start), (int)Math.Clamp(r.Seconds, 0, int.MaxValue), r.Reserve, r.Lodge, r.Collectables, r.Kills, r.LodgeUnknown))], h.Page, h.Pages, h.Total)
            : new([], 1, 1);

    static DateTime Utc(long seconds) => DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(seconds, -62135596800, 253402300799)).UtcDateTime;

    /// <summary>One answer of the server as its JSON, null when it is not a 200 with a body or does not come; the reason is logged.</summary>
    async Task<T?> GetAsync<T>(string path, string what) where T : class
    {
        try
        {
            using var request = cookie.Request(HttpMethod.Get, path);
            using var response = await Send(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<T>() is { } body) return body;
            log.LogWarning("The server answered {Path} with {Status}: no {What}", path, (int)response.StatusCode, what);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no {What}", path, e.Message, what);
        }
        return null;
    }
    /// <summary><c>GET /hunters/&lt;handle&gt;/best?season=&lt;n&gt;</c>: the best score of each species in the season (0, all time). No rows, a season the server does not have, or a failed answer is "empty".</summary>
    public async Task<PersonalBest> BestAsync(string handle, int season) =>
        await GetAsync<ServerBest>($"{ServerSessionApi.Hunters}/{Uri.EscapeDataString(handle)}{ServerSessionApi.BestSuffix}?season={season}", "personal bests") is { Rows.Length: > 0 } b
            ? new("done", [.. b.Rows.Select(r => new BestRow(r.Species, r.Score, r.Range, r.Weapon, Utc(r.Ts), r.Kill))])
            : new("empty", []);
    public Task<Progress> ProgressAsync() => mock.ProgressAsync();
    public Task<int> ExpeditionCountAsync() => mock.ExpeditionCountAsync();
}
