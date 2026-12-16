// Species only a patched client knows (facts `client_species`, <see cref="Facts.Variant"/>): the launcher's report of the game it started, what the connect adds for a game that has them, and what stays out of every other reply.
using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The launch each account's launcher last reported a game with the client-side species (`POST /auth/species_content`): the game of that launch only, never of a later one. In memory: a restart forgets it, and the
    /// game's next start reports again; until then the answers are the ones of a game without them.</summary>
    readonly ConcurrentDictionary<long, string> speciesContent = new();

    /// <summary>The launcher says whether the game it started for the launch of <paramref name="session"/> (a token of <paramref name="account"/> from the launch URL) has the client-side species: `ok` records the launch, anything else forgets it.
    /// False for a token that is not the account's or has no launch.</summary>
    public bool SetSpeciesContent(long account, string session, bool ok)
    {
        if (Store.ResolveToken(session) != account || Store.LaunchOf(session) is not { } launch)
            return false;
        if (ok)
            speciesContent[account] = launch;
        else
            speciesContent.TryRemove(account, out _);
        return true;
    }

    /// <summary>Whether the request's <paramref name="launch"/> (<see cref="Store.LaunchOf(Store.Credential?)"/>) is the one whose game the launcher reported to have the client-side species.</summary>
    public bool HasSpeciesContent(long account, string? launch) => launch is not null && speciesContent.TryGetValue(account, out var reported) && reported == launch;

    /// <summary>The kill screen's organ picture path (`/content/animal_organs/&lt;species&gt;/&lt;file&gt;`) of a client-side species as its base species' path, so the picture of the base is served; any other path as it is.</summary>
    public string FoldOrganPath(string path) =>
        OrganFolder.Match(path) is { Success: true } m && long.Parse(m.Groups[2].Value) is var id && m.Groups[2].Value == id.ToString() && facts.Folded(id) is var folded && folded != id
            ? m.Groups[1].Value + folded + m.Groups[3].Value : path;  // only the variant's own id, written as the game writes it: `018` and `062` are no species folder

    [System.Text.RegularExpressions.GeneratedRegex(@"\A(/content/animal_organs/)(\d{1,4})(/.*)\z")]
    private static partial System.Text.RegularExpressions.Regex OrganFolder { get; }

    /// <summary>Whether the connect of <paramref name="session"/> is refused: its player joined a game whose host's game got the event's content and declared at join that its own game has it (`species_content` 1), but its launcher's
    /// report of that launch is `ok` 0 or has not come (<see cref="HasSpeciesContent"/>). The game would be handed species and coats it cannot load, so the connect is refused as an expired token, the player leaves the game and the session token ends (the launch's other tokens stay: its connect with that session is
    /// refused again). The launcher answers its report before its game runs, so a report is there by the connect.</summary>
    public bool RefuseUnreportedJoin(long account, string? session)
    {
        if (!Online || session is null || !games.DeclaredContent(Clock(), session) || HasSpeciesContent(account, Store.LaunchOf(session)))
            return false;
        LeaveGame(account);
        Store.DeleteToken(session);
        return true;
    }

    /// <summary>Whether the game of <paramref name="host"/> on the game's reserve number <paramref name="reserve"/> was sent the content of the running event (<see cref="Facts.NeedsContent"/>): its hunt sent the event, the event covers the
    /// reserve, and the host's launcher reported the game of the launch of <paramref name="hostSession"/> (its session's hash, <see cref="Games.Member.Session"/>): a host who started again without it is not reported. The players of such a
    /// game get its species and coats from the host by replication, so a joiner whose game does not have the content must not join (<see cref="JoinGame"/>).</summary>
    bool SendsEventContent(long host, string hostSession, int reserve) =>
        Seasonal is { } e && e.Covers(reserve) && facts.NeedsContent(e.Name) && HasSpeciesContent(host, Store.LaunchOf(new Store.Credential(false, hostSession))) && HostDecision(host, reserve).Sent == e.Name;

    /// <summary>What the connect of a game that has the species of the event <paramref name="sent"/> (the event the hunt sent, `EventDecision.Sent`) on the game's reserve number <paramref name="reserve"/> adds: per species of
    /// <see cref="Facts.ClientSpecies"/> of that event, the entries of its base species in every per-species list (licences, senses, skills, permitted ammunition, the species row), and the base species' populations as its own type's.
    /// The lists up to its id are filled with the base's entry (the ids between are species the game does not spawn).</summary>
    void AddClientSpecies(JsonObject reply, string sent, int reserve)
    {
        if (Seasonal is not { } seasonal || seasonal.Name != sent || !seasonal.Covers(reserve))
            return;
        foreach (var v in facts.ClientSpecies.Values.Where(v => v.Event == sent))
        {
            var (slot, source) = ((int)v.Id, (int)v.Base);
            foreach (var list in new[] { reply["ethical"], reply["global"]?["hearing"], reply["global"]?["smell"], reply["global"]?["vision"], reply["skills"]?["spotting"], reply["skills"]?["tracking"] })
                if (list is JsonArray a && source < a.Count)
                {
                    while (a.Count <= slot)
                        a.Add(a[source]!.DeepClone());
                    a[slot] = a[source]!.DeepClone();
                }
            if (reply["spawn_licenses"] is JsonArray licences && source < licences.Count)
            {
                while (licences.Count <= slot)
                    licences.Add(2);  // not available
                licences[slot] = licences[source]!.DeepClone();
            }
            CopyRow(reply["species"], "variant_id", JsonValue.Create(source), JsonValue.Create(slot));
            CopyRow(reply["species_ammo"], "species_id", JsonValue.Create(source.ToString()), JsonValue.Create(slot.ToString()));
            if (reply["populations"] is JsonArray populations && facts.Animals.ElementAtOrDefault(source) is { } baseType)
                foreach (var row in populations.OfType<JsonObject>().Where(p => Py.Str(p["animal"]) == baseType))
                    row["animal"] = v.Type;
        }
    }

    /// <summary>The row of <paramref name="rows"/> whose <paramref name="key"/> is <paramref name="source"/>, copied with <paramref name="slot"/> as its key (a row that has it already is replaced).</summary>
    static void CopyRow(JsonNode? rows, string key, JsonNode source, JsonNode slot)
    {
        if (rows is not JsonArray a)
            return;
        a.RemoveAll(r => JsonNode.DeepEquals(r?[key], slot));
        foreach (var row in a.Where(r => JsonNode.DeepEquals(r?[key], source)).ToList())
        {
            var copy = row!.DeepClone();
            copy[key] = slot.DeepClone();
            a.Add(copy);
        }
    }
}
