using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace Resurgence.Services;

/// <summary>The community server's competitions (<see cref="ServerCompetitionsApi"/>): every kill that fits a competition counts by itself, so there is no sign-up, no attempts, no history and no league
/// (<see cref="Automatic"/>; those members are empty and joining fails). Without a session or an answer the lists are empty and a competition is not found. The server's English status words
/// are those of the mock, plus <c>Upcoming</c>.</summary>
/// <param name="http">Base address is the server, <c>UseCookies</c> off.</param>
public sealed class ServerCompetitionsService(HttpClient http, ServerCookie cookie, ILogger<ServerCompetitionsService> log) : ICompetitionsService
{
    const int PreviousPageSize = 10;
    static readonly TimeSpan Same = TimeSpan.FromSeconds(3);

    // the details and the leaderboard of one page are one read: the page asks for both
    (long Id, int Page, DateTime At, Task<ServerCompetition?> Read)? last;

    public bool Automatic => true;

    public Task<IReadOnlyList<Enrolled>> EnrolledAsync() => Task.FromResult<IReadOnlyList<Enrolled>>([]);

    public Task<IReadOnlyList<Species>> SpeciesAsync() => Task.FromResult<IReadOnlyList<Species>>([]);

    /// <summary>The running ones, then the upcoming ones (the soonest first).</summary>
    public async Task<IReadOnlyList<Competition>> UpcomingAsync(int? species)
    {
        var all = await ListAsync();
        return [.. all.Where(c => c.State == "running").Concat(all.Where(c => c.State == "upcoming").OrderBy(c => c.From)).Select(c => Map(c))];
    }

    public async Task<Page<Competition>> PreviousAsync(int page)
    {
        var ended = (await ListAsync()).Where(c => c.State == "ended").ToList();
        var pages = Math.Max(1, (ended.Count + PreviousPageSize - 1) / PreviousPageSize);
        page = Math.Clamp(page, 1, pages);
        return new([.. ended.Skip((page - 1) * PreviousPageSize).Take(PreviousPageSize).Select(c => Map(c))], page, pages, ended.Count);
    }

    public async Task<CompetitionDetails?> DetailsAsync(long id)
    {
        if (await ReadAsync(id, 1) is not { } c) return null;
        var m = Map(c, CompetitionValue.Formatter(c.Rule.Metric, Shown(c)));
        return new(m, false, "", m.Own?.Rank, "", 0, 0, [.. (c.Prizes ?? []).OrderBy(p => p.Place).Select(p => new Prize(p.Em, p.Gm, p.Trophy is { Length: > 0 }, p.Trophy is { Length: > 0 } ? p.Trophy : null, p.Place))], "", "", "", "", "", "", "",
            c.Podium is { } podium ? CompetitionValue.Formatter(c.Rule.Metric, Shown(c))(podium) : null);
    }

    public async Task<Page<Participant>> ParticipantsAsync(long id, int page)
    {
        if (await ReadAsync(id, Math.Max(1, page)) is not { } c) return new([], 1, 1);
        var format = CompetitionValue.Formatter(c.Rule.Metric, Shown(c));
        return new([.. (c.Rows ?? []).Select(r => new Participant(r.Rank, r.Handle, format(r.Value), Avatars.Slot(r.Avatar), r.Kill, r.Ts > 0 ? DateTimeOffset.FromUnixTimeSeconds(r.Ts) : null))], c.Page, Math.Max(1, c.Pages), c.Total);
    }

    public Task<IReadOnlyList<HistoryMonth>> HistoryAsync(long id) => Task.FromResult<IReadOnlyList<HistoryMonth>>([]);

    public Task<Result> JoinAsync(long id) => Task.FromResult(Result.Fail("Comp.Failed"));

    public Task<Result> LeaveAsync(long id) => Task.FromResult(Result.Fail("Comp.Failed"));

    public Task<IReadOnlyList<Competition>> LeagueAsync() => Task.FromResult<IReadOnlyList<Competition>>([]);

    public Task<IReadOnlyList<Enrolled>> LeagueEnrolledAsync() => Task.FromResult<IReadOnlyList<Enrolled>>([]);

    public Task<IReadOnlyList<Ranked>> LeagueBoardAsync(bool season) => Task.FromResult<IReadOnlyList<Ranked>>([]);

    static DateTime At(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;

    /// <summary>The values of one read that are on a page together: its rows and the player's own.</summary>
    static IEnumerable<double> Shown(ServerCompetition c) => (c.Rows ?? []).Select(r => r.Value).Concat(c.Own is { } o ? [o.Value] : []).Concat(c.Podium is { } podium ? [podium] : []);

    static Competition Map(ServerCompetition c, Func<double, string>? format = null)
    {
        format ??= v => CompetitionValue.Format(c.Rule.Metric, v);
        var r = c.Rule;
        static RuleItem[] Items(ServerNamed[]? n) => [.. (n ?? []).Select(x => new RuleItem(x.Id, x.Name))];
        static string[] Weapons(ServerCompetitionWeapon[]? w) => [.. (w ?? []).Select(x => x.Category ?? x.Name ?? "")];
        var rule = new CompetitionRule(r.Species, r.ClientSpecies, r.SpeciesName ?? "", Items(r.Coats), r.Gender, Items(r.Reserves), Weapons(r.Weapons?.Include), Weapons(r.Weapons?.Exclude), r.Metric, r.Order == "lowest", r.Pick?.Sum ?? 1);
        return new(c.Id, c.Name, r.Metric == "score" ? "board" : "weight", [rule.SpeciesName], "", null, 0, At(c.From), At(c.Until),
            c.State switch { "running" => "Started", "ended" => "Finished", _ => "Upcoming" }, false,
            Rule: rule, Own: c.Own is { } o ? new Standing(o.Rank, format(o.Value), o.Row) : null);
    }

    async Task<ServerCompetition[]> ListAsync()
    {
        if (cookie.Value is not { } sent) return [];
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.InLanguage(ServerCompetitionsApi.List), sent);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode) return (await response.Content.ReadFromJsonAsync<ServerCompetitionList>())?.Competitions ?? [];
            log.LogWarning("The server answered {Path} with {Status}: no competitions", ServerCompetitionsApi.List, (int)response.StatusCode);
            cookie.Refused(response, sent);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no competitions", ServerCompetitionsApi.List, e.Message);
        }
        return [];
    }

    Task<ServerCompetition?> ReadAsync(long id, int page)
    {
        if (last is { } l && l.Id == id && l.Page == page && DateTime.UtcNow - l.At < Same) return l.Read;
        var read = Read(id, page);
        last = (id, page, DateTime.UtcNow, read);
        return read;
    }

    async Task<ServerCompetition?> Read(long id, int page)
    {
        if (cookie.Value is not { } sent) return null;
        var path = ServerCompetitionsApi.One(id, page);
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.InLanguage(path), sent);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<ServerCompetition>();
            log.LogWarning("The server answered {Path} with {Status}: no competition", path, (int)response.StatusCode);
            cookie.Refused(response, sent);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no competition", path, e.Message);
        }
        return null;
    }
}
