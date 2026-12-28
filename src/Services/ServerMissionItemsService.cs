using Microsoft.Extensions.Logging;

namespace Resurgence.Services;

/// <summary>The items the regular missions ask for (<see cref="ServerCatalogApi.MissionItems"/>) and the ammunition each animal permits (<see cref="ServerCatalogApi.PermittedAmmo"/>) from the community server, for signed-in
/// players. A server that does not answer is null, never the mock's.</summary>
public sealed class ServerMissionItemsService(HttpClient http, ServerCookie cookie, ServerCache<ServerMissionItems> itemsCache, ServerCache<ServerPermittedAmmo> ammoCache, ILogger<ServerMissionItemsService> log) : IMissionItemsService
{
    public async Task<MissionNeeds?> ItemsAsync() =>
        await GetAsync(itemsCache.In(ServerAccountApi.Language), ServerAccountApi.InLanguage(ServerCatalogApi.MissionItems), r => r is { Packs: not null, Missions: not null, Items: not null }, r => r.Until) is { Packs: { } packs, Missions: { } missions, Items: { } items } read
            ? new([.. packs.Select(p => new NeedPack(p.Id, p.Title, p.Missions))], [.. missions.Select(m => new NeedMission(m.Id, m.Title, m.Gms, m.Ems, m.Reserves, [.. m.Objectives.Select(o => new NeedObjective(o.Id, o.Title, [.. o.Needs.Select(n => new Need(n.Kind, n.Ids))], o.Reserves ?? [], o.Species,
                      o.Animals is { } named ? [.. named.Select(a => new AnimalMention(a.At, a.Length, a.Species))] : null, o.Unnamed))], m.Until, m.Solo))],
                  [.. items.Select(i => new NeedItem(i.Id, i.Name, i.Variant, i.Kind, i.Ems, i.Gms, i.Buyable, i.Unlimited, i.Group))],
                  [.. (read.Species ?? []).Select(a => new AnimalStats(a.Id, a.Name, a.Min, a.Max, a.Taxidermy))])
            : null;

    public async Task<PermittedAmmo?> AmmoAsync() =>
        await GetAsync(ammoCache.In(ServerAccountApi.Language), ServerAccountApi.InLanguage(ServerCatalogApi.PermittedAmmo), r => r is { Ammo: not null, Species: not null }, null) is { Ammo: { } ammo, Species: { } species } read
            ? new([.. ammo.Select(a => new AmmoItem(a.Id, a.Name, a.Variant, a.Category ?? "", a.CategoryName ?? ""))], [.. species.Select(Row)], read.Event is { } e ? [.. e.Species.Select(Row)] : null, read.Event?.Title,
                  [.. (read.Reserves ?? []).Select(r => new AmmoReserve(r.Id, r.Name, r.Species))])
            : null;

    static AmmoSpecies Row(ServerAmmoSpecies s) => new(s.Id, s.Name, s.Ammo);

    // the replies do not depend on the player: one per language for everyone, kept as the store's (ServerCache) and, for the prices, until the earliest sale on them ends.
    // They are for signed-in players, and a held one is served without asking the server, so the session is checked first: an expired one is dropped and gets nothing
    async Task<T?> GetAsync<T>(ServerCache<T> cache, string path, Func<T, bool> complete, Func<T, DateTimeOffset?>? until) where T : class
    {
        if (cookie.Value is not { } sent) return null;
        if (cache.Get(DateTime.UtcNow) is not null && !await SessionHeldAsync(sent)) return null;
        return (await cache.ReadAsync(http, cookie.Host, path, complete, log, sent, until, clientIp: cookie.ClientIp)).Value;
    }

    // a server that cannot be asked does not end the session (and a held reply holds nothing private)
    async Task<bool> SessionHeldAsync(string sent)
    {
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerSessionApi.Me, sent);
            using var response = await http.SendAsync(request);
            cookie.Refused(response, sent);
            return response.StatusCode != System.Net.HttpStatusCode.Unauthorized;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): the held reply is shown", ServerSessionApi.Me, e.Message);
            return true;
        }
    }
}
