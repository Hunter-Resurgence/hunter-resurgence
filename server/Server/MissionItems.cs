// The items the missions ask for and the ammunition each animal permits, as the website's and the launcher's "Mission items" and "Permitted ammunition" pages read them
// (GET /catalog/mission-items, GET /catalog/permitted-ammo). Both come from what the server already holds: the objectives' rules, the store and the ammunition rule. docs/server.md, "Mission items".
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The items one objective asks for, each a kind (`weapon`, `ammo`, `sight`) and the ids of which the player needs one: the weapons of a rule that names weapons or a class of one calibre or model (<see cref="OneCalibreOrModel"/>; a broad class,
    /// `any weapon but` and `no sight` name none), else, for each ammunition it names, the weapons that fire it (those of the weapon condition among them, when it has a broad one) when they are one calibre or model too, then the ammunition and the sights
    /// it names. Of the ammunition, only what can finish the objective: what the kills on its animals are judged as permitting (<paramref name="eventName"/>: the event whose mission it is), and, when there is a weapon
    /// need, what one of those weapons fires. Only items the store shows; a requirement with none is left out.</summary>
    IEnumerable<(string Kind, long[] Ids)> Needs(Rule r, string? eventName)
    {
        // a species with no list (the dogs) has no rule; an objective that names no animal with a list is not filtered
        JsonArray[] lists = [];  // only an ammunition condition needs them
        // as the kills are judged: an ammunition is refused only by a rule that asks for permitted rounds (`permitted`), else the hit counts whatever it was
        if (r.Tests?.Any(t => t.Check == Check.Ammo) == true && r.Tests.Any(t => t.Check == Check.Permitted))
        {
            var animals = (IEnumerable<long>?)r.Tests.FirstOrDefault(t => t.Check == Check.Species)?.Ids ?? (r.Species is { } one ? [one] : []);
            lists = [.. animals.Select(s => JsonValue.Create(s)).Select(s => Allowed(s, KindOf(s, null, new HuntRule(eventName)).Event)).OfType<JsonArray>()];
        }
        IEnumerable<long> Judged(IEnumerable<long> ammunition) => lists.Length == 0 ? ammunition : ammunition.Where(a => lists.Any(l => Permits(l, JsonValue.Create(a))));
        long[] Shown(IEnumerable<long> ids) => [.. ids.Where(i => items.TryGetValue(i, out var item) && !Py.Truthy(G(item, "hidden", null))).Distinct().Order()];
        var w = WeaponsOf(r);
        var named = w is { } && Shown(w.Value.Ids) is var shown && (w.Value.Basis is WeaponBasis.Name or WeaponBasis.NameAndClass or WeaponBasis.Finish || w.Value.Basis == WeaponBasis.Class && OneCalibreOrModel(shown));
        var needed = new HashSet<long>();  // the weapons of the objective's weapon needs
        if (named)
        {
            if (Shown(w!.Value.Ids) is { Length: > 0 } weapons)
            {
                needed.UnionWith(weapons);
                yield return ("weapon", weapons);
            }
        }
        else
            foreach (var t in (r.Tests ?? []).Where(t => t.Check == Check.Ammo))
                if (Shown(Judged(t.Ids!).SelectMany(FiringWeapons).Where(i => w is null || w.Value.Ids.Contains(i))) is { Length: > 0 } firing && OneCalibreOrModel(firing))
                {
                    needed.UnionWith(firing);
                    yield return ("weapon", firing);
                }
        foreach (var t in r.Tests ?? [])
            if (t.Check == Check.Ammo)
            {
                if (Shown(Judged(t.Ids!)).Where(a => needed.Count == 0 || FiringWeapons(a).Any(needed.Contains)).ToArray() is { Length: > 0 } ammo)
                    yield return ("ammo", ammo);
            }
            else if (t.Check == Check.Scope && t.Ids is not null && Shown(t.Ids) is { Length: > 0 } sights)
                yield return ("sight", sights);
    }

    /// <summary>The weapons the catalogue lists as firing an ammunition: the weapons of its `fit` list, as the item's page shows them.</summary>
    IEnumerable<long> FiringWeapons(long ammunition) =>
        Arr((items.GetValueOrDefault(ammunition)?["fit"] as JsonObject)?[WeaponCategory.ToString()]).Select(f => Py.L(f!["id"]));

    // a calibre word of a weapon's name: `.300`, `12`, `7mm`, `8x57`, `6.5x55`, `.30-06`, `9.3x74R`, `16GA/9.3x74R`; a bare number of three digits or more (`1780`) is a model number
    static readonly Regex CalibreWord = new(@"^\.?\d+\w*(?:[.\-/]\w+)*$", RegexOptions.CultureInvariant);

    /// <summary>A weapon's name as its calibre (the first calibre word, wherever it stands: `Maisto 12 GA Semi-Automatic Shotgun` is a 12) and its model (what follows the calibre and its `GA` or `IS`; the whole name for a weapon with no calibre).</summary>
    static (string? Calibre, string Model) CalibreAndModel(string name)
    {
        var words = name.Split(' ');
        var at = Array.FindIndex(words, w => CalibreWord.IsMatch(w) && !(w.Length >= 3 && w.All(char.IsAsciiDigit)));
        return at < 0 ? (null, name) : (words[at].ToLowerInvariant(), string.Join(' ', words.Skip(at + 1).SkipWhile(w => w is "GA" or "IS")));
    }

    /// <summary>Do these weapons share one calibre or one model (<see cref="CalibreAndModel"/>: `.300 Bolt Action Rifle` and `.300 Lever Action Rifle`, or `.270 Bolt Action Rifle` and `.243 Bolt Action Rifle`)? Then they are a few weapons, not a class (`any shotgun`, `any bow`).</summary>
    bool OneCalibreOrModel(long[] ids)
    {
        var names = ids.Select(ItemName).Distinct().Select(CalibreAndModel).ToList();
        return names.Count > 0 && (names.Select(n => n.Model).Distinct().Count() == 1 || names.All(n => n.Calibre is not null) && names.Select(n => n.Calibre).Distinct().Count() == 1);
    }

    /// <summary>The names of the reserves an objective's rule asks the hunt to be in (a `reserve` condition or a place's reserves); none for an objective that can be done anywhere or that the rule does not tie to one.</summary>
    IEnumerable<string> ObjectiveReserves(Rule r) =>
        (r.Tests ?? []).Where(t => t.Check == Check.Reserve).SelectMany(t => t.Ids!).Concat(r.Zone?.Reserves ?? []).Distinct()
            .Select(i => reserves.GetValueOrDefault(i)).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).Order(StringComparer.Ordinal);

    /// <summary>A species' name in the language (English for a null one), without `(Typical)` and the like, and without the space some of the original's names end in.</summary>
    string AnimalName(string? lang, long id) => ItemTexts.Species(lang, id, SpeciesName(id)).Split(" (")[0].Trim();

    /// <summary>Every species name in the language (English for a null one, without `(Typical)` and the like) with the ids that carry it, the longest first, so a name that lies in a longer one is read as the longer.</summary>
    (string Name, long[] Ids)[] AnimalNames(string? lang) =>
        [.. species.Keys.GroupBy(id => AnimalName(lang, id), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Key.Length > 0).Select(g => (g.Key, g.Order().ToArray())).OrderByDescending(n => n.Key.Length).ThenBy(n => n.Key, StringComparer.Ordinal)];

    // a letter, a digit or a hyphen beside a name makes it a part of another word: an inflected or compound word stays plain text
    static bool InWord(char c) => char.IsLetterOrDigit(c) || c == '-' || char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark;

    /// <summary>The animals an objective's rule asks for that have a card to show (a score range, <see cref="Facts.Variants"/>), by id. None for an arrival or a start, which its place alone judges.</summary>
    SortedSet<long> CardAnimals(Rule r)
    {
        if (r.Kind is Kind.Arrive or Kind.Start)
            return [];
        var asked = (r.Tests ?? []).Where(t => t.Check is Check.Species or Check.EachSpecies).SelectMany(t => t.Ids!);
        if (r.Species is { } one)
            asked = asked.Append(one);
        return [.. asked.Where(id => species.ContainsKey(id) && facts.Variants.ContainsKey((int)id))];
    }

    /// <summary>The most animals a rule may ask for and still have them named after its title: the species of one kind (three ptarmigans), not every animal.</summary>
    const int MostUnnamed = 3;

    /// <summary>Where an objective's text names an animal of <paramref name="asked"/> (<see cref="CardAnimals"/>), as `(at, length, species)` in the text: whole words only, any letter case, the longest name first, each animal once (where it is named first).
    /// A name of an animal the rule does not ask for is left as text, as is a form of a name that the language has changed: no word stems, which could show another animal's card.</summary>
    static IEnumerable<(int At, int Length, long Species)> Mentions(string text, SortedSet<long> asked, (string Name, long[] Ids)[] names)
    {
        if (asked.Count == 0)
            yield break;
        var named = new HashSet<long>();
        for (var at = 0; at < text.Length; at++)
        {
            if (at > 0 && InWord(text[at - 1]))
                continue;
            foreach (var (name, ids) in names)
            {
                var end = at + name.Length;
                if (end > text.Length || string.Compare(text, at, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) != 0 || end < text.Length && InWord(text[end]))
                    continue;
                foreach (var id in ids)
                    if (asked.Contains(id))
                    {
                        if (named.Add(id))
                            yield return (at, name.Length, id);
                        break;
                    }
                at = end - 1;
                break;
            }
        }
    }

    /// <summary>An animal's card: its name, the lowest and highest score of its trophy-rating range and the score the tool suggests as worth a taxidermy, 90 % of the way from the lowest to the highest (a suggestion of this server,
    /// no value of the game): a whole number, one decimal where the range is under 20 wide.</summary>
    JsonObject AnimalCard(long id, string? lang)
    {
        var (lo, hi, _) = facts.Variants[(int)id];
        var span = hi - lo;
        return new JsonObject
        {
            ["id"] = id, ["name"] = AnimalName(lang, id), ["min"] = lo, ["max"] = hi,
            ["taxidermy"] = Math.Round(lo + 0.9 * span, span < 20 ? 1 : 0, MidpointRounding.AwayFromZero),
        };
    }

    /// <summary>The regular missions, and a running event's own, with what each asks for (GET /catalog/mission-items): `packs` (`[{id, title, missions: [ids]}]`, the mission packs in the catalogue's order, their missions in the pack's order), `missions` (`[{id, title, gms, ems, reserves: [names],
    /// objectives: [{id, title, reserves: [names], species, needs: [{kind, ids}], animals: [{at, length, species}]}]}]`, every catalogue mission with its objectives (an event's own only while that event runs, in a pack of its own when the catalogue puts it in none, and with `until`, the event's end); `needs` is empty for an objective that names no item,
    /// `animals` is there when the title names an animal the rule asks for, <see cref="Mentions"/>, and `unnamed` (ids) when the rule asks for one the title's names do not show and for no more than <see cref="MostUnnamed"/>), `species` (`[{id, name, min, max, taxidermy}]`, the card of every animal `animals` or `unnamed` lists, <see cref="AnimalCard"/>) and `items` (`[{id, name, variant, kind, ems, gms,
    /// buyable, unlimited}]`, every item a need lists, with today's prices as the store's list shows them). `gms` and `ems` of a mission are what it pays; `reserves` the names of the reserves it lists; `unlimited` is an ammunition
    /// `unlimited_ammo` makes every player's. Titles are in the language `lang` names (<see cref="MissionTexts"/>), the rules never read them. Null when the catalogue has no missions.</summary>
    public JsonObject? WebMissionItems(string? lang = null)
    {
        if (missions.Count == 0)
            return null;
        lang = MissionTexts.Code(lang);
        var kinds = new SortedDictionary<long, string>();
        var weaponNeeds = new List<long[]>();
        var list = new JsonArray();
        var running = Seasonal is { } s && s.Running(Clock()) ? s : null;
        var english = AnimalNames(null);
        var translated = lang is null ? english : AnimalNames(lang);
        var mentioned = new SortedSet<long>();
        // an objective as the page reads it; the animals its title names are looked up in the names of the language the title is in
        JsonNode? Objective(MissionDef m, Objective o, bool ofEvent)
        {
            var title = Texts.Text(lang, $"m{m.Id}.o{o.Id}", o.Title);
            var asked = CardAnimals(o.Rule);
            var mentions = Mentions(title, asked, title == o.Title ? english : translated).ToList();
            var entry = new JsonObject
            {
                ["id"] = o.Id, ["title"] = title,
                ["reserves"] = new JsonArray([.. ObjectiveReserves(o.Rule).Select(n => (JsonNode?)n)]),
                ["species"] = o.Rule.Species is { } sp && species.ContainsKey(sp) ? SpeciesName(sp) : null,
                ["needs"] = new JsonArray([.. Needs(o.Rule, ofEvent ? running!.Name : null).Select(n =>
                {
                    foreach (var id in n.Ids)
                        kinds[id] = n.Kind;
                    if (n.Kind == "weapon")
                        weaponNeeds.Add(n.Ids);
                    return (JsonNode?)new JsonObject { ["kind"] = n.Kind, ["ids"] = new JsonArray([.. n.Ids.Select(i => (JsonNode?)i)]) };
                })]),
            };
            if (mentions.Count > 0)
                entry["animals"] = new JsonArray([.. mentions.Select(n => (JsonNode?)new JsonObject { ["at"] = n.At, ["length"] = n.Length, ["species"] = n.Species })]);
            // asked by the rule and not found in the title: the page names them after it, unless the rule asks for so many (`any animal except`) that they are no animal the objective names
            var unnamed = asked.Count > MostUnnamed ? [] : asked.Except(mentions.Select(n => n.Species)).ToList();
            mentioned.UnionWith(unnamed.Concat(mentions.Select(n => n.Species)));
            if (unnamed.Count > 0)
                entry["unnamed"] = new JsonArray([.. unnamed.Select(id => (JsonNode?)id)]);
            return entry;
        }
        var eventMissions = new List<MissionDef>();
        // the running event's own missions, by its list: another event may name them too
        var own = running is null ? [] : MissionsOfEvent(running.Name).ToHashSet();
        foreach (var m in missions.Values.OrderBy(m => m.Id))
        {
            var ofEvent = EventOfMission(m.Id) is not null;
            if (ofEvent)
            {
                if (!own.Contains(m.Id))
                    continue;
                eventMissions.Add(m);
            }
            var entry = new JsonObject
            {
                ["id"] = m.Id, ["title"] = Texts.Text(lang, $"m{m.Id}.title", m.Title), ["gms"] = m.Gm, ["ems"] = m.Em,
                ["reserves"] = new JsonArray([.. (m.Reserves ?? []).Select(r => reserves.GetValueOrDefault(r)).Where(n => !string.IsNullOrEmpty(n)).Distinct().Select(n => (JsonNode?)n)]),
                ["objectives"] = new JsonArray([.. m.Objectives.Select(o => Objective(m, o, ofEvent))]),
            };
            if (ofEvent)
                entry["until"] = RewardEvents.Iso(running!.End.ToUnixTimeSeconds());  // a page left open drops the mission then
            if (m.Solo)
                entry["solo"] = true;  // the pages say it counts in solo hunts only
            list.Add((JsonNode)entry);
        }
        var shown = list.Select(m => (long)m!["id"]!).ToHashSet();
        var packs = new JsonArray([.. Arr(G(application, "mission_groups", null)).OfType<JsonObject>().Where(g => TryKey(g["id"], out _)).Select(g => (JsonNode?)new JsonObject
        {
            ["id"] = Py.L(g["id"]), ["title"] = Texts.Text(lang, $"g{Py.L(g["id"])}.title", Py.Str(G(g, "title", ""))),
            ["missions"] = new JsonArray([.. Ids(g["missions"]).Where(shown.Contains).Select(i => (JsonNode?)i)]),
        }).Where(g => g!["missions"]!.AsArray().Count > 0)]);
        // the pages list missions by their pack: an event's mission the catalogue puts in none gets one, named like it, with an id no catalogue pack has
        foreach (var m in eventMissions)
            if (!packs.Any(p => p!["missions"]!.AsArray().Any(i => (long)i! == m.Id)))
                packs.Add((JsonNode)new JsonObject { ["id"] = -m.Id, ["title"] = Texts.Text(lang, $"m{m.Id}.title", m.Title), ["missions"] = new JsonArray((JsonNode)m.Id) });
        var listed = kinds.Where(k => k.Value == "weapon").Select(k => ItemName(k.Key)).ToHashSet();
        // the English name an item is grouped by: `.44 Magnum Revolver` is one with `.44 Revolver` while no weapon need takes one and not the other (#2088)
        string Group(long id)
        {
            var name = ItemName(id);
            var plain = name.Replace(" Magnum ", " ");
            return plain != name && listed.Contains(plain) && weaponNeeds.All(n => n.Any(i => ItemName(i) == name) == n.Any(i => ItemName(i) == plain)) ? plain : name;
        }
        var now = Clock();
        var ends = kinds.Keys.SelectMany(i => new[] { "price", "silver_price" }.Select(k => SaleOn(items[i], k, now)?.Until)).Where(u => u is not null).ToList();
        if (eventMissions.Count > 0)
            ends.Add(running!.End.ToUnixTimeSeconds());  // the event's mission leaves the list then
        var until = ends.Min();
        return new JsonObject
        {
            ["packs"] = packs,
            ["missions"] = list,
            // Each event mission's own `until` too, so a page left open drops it at the event's end even when it cannot read the list again.
            ["until"] = until is { } end ? RewardEvents.Iso(end) : null,
            ["species"] = new JsonArray([.. mentioned.Select(id => (JsonNode?)AnimalCard(id, lang))]),
            ["items"] = new JsonArray([.. kinds.Select(k =>
            {
                var item = items[k.Key];
                return (JsonNode?)new JsonObject
                {
                    ["id"] = k.Key, ["name"] = ItemTexts.Name(lang, item), ["group"] = Group(k.Key), ["variant"] = ItemTexts.Variant(lang, item) ?? "", ["kind"] = k.Value,
                    ["ems"] = Price(item, "price"), ["gms"] = Price(item, "silver_price"), ["buyable"] = Buyable(item), ["unlimited"] = IsUnlimitedAmmo(item),
                };
            })]),
        };
    }

    /// <summary>The ammunition each animal permits (GET /catalog/permitted-ammo): `ammo` (`[{id, name, variant, category, categoryName}]`, every ammunition the store shows with the store's sub-category of it), `reserves` (`[{id, name, species: [ids]}]`, the facts file's), `species` (`[{id, name, ammo: [ids]}]`, the normal animals' lists by the rule the kills are
    /// judged by, <see cref="Allowances"/>) and `event` (null, or `{name, title, species}` while a seasonal event runs: the lists of the animals it possesses and its creatures). The pages derive the reverse view (the animals an
    /// ammunition is permitted on) from the same lists.</summary>
    public JsonObject PermittedAmmo(string? lang = null)
    {
        lang = MissionTexts.Code(lang);
        var ammo = items.Values.Where(i => Is(G(i, "cat", null), AmmoCategory) && !Py.Truthy(G(i, "hidden", null))).OrderBy(i => Py.L(i["id"])).ToList();
        JsonArray Rows(string? eventName) => new([.. Allowances(eventName).Select(a => (JsonNode?)new JsonObject
        {
            ["id"] = C(a.Species["id"]), ["name"] = C(a.Species["name"]), ["ammo"] = new JsonArray([.. ammo.Where(x => Permits(a.Allowed, x["id"])).Select(x => (JsonNode?)C(x["id"]))]),
        })]);
        var titles = new Dictionary<string, JsonNode?>();  // the store's sub-category keys and their titles, as the inventory names them
        foreach (var c in Arr(G(application, "categories", null)))
            foreach (var sub in Arr(c!["subcategories"]))
                titles[Py.Str(sub!["id"])] = sub["title"];
        var running = Seasonal is { } s && s.Running(Clock()) ? s.Name : null;
        return new JsonObject
        {
            ["ammo"] = new JsonArray([.. ammo.Select(a => (JsonNode?)new JsonObject
            {
                ["id"] = C(a["id"]), ["name"] = ItemTexts.Name(lang, a), ["variant"] = ItemTexts.Variant(lang, a) ?? "",
                ["category"] = a["subcat"] is JsonObject sub && sub["id"] is { } cat ? Py.Str(cat) : "", ["categoryName"] = a["subcat"] is JsonObject s2 && s2["id"] is { } c2 ? C(titles.GetValueOrDefault(Py.Str(c2))) ?? "" : "",
            })]),
            ["reserves"] = new JsonArray([.. facts.ReserveSpecies.Select(r => (JsonNode?)new JsonObject { ["id"] = r.Id, ["name"] = r.Name, ["species"] = new JsonArray([.. r.Species.Where(i => facts.HasSpecies(i, OfferedAddons)).Select(i => (JsonNode?)i)]) })]),
            ["species"] = Rows(null),
            ["event"] = running is null ? null : new JsonObject { ["name"] = running, ["title"] = C(facts.EventOf(running)?["title"]) ?? running, ["species"] = Rows(running) },
        };
    }
}
