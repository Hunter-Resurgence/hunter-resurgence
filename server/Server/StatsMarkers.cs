// The operator's markers of the hunting statistics (settings.json `stats_markers`, docs/server.md#statistics-over-time): the changes that alter what a hunt pays and that nothing else records.
// The daily series draws them with the bonus periods and the sales.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>One entry of `stats_markers`: <paramref name="At"/> in Unix seconds.</summary>
public sealed record StatsMarkerSetting(int Id, long At, string Kind, string Title, long? Species, long? Reserve, int? Issue)
{
    public static readonly string[] Kinds = ["payout", "behaviour", "missions", "store", "other"];

    public const int MaxTitle = 200;

    static readonly string[] Keys = ["id", "at", "kind", "title", "species", "reserve", "issue"];

    /// <summary>The entries of the setting, oldest first; none when it is absent. InvalidDataException names the entry and says what is wrong; species and reserve ids are checked against the catalogue by <see cref="State.LoadStatsMarkers"/>.</summary>
    public static StatsMarkerSetting[] Parse(JsonNode? node)
    {
        if (node is null) return [];
        var rows = node as JsonArray ?? throw new InvalidDataException("stats_markers: a list of markers");
        var markers = new StatsMarkerSetting[rows.Count];
        var ids = new HashSet<int>();
        for (var n = 0; n < rows.Count; n++)
        {
            var where = $"stats_markers[{n}]";
            var o = rows[n] as JsonObject ?? throw new InvalidDataException($"{where}: an object");
            foreach (var (key, _) in o)
                if (!Keys.Contains(key)) throw new InvalidDataException($"{where}.{key}: unknown key");
            var id = Positive(o, "id", where) ?? throw new InvalidDataException($"{where}.id: missing");
            if (!ids.Add(id)) throw new InvalidDataException($"{where}.id: {id} is used by another marker");
            var at = RewardEvents.ParseTime(Text(o, "at")) ?? throw new InvalidDataException($"{where}.at: an ISO time such as \"2026-11-27T15:00:00Z\", or a date");
            var kind = Text(o, "kind");
            if (kind is null || !Kinds.Contains(kind)) throw new InvalidDataException($"{where}.kind: one of {string.Join(", ", Kinds)}");
            var title = Text(o, "title")?.Trim();
            if (title is not { Length: > 0 and <= MaxTitle }) throw new InvalidDataException($"{where}.title: 1 to {MaxTitle} characters of text");
            markers[n] = new(id, at, kind, title, Whole(o, "species", where), Whole(o, "reserve", where), Positive(o, "issue", where));
        }
        return [.. markers.OrderBy(m => m.At).ThenBy(m => m.Id)];
    }

    static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    static long? Whole(JsonObject o, string key, string where) => o[key] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<long>(out var n) => n,
        _ => throw new InvalidDataException($"{where}.{key}: a whole number"),
    };

    static int? Positive(JsonObject o, string key, string where) => o[key] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<int>(out var n) && n > 0 => n,
        _ => throw new InvalidDataException($"{where}.{key}: a whole number from 1 to {int.MaxValue}"),
    };
}

public sealed partial class State
{
    volatile StatsMarkerSetting[] statsMarkers = [];

    /// <summary>Sets the markers from settings.json `stats_markers` (Settings.cs checked their shape); a species or reserve the catalogue lacks is refused (InvalidDataException) and what is in force stays. The list is swapped whole.</summary>
    public void LoadStatsMarkers(JsonNode? cfg)
    {
        var read = StatsMarkerSetting.Parse(cfg);
        foreach (var m in read)
        {
            if (m.Species is { } s && !species.ContainsKey(s)) throw new InvalidDataException($"stats_markers: marker {m.Id}: species {s} is not in the catalogue");
            if (m.Reserve is { } r && !reserves.ContainsKey(r)) throw new InvalidDataException($"stats_markers: marker {m.Id}: reserve {r} is not in the catalogue");
        }
        statsMarkers = read;
    }
}
