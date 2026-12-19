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
    (int Id, int Page, DateTime At, Task<ServerCompetition?> Read)? last;

    public bool Automatic => true;

    public Task<IReadOnlyList<Enrolled>> EnrolledAsync() => Task.FromResult<IReadOnlyList<Enrolled>>([]);

    public Task<IReadOnlyList<Species>> SpeciesAsync() => Task.FromResult<IReadOnlyList<Species>>([]);

    /// <summary>The running ones, then the upcoming ones (the soonest first).</summary>
    public async Task<IReadOnlyList<Competition>> UpcomingAsync(int? species)
    {
        var all = await ListAsync();
        return [.. all.Where(c => c.State == "running").Concat(all.Where(c => c.State == "upcoming").OrderBy(c => c.From)).Select(Map)];
    }

    public async Task<Page<Competition>> PreviousAsync(int page)
    {
        var ended = (await ListAsync()).Where(c => c.State == "ended").ToList();
        var pages = Math.Max(1, (ended.Count + PreviousPageSize - 1) / PreviousPageSize);
        page = Math.Clamp(page, 1, pages);
        return new([.. ended.Skip((page - 1) * PreviousPageSize).Take(PreviousPageSize).Select(Map)], page, pages, ended.Count);
    }

    public async Task<CompetitionDetails?> DetailsAsync(int id)
    {
        if (await ReadAsync(id, 1) is not { } c) return null;
        var m = Map(c);
        return new(m, false, "", m.Own?.Rank, m.Own?.Value ?? "", 0, 0, [.. (c.Prizes ?? []).OrderBy(p => p.Place).Select(p => new Prize(p.Em, p.Gm, p.Trophy is { Length: > 0 }, p.Trophy is { Length: > 0 } ? p.Trophy : null))], "", "", "", "", "", "", "");
    }

    public async Task<Page<Participant>> ParticipantsAsync(int id, int page)
    {
        if (await ReadAsync(id, Math.Max(1, page)) is not { } c) return new([], 1, 1);
        return new([.. (c.Rows ?? []).Select(r => new Participant(r.Rank, r.Handle, CompetitionValue.Format(c.Rule.Metric, r.Value), Avatars.Slot(r.Avatar), r.Kill, r.Ts > 0 ? DateTimeOffset.FromUnixTimeSeconds(r.Ts) : null))], c.Page, Math.Max(1, c.Pages), c.Total);
    }

    public Task<IReadOnlyList<HistoryMonth>> HistoryAsync(int id) => Task.FromResult<IReadOnlyList<HistoryMonth>>([]);

    public Task<Result> JoinAsync(int id) => Task.FromResult(Result.Fail("Comp.Failed"));

    public Task<Result> LeaveAsync(int id) => Task.FromResult(Result.Fail("Comp.Failed"));

    public Task<IReadOnlyList<Competition>> LeagueAsync() => Task.FromResult<IReadOnlyList<Competition>>([]);

    public Task<IReadOnlyList<Enrolled>> LeagueEnrolledAsync() => Task.FromResult<IReadOnlyList<Enrolled>>([]);

    public Task<IReadOnlyList<Ranked>> LeagueBoardAsync(bool season) => Task.FromResult<IReadOnlyList<Ranked>>([]);

    static DateTime At(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;

    static Competition Map(ServerCompetition c)
    {
        var r = c.Rule;
        static string[] Names(ServerNamed[]? n) => [.. (n ?? []).Select(x => x.Name)];
        static string[] Weapons(ServerCompetitionWeapon[]? w) => [.. (w ?? []).Select(x => x.Category ?? x.Name ?? "")];
        var rule = new CompetitionRule(r.Species, r.SpeciesName ?? "", Names(r.Coats), r.Gender, Names(r.Reserves), Weapons(r.Weapons?.Include), Weapons(r.Weapons?.Exclude), r.Metric, r.Order == "lowest", r.Pick?.Sum ?? 1);
        return new(c.Id, c.Name, r.Metric == "score" ? "board" : "weight", [rule.SpeciesName], "", null, 0, At(c.From), At(c.Until),
            c.State switch { "running" => "Started", "ended" => "Finished", _ => "Upcoming" }, false,
            Rule: rule, Own: c.Own is { } o ? new Standing(o.Rank, CompetitionValue.Format(r.Metric, o.Value)) : null);
    }

    async Task<ServerCompetition[]> ListAsync()
    {
        if (cookie.Value is not { } sent) return [];
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerCompetitionsApi.List, sent);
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

    Task<ServerCompetition?> ReadAsync(int id, int page)
    {
        if (last is { } l && l.Id == id && l.Page == page && DateTime.UtcNow - l.At < Same) return l.Read;
        var read = Read(id, page);
        last = (id, page, DateTime.UtcNow, read);
        return read;
    }

    async Task<ServerCompetition?> Read(int id, int page)
    {
        if (cookie.Value is not { } sent) return null;
        var path = ServerCompetitionsApi.One(id, page);
        try
        {
            using var request = cookie.Request(HttpMethod.Get, path, sent);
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
