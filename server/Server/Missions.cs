// Missions on a community server: the catalogue's definitions (`missions[]`, `mission_groups[]` of the recorded application), the account's
// states (tables `missions` and `mission_prefs`, filled from a restored `Mission_missions.json` at the restore and on first use), the
// replies of Mission/*, and the progress the hunt's events make. The game keeps no mission state: an objective's only definition is its
// English title, which <see cref="RuleOf"/> turns into a rule over the events (docs/server.md, "Missions").
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed partial class State
{
    enum Kind { Other, Harvest, Track, Spot, Arrive, Start, Pickup }

    /// <summary>What an objective needs: its kind, the species (catalogue id, 0 to 99) and gender (0 male, 1 female) its title names (null: any; a title that names several species, a short
    /// name of some, or any animal but some, has a `Species` test instead), whether it counts only after the objectives before it, its title in
    /// <see cref="Normalise"/>d words (a place), and the conditions its title asks of the kill, the spot or the clue (<see cref="Reader"/>); `Unknown` when it
    /// has words the server does not understand: it is never met. `Zone` is an arrive objective's reserves and, when its title has coordinates, the point (the map's x and z). `Asks`: the title of a mission's objective asks for a harvest
    /// (<see cref="AsksHarvest"/>); `Mission`: it is a mission's objective (not the daily mission's or a community mission's); `Solo`: of a single-player mission (the catalogue's `singleplayer`, or a mission group whose title says
    /// single player). The three say which events count for it, its sequences' steps included (<see cref="Counts"/>).</summary>
    sealed record Rule(Kind Kind, long? Species, long? Gender, bool Ordered, string Text, Test[]? Tests = null, bool Unknown = false, string Left = "", Zone? Zone = null, long? After = null, bool Together = false, bool Asks = false,
                       bool Mission = false, bool Solo = false, bool OrSpot = false)
    {
        /// <summary>Can an event of kind `kind` meet it? A clue objective whose title adds `or spot one` takes a spot too (#2601).</summary>
        public bool Takes(Kind kind) => Kind == kind || OrSpot && kind == Kind.Spot;
    }

    /// <summary>Where an arrive objective can be met: the point its title gives in metres (null: none), the reserves of its mission (none listed: any) and the defines of the catalogue's places
    /// the title names by their English name (<see cref="NamedPlaces"/>).</summary>
    sealed record Zone((double X, double Z)? Point, long[] Reserves, string[] Places);

    sealed record Objective(long Id, string Title, Rule Rule);

    /// <summary>A harvest, a spot or a clue counts in the mission's reserves only (#975, none listed: any): the rule's own `reserve` (the title's `in <reserve>`, an operator's entry) is the exception.</summary>
    // Known limit: a spot objective finished in another reserve before this rule stays finished, since the later replays read no spots.
    static Test[] InReserves(Kind kind, Test[] tests, long[]? reserves) =>
        kind is Kind.Harvest or Kind.Spot or Kind.Track && reserves is { Length: > 0 } && !tests.Any(t => t.Check == Check.Reserve) ? [.. tests, new Test(Check.Reserve, Ids: [.. reserves])] : tests;

    /// <summary>The n-th `another <animal>` clue or spot objective of a mission needs the n-th different animal: n is 1 and the `earlier` objectives of the mission of its kind that ask for the same species, gender
    /// and kinds of clue, however they are worded (the reader leaves `another` as 1); the first one needs no other animal, so it has no test.</summary>
    // Known limit: while the first such objective waits for an earlier one, the animals that leave clues meanwhile are counted, and one animal can then finish two of them. No catalogue
    // objective is affected; a mission_rules.json entry that makes the first one wait would be.
    static Rule Settle(Rule rule, IEnumerable<Rule> earlier)
    {
        if (rule.Tests?.FirstOrDefault(t => t.Check == Check.Different && t.Min < 2) is not { } another)
            return rule;
        static HashSet<long> Of(Rule r, Check c) => r.Tests?.FirstOrDefault(t => t.Check == c)?.Ids ?? [];
        var n = 1 + earlier.Count(e => e.Kind == rule.Kind && e.Species == rule.Species && e.Gender == rule.Gender && Of(e, Check.Species).SetEquals(Of(rule, Check.Species)) && Of(e, Check.Clue).SetEquals(Of(rule, Check.Clue)));
        return rule with { Tests = [.. rule.Tests.Where(t => t != another), .. n < 2 ? [] : new[] { another with { Min = n } }] };
    }

    static readonly Regex FirstEnd = new(@"\bfirst\W*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex AfterVisiting = new(@"\A\s*after\s+(?:visiting|arriving at|reaching)\s+(?<p>[^,:]+)[,:]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex SameHuntLead = new(@"\A\s*(?:(?:then|finally|first|lastly)\b[\s,:-]*)?at any (?:point|time)\s+during\s+(?:the\s+|a\s+)?(?:same|one|single)\s+hunt\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>`Harvest a Test Deer first.` ends the objective before: the next one is ordered after it. `After visiting X, harvest ...` waits for the arrive objective before it that names X only, not for every objective
    /// before it (<see cref="Rule.After"/>). `At any point during the same hunt, ...` in a travel mission waits for its `Start at ...` objective: the hunt that started at the lodge.</summary>
    // The hunt itself is not checked, only the order: in a mission of several hunts the start, once met, stays met and the objective also ticks in a later hunt. Only a `singleExpedition`
    // mission forgets the start at every new hunt.
    static Rule Order(Rule rule, string title, Objective[] before)
    {
        if (before.Length > 0 && FirstEnd.IsMatch(before[^1].Title))
            rule = rule with { Ordered = true };
        if (AfterVisiting.Match(title) is { Success: true } m && Normalise(m.Groups["p"].Value) is { Length: > 0 } place
            && before.FirstOrDefault(p => p.Rule.Kind == Kind.Arrive && (" " + p.Rule.Text + " ").Contains(" " + place + " ", StringComparison.Ordinal)) is { } visit)
            return rule with { After = visit.Id };
        return SameHuntLead.IsMatch(title) && before.FirstOrDefault(p => p.Rule.Kind == Kind.Start) is { } start ? rule with { Ordered = true, After = start.Id } : rule;
    }

    /// <summary>The objectives an ordered objective waits for: every one before it, or the one its `After visiting ...` names.</summary>
    static IEnumerable<Objective> Before(MissionDef m, int i) => m.Objectives[i].Rule.After is { } after ? m.Objectives.Where(o => o.Id == after) : m.Objectives[..i];

    /// <summary>`Gm` and `Em` are the sums of the `N gm$` and `N em$` entries of `rewards` (paid by every mission); the other entries (items, a trophy) are given by an event's mission only (<see cref="GiveMissionRewards"/>). `FinishAll` (the operator's's `"<mission id>": {"finish_all": true}` in `mission_rules.json`, #2054): one event finishes every open objective of the mission it meets, not the first in list order only.</summary>
    // Keep a `finish_all` entry in mission_rules.json for as long as players have rows of that mission: missions-rollback, mp-harvests and the audit judge by the current setting and would
    // reopen or flag the objectives it finished.
    sealed record MissionDef(long Id, string Title, bool SingleExpedition, long[] Dependencies, long Gm, long Em, Objective[] Objectives, long[]? Reserves = null, JsonNode? Rewards = null, bool FinishAll = false, bool Solo = false);

    // `Then`, `Finally`, `First`, `Lastly`, `After that,` and `After spotting the Wolves,` (up to the comma) put the objective after the ones before it
    static readonly Regex OrderedWord = new(@"\A\s*(?:(?:then|finally|first|lastly)\b|after\b[^,:]*(?=[,:])|after\b)[\s,:-]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // `At any point during the same hunt,` and `At any time,` say nothing; `At any point while in <reserve>,` names the reserve
    static readonly Regex AtAny = new(@"\A\s*at any (?:point|time)\b(?:\s+(?:(?:during|in|within|throughout)\s+(?:the\s+|a\s+)?(?:same|one|single)\s+(?:hunt|expedition|session)|while\s+in\s+(?<r>[^,:]+)))?\s*[,:]?\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex GoTo = new(@"\A(?:(?:head|go|travel)(?: over| out)? to|make it to)\b", RegexOptions.CultureInvariant);
    static readonly Regex OrSpotOne = new(@",?\s+or spot one\b,?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex OneHunt = new(@"\b(?:same|one|single)\s+(?:hunt|expedition|session|outing)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // the plurals of species names no `s` makes (`two Grey Wolves`, `5 Snow Geese`)
    static readonly (Regex Plural, string Name)[] Plurals = [(new(@"\bwolves\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "wolf"), (new(@"\bgeese\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "goose")];
    static readonly Regex TrackWord = new(@"\b(tracks?|droppings?|calls?|audio|blood|bedding|beds?|feeding|footprints?|footsteps?|clues?|scat)\b", RegexOptions.CultureInvariant);
    static readonly Regex Reward = new(@"\A\s*(\d+)\s*(gm|em)\$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly string[] Switches = ["auto_mission_activate", "activate_only_favourite", "hide_completed_favourite"];
    const string MissionsPath = "Mission_missions.json";

    readonly Dictionary<long, MissionDef> missions = [];
    readonly Dictionary<long, long[]> missionGroups = [];  // group id → its mission ids
    /// <summary>A place of the catalogue (a lodge, a campsite, a tower, a point of interest): its reserve, its English name and the define the game sends when the player enters it (`Words`: that
    /// define <see cref="Normalise"/>d, as an arrival carries it); `Lodge`: the place is a lodge, the only kind a hunt starts at and a `Start at ...` objective names.</summary>
    sealed record Location(long Reserve, string Name, string Define, string Words, bool Lodge, (double X, double Z)? At = null);

    readonly Dictionary<long, Location> catalogueLocations = [];  // location id → the place; the name is <see cref="Normalise"/>d

    // the base letter of each accented Latin letter: the server runs with invariant globalization, where string.Normalize leaves every letter as it is
    static readonly Dictionary<char, char> Unaccented = new[]
    {
        "aàáâãäåāăą", "cçćĉċč", "dďđ", "eèéêëēĕėęě", "gĝğġģ", "hĥħ", "iìíîïĩīĭįı", "jĵ", "kķ", "lĺļľŀł", "nñńņň", "oòóôõöøōŏő", "rŕŗř", "sśŝşš", "tţťŧ", "uùúûüũūŭůűų", "wŵ", "yýÿŷ", "zźżž",
    }.SelectMany(g => g[1..].Select(c => (Accented: c, Base: g[0]))).ToDictionary(x => x.Accented, x => x.Base);

    /// <summary>The text in lower case, without accents and without combining marks.</summary>
    static string Letters(string s) => new([.. s.Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).Select(char.ToLowerInvariant).Select(c => Unaccented.GetValueOrDefault(c, c))]);

    /// <summary>The mission texts per language (display only: the rules read the English titles of the catalogue). Loaded from `mission_texts_dir` (Replay.LoadState); none (English) unless given.</summary>
    public MissionTexts Texts { get; set { field = value; localizedReplies = []; } } = MissionTexts.None;  // a new set of texts: the catalogue replies are made again

    /// <summary>The item and bundle texts and the species', reserves' and places' names per language (display only: the rules read the English ones). Loaded from `item_texts_dir` (Replay.LoadState); none (English) unless given.</summary>
    public ItemTexts ItemTexts { get; set { field = value; localizedReplies = []; } } = ItemTexts.None;

    /// <summary>The operator's data files as read (Replay.LoadState): the bytes the game gets unchanged for Application/application, Avatar/getAvatars and Challenge/get_challenges; null without the file.</summary>
    public byte[]? CatalogueFile { get; init; }
    public byte[]? AvatarsFile { get; init; }
    public byte[]? ChallengesFile { get; init; }

    volatile System.Runtime.CompilerServices.ConditionalWeakTable<byte[], System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>> localizedReplies = [];

    /// <summary>A catalogue reply in the language `lang` names: the missions' texts, then the items', bundles', species', reserves' and places' (<see cref="Texts"/>, <see cref="ItemTexts"/>), parsed and written once and kept for the next request of that
    /// language; the reply itself when neither has a text for it (English, or a language without texts).</summary>
    public byte[] Localized(byte[] reply, string? lang) =>
        localizedReplies.GetOrCreateValue(reply).GetOrAdd(MissionTexts.Code(lang) ?? "", code =>
        {
            try
            {
                return JsonNode.Parse(reply) is JsonObject catalogue && (Texts.Apply(catalogue, code) | ItemTexts.Apply(catalogue, code)) ? Py.DumpBytes(catalogue) : reply;
            }
            catch (System.Text.Json.JsonException)
            {
                return reply;  // not a plain JSON reply (a callback around it): left as it is
            }
        });

    /// <summary>Lower case letters and digits in single-space words, accents removed: the form titles, names and defines are compared in.</summary>
    static string Normalise(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in Letters(s))
            sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    // words that name no place alone: the last word of a place is tried by itself only when it is none of these
    static readonly HashSet<string> CommonWords = ["lodge", "tower", "campsite", "camp", "site", "point", "bay", "lake", "pond", "creek", "river", "falls", "fall", "hill", "pass", "island", "bridge", "road", "area", "north", "south", "east", "west"];
    static readonly string LocationWords = Normalise(ProtocolLiterals.LocationPrefix) + " ";

    /// <summary>Does the title name the place (both <see cref="Normalise"/>d)? A define carries its reserve in front and a number behind (`REGION_CALM_POND`): the place's own words
    /// match, then without leading ones, down to two words (one for a one-word place).
    /// `notRelative`: an area whose define puts the place after `of` or `near` (`<region> north of <place>`) is another area, not matched by its tail (#1414).
    /// ponytail: a title that names only the place's tail matches any place with that tail (two hunting towers).</summary>
    static bool PlaceIn(string title, string place, bool notRelative = false)
    {
        var words = place.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 1 && words[^1].All(char.IsAsciiDigit))
            words.RemoveAt(words.Count - 1);
        for (var i = 0; words.Count > 0 && i < Math.Max(1, words.Count - 1); i++)
            if (notRelative && words.Take(i).Any(w => w is "of" or "near"))  // `<region> north of (the) <place>`: an area beside the place, not the place
                continue;
            else if ((" " + title + " ").Contains(" " + string.Join(' ', words.Skip(i)) + " ", StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>The place's name without the game's location prefix, which some defines carry and the game's entered names often omit.</summary>
    static string Bare(string place) => place.StartsWith(LocationWords, StringComparison.Ordinal) ? place[LocationWords.Length..] : place;

    /// <summary>Does the title name the place less strictly than <see cref="PlaceIn"/>: without the game's location prefix, with or without a final `s` of the last word, or by the last word
    /// alone unless that word (in either form) is a common one, shorter than 4 letters or a number? Only an arrival's match, and only in the objective's reserves (<see cref="ArrivesAt"/>).
    /// ponytail: a title that names only the last word matches any place of the mission's reserves that ends in it; the title's coordinates and a `place:` override are the exact ways.</summary>
    static bool PlaceLike(string title, string place)
    {
        place = Bare(place);
        if (PlaceIn(title, place))
            return true;
        var words = place.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 1 && words[^1].All(char.IsAsciiDigit))
            words.RemoveAt(words.Count - 1);
        if (words.Count == 0)
            return false;
        var padded = " " + title + " ";
        bool Has(IEnumerable<string> w) => padded.Contains(" " + string.Join(' ', w) + " ", StringComparison.Ordinal);
        var last = words[^1];
        var other = last.EndsWith('s') ? last[..^1] : last + "s";  // a final `s` is optional
        for (var i = 0; i < Math.Max(1, words.Count - 1); i++)
            if (Has(words.Skip(i).SkipLast(1).Append(other)))
                return true;
        return last.Length >= 4 && !last.All(char.IsAsciiDigit) && !CommonWords.Contains(last) && !CommonWords.Contains(other) && (Has([last]) || Has([other]));
    }

    /// <summary>The player entering a place (event 101, `direction` enter): its normalised name, its position in metres (the map's x and z) and the reserve of the hunt it is in (read when asked).</summary>
    sealed record Arrival(string Place, double? X, double? Z, Lazy<long?> Reserve);

    /// <summary>The arrival an event 101 stored as `eventId` is; null for a place left or an event without a name.</summary>
    static Arrival? ArrivalOf(Db con, long eventId, JsonObject e) =>
        Py.IsStr(e["direction"]) && (string)e["direction"]! == "enter" && Py.IsStr(e["location_name"]) && Normalise((string)e["location_name"]!) is { Length: > 0 } place
            ? new(place, NumOf(e, "player_x"), NumOf(e, "player_z"), new(() => ReserveAt(con, eventId))) : null;

    /// <summary>The defines of the catalogue's places of `reserves` (none: any) whose English name the title holds as the whole of a place name, those with the longest name only: the title of `the Upper Test
    /// Camp` does not name `Test Camp` too. With `near` (a title's coordinates) a place whose catalogue position is more than 200 m from it is not that place: the coordinates win (#1414). A name that a capitalised word of the title continues (`Test Hill Watchtower` where the catalogue lists `Test Hill` only) is not the place the title means.
    /// The game sends a place's define when the player enters it.</summary>
    static string[] NamedPlaces(IEnumerable<Location> places, string title, long[] reserves, (double X, double Z)? near = null)
    {
        // each word of the title with: whether its token has a capital, ends in punctuation (a comma, a full stop, a closing bracket) and, for its first word, starts with one (an opening bracket): the end of a place name
        var words = title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(t => Normalise(t).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select((w, k) => (Word: w, Capital: t.Any(char.IsLetter) && char.IsUpper(t.First(char.IsLetter)),
                Ends: !char.IsLetterOrDigit(t[^1]), Starts: !char.IsLetterOrDigit(t[0]) && k == 0)))
            .ToArray();
        bool Named(string name)
        {
            var n = name.Split(' ');
            for (var i = 0; i + n.Length <= words.Length; i++)
                if (words.Skip(i).Take(n.Length).Select(w => w.Word).SequenceEqual(n)
                    && !(i > 1 && words[i - 1] is { Capital: true, Ends: false } before && !words[i].Starts && !Joining.Contains(before.Word))  // `Fort <Name>`: the word before is part of the name (not one that ends a phrase: `Test Lake, <Name>`)
                    && !(i + n.Length < words.Length && !words[i + n.Length - 1].Ends && words[i + n.Length] is { Capital: true, Starts: false } next && !Joining.Contains(next.Word)))  // `<Name> Watchtower` (not `<Name> (Test Reserve)`)
                    return true;
            return false;
        }
        var named = places.Where(l => (reserves.Length == 0 || reserves.Contains(l.Reserve)) && Named(l.Name) && (near is not { } n || l.At is not { } at || Math.Sqrt((at.X - n.X) * (at.X - n.X) + (at.Z - n.Z) * (at.Z - n.Z)) <= 200)).ToList();
        var longest = named.Select(l => l.Name.Length).DefaultIfEmpty().Max();
        return [.. named.Where(l => l.Name.Length == longest && l.Define.Length > 0).Select(l => l.Define).Distinct()];
    }

    /// <summary>The words a title writes with a capital that do not continue a place's name: the first word of a sentence, the connectives and the word `reserve`.</summary>
    static readonly HashSet<string> Joining = ["the", "a", "an", "and", "or", "then", "at", "in", "to", "of", "from", "after", "before", "on", "with", "while", "by", "for", "reserve", "lodge", "arrive", "visit", "reach", "enter", "go", "harvest", "spot", "track", "start"];

    /// <summary>Is the hunt of the arrival in one of the zone's reserves (none listed: any)?</summary>
    static bool InReserves(Zone z, Arrival a) => z.Reserves.Length == 0 || a.Reserve.Value is { } here && z.Reserves.Contains(here);

    /// <summary>Is the arrival within 200 m of the zone's point, in its reserves, whatever the place's name?</summary>
    static bool NearPoint(Zone z, Arrival a) =>
        z.Point is { } n && a.X is { } ax && a.Z is { } az && Math.Sqrt((ax - n.X) * (ax - n.X) + (az - n.Z) * (az - n.Z)) <= 200 && InReserves(z, a);

    /// <summary>Does the arrival meet an arrive rule: the exact place of an operator's `arrive; place: NAME` (or, when the title has coordinates, a point near them). A title with coordinates is met by a point
    /// within 200 m of them, in the mission's reserves (none listed: any), whatever the place's name; by the define of the catalogue place whose English name it holds (<see cref="NamedPlaces"/>; only
    /// one that lies near the coordinates), in those reserves; or by the place it names (<see cref="PlaceIn"/>), as the game names its areas, which may be entered more than 200 m from the point, except an
    /// area put relative to the place (`north of <place>`): the coordinates win over a name that only ends like the place's. The prefix of a define is no part of the name. A title without
    /// coordinates is met by the place it names, by the catalogue place whose English name it holds or, in the mission's reserves, by the place it names less strictly (<see cref="PlaceLike"/>).</summary>
    static bool ArrivesAt(Rule r, Arrival a) =>
        r.Tests?.FirstOrDefault(t => t.Check == Check.Place) is { } at ? a.Place == Normalise(at.Place!) || r.Zone is { } w && NearPoint(w, a)
        : r.Zone is { Point: not null } p ? NearPoint(p, a) || PlaceIn(r.Text, Bare(a.Place), notRelative: true) || p.Places.Any(d => Bare(Normalise(d)) == Bare(a.Place)) && InReserves(p, a)
        : PlaceIn(r.Text, a.Place) || r.Zone is { } z && (z.Places.Any(d => Normalise(d) == a.Place) || InReserves(z, a) && PlaceLike(r.Text, a.Place));

    /// <summary>Does an objective with this rule begin at the start place `lodge` (a catalogue location id)? Its name or its define is in the title.</summary>
    bool StartsAt(Rule r, long? lodge) => lodge is { } l && catalogueLocations.TryGetValue(l, out var p) && StartsAt(r, p);

    bool StartsAt(Rule r, Location p) => PlaceIn(r.Text, p.Name) || PlaceIn(r.Text, p.Words);

    /// <summary>Does entering a place (event 101) meet a start objective: the place is the catalogue lodge the title names, by the strict name a hunt's start matches by (<see cref="StartsAt(Rule, long?)"/>)? Only a lodge:
    /// a point of interest or a tower whose name's tail the title holds (<see cref="PlaceIn"/> matches the last words of a place's name) is no start.</summary>
    bool StartedBy(Rule r, Arrival a) => lodgeWords.Contains(a.Place) && catalogueLocations.Values.Any(p => p.Lodge && p.Words == a.Place && StartsAt(r, p));

    readonly HashSet<string> lodgeWords = [];  // the defines of the catalogue's lodges, <see cref="Normalise"/>d: most places entered are none, and meet no start

    /// <summary>An arrive objective no place the server knows can meet: no operator's place, no coordinates, and no catalogue place whose English name or define (<see cref="PlaceLike"/>) the title
    /// holds. The game names more places than the catalogue (its areas): an arrival at one of those is met by the title's words and is reported here all the same.</summary>
    bool NoPlaceMeets(Rule r) => r is { Kind: Kind.Arrive, Zone: { Point: null, Places.Length: 0 } } && !(r.Tests ?? []).Any(t => t.Check == Check.Place) && !catalogueLocations.Values.Any(l => PlaceLike(r.Text, l.Words));

    /// <summary>Read the catalogue's missions and groups (a community server; none without a catalogue file).</summary>
    void LoadMissions()
    {
        foreach (var loc in Arr(G(application, "locations", null)).OfType<JsonObject>().Where(l => TryKey(l["id"], out _)))
            if (Py.Str(G(loc, "name", "")) is var placeName && Py.Str(G(loc, "define", "")) is var define && Normalise(placeName + define).Length > 0)
                catalogueLocations[Py.L(loc["id"])] = new(TryKey(loc["reserve"], out _) ? Py.L(loc["reserve"]) : -1, Normalise(placeName), define, Normalise(define), Py.Str(G(loc, "type", "")) == "LODGE",
                    loc["pos"] is JsonObject at && Py.IsNum(at["x"]) && Py.IsNum(at["z"]) ? (Py.D(at["x"]), Py.D(at["z"])) : null);
        lodgeWords.UnionWith(catalogueLocations.Values.Where(l => l.Lodge).Select(l => l.Words));
        var names = species.Where(s => s.Key < 100 && Py.IsStr(s.Value["name"]))  // a variant (100 and up) is its species'
            .Select(s => (Id: s.Key, Name: Normalise(((string)s.Value["name"]!).Split(" (")[0]))).Where(s => s.Name.Length > 0)
            .OrderByDescending(s => s.Name.Length).ToList();  // the longest name wins: "mule deer" before "deer"

        var towers = Arr(G(application, "locations", null)).OfType<JsonObject>()
            .Where(l => Py.IsStr(l["type"]) && (string)l["type"]! == "HUNTING_TOWER" && Py.IsStr(l["name"]) && Py.IsStr(l["define"]) && TryKey(l["reserve"], out _)
                        && l["pos"] is JsonObject pos && Py.IsNum(pos["x"]) && Py.IsNum(pos["z"]))
            .Select(l => (Py.L(l["reserve"]), Reader.Words((string)l["name"]!), (string)l["define"]!, Py.D(l["pos"]!["x"]), Py.D(l["pos"]!["z"])));
        var reader = new Reader(names, items.Values, reserves, towers, Weapons);
        // a plural of a species name (`two Snowshoe Hares`, `two Red Foxes`) is read as the name
        var plural = names.Count == 0 ? null : new Regex(@"\b(" + string.Join('|', names.Select(n => Regex.Escape(n.Name))) + @")e?s\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // the permitted ammunition of each species by its typical id: the catalogue's lists (the connect lists the game checks a kill with are read later)
        var permits = Arr(G(application, "species", null)).OfType<JsonObject>().Where(s => Py.L(s["id"]) is >= 0 and < 100)
            .ToDictionary(s => Py.L(s["id"]), s => Arr(G(s, "ethicalAmmo", null)).Select(Py.L).ToHashSet());
        Rule RuleOf(string title, long[]? own = null, long[]? named = null, bool singleHunt = false, long[]? places = null, bool daily = false)
        {
            var ordered = OrderedWord.Match(title);
            var rest = title[ordered.Length..];
            var lead = AtAny.Match(rest);
            rest = rest[lead.Length..];
            var orSpot = daily ? OrSpotOne.Match(rest) : Match.Empty;  // a daily template's words only: in a catalogue title they are stop words, and it asks for a clue alone
            if (orSpot.Success)
                rest = rest.Remove(orSpot.Index, orSpot.Length);
            var body = lead.Groups["r"].Success ? rest.TrimEnd().TrimEnd('.') + " in " + lead.Groups["r"].Value : rest;  // the reserve is read like one at the end of the title
            var text = Normalise(body);
            var animals = body;  // the title as its animals are read, plurals as names (a place keeps its words)
            foreach (var (word, name) in Plurals)
                animals = word.Replace(animals, name);
            animals = plural?.Replace(animals, "$1") ?? animals;
            var first = text.Split(' ')[0];
            var kind = first switch
            {
                "harvest" or "take" or "kill" => Kind.Harvest,
                "spot" => Kind.Spot,
                "arrive" or "visit" or "walk" => Kind.Arrive,
                "head" or "go" or "travel" or "make" when GoTo.IsMatch(text) => Kind.Arrive,
                "start" => Kind.Start,
                "begin" when text.StartsWith("begin at ", StringComparison.Ordinal) => Kind.Start,
                "find" or "collect" or "pick" or "gather" when PresentWord.IsMatch(text) && !TrackWord.IsMatch(text) => Kind.Pickup,
                "locate" or "id" or "identify" or "find" or "register" when TrackWord.IsMatch(text) => Kind.Track,
                _ => Kind.Other,
            };
            var words = " " + Normalise(animals);
            long? species = names.Where(x => words.Contains(" " + x.Name, StringComparison.Ordinal)).Select(x => (long?)x.Id).FirstOrDefault();
            long? gender = Reader.FemaleWord.IsMatch(text) ? (long?)1 : Reader.MaleWord.IsMatch(text) ? (long?)0 : null;
            Test[] tests = [];
            var left = "";
            if (kind is Kind.Harvest or Kind.Spot)
                (tests, left) = reader.Read(animals, own, named, singleHunt || OneHunt.IsMatch(title), places, kind == Kind.Spot);  // a spot's ordinal says nothing, except `a second` or `a third` right before the animal; those and `another` are counted in the hunt when the title or mission says one hunt
            else if (kind == Kind.Track)
                (tests, left) = reader.ReadClue(animals, own, singleHunt || OneHunt.IsMatch(title));
            else if (kind == Kind.Pickup)
            {
                (tests, left) = ReadPickup(text);
                (species, gender) = (null, null);
            }
            if (tests.Any(t => t.Check == Check.Species))
                species = null;  // several species, a short name or "any animal except ...": the test decides, not the first name found
            else if (species is null && gender is not null && own is [var only] && kind is Kind.Harvest or Kind.Spot or Kind.Track)
                species = only;  // `an airborne rooster` in the mission of one species: that species
            // a spot has no weapon, hit or harvest: only its stand, its reserve, its place, its species, its coat and its name can be checked
            if (kind == Kind.Spot)
                left = string.Join(' ', tests.Where(t => t.Check is not (Check.Stand or Check.Reserve or Check.Place or Check.Named or Check.Species or Check.Coat or Check.NotCoat or Check.Different)).Select(t => t.Check.ToString().ToLowerInvariant()).Prepend(left)).Trim();
            // a title that names ammunition accepts the animal's permitted rounds only, unless it names none the animal permits (the objective would be impossible: it stays as the title says)
            if (kind == Kind.Harvest && tests.FirstOrDefault(t => t.Check == Check.Ammo) is { Ids: { } rounds } && !tests.Any(t => t.Check is Check.Permitted or Check.NotAmmo))
            {
                HashSet<long> animal = species is { } one ? [one] : tests.FirstOrDefault(t => t.Check == Check.Species)?.Ids ?? [.. own ?? []];
                if ((animal.Count > 0 ? animal.Select(s => ((s % 100) + 100) % 100) : permits.Keys).Any(s => permits.TryGetValue(s, out var list) && list.Overlaps(rounds)))
                    tests = [.. tests, new Test(Check.Permitted)];
            }
            // `or spot one` is read for a clue objective one event finishes: a count of clues or animals has no place for a spot
            if (orSpot.Success && (kind != Kind.Track || tests.Any(IsCount)))
                left = (left + " or spot one").TrimStart();
            tests = InReserves(kind, tests, places);
            var point = Reader.PointOf(body);  // a title with coordinates is met near them or by the define of the place it names, not by an area whose name only ends like it (`Test Hill Watchtower` is not `Test Hill`)
            return new Rule(kind, species, gender, ordered.Success, text, tests, left.Length > 0, left, kind == Kind.Arrive ? new Zone(point, places ?? [], NamedPlaces(catalogueLocations.Values, title, places ?? [], point)) : null,
                            OrSpot: orSpot.Success);
        }

        // single-player missions: those the catalogue marks so, and those of a group whose title says single player (the missions of group "... Travel Missions (Single Player)" carry no mark of their own)
        var soloGroups = Arr(G(application, "mission_groups", null)).OfType<JsonObject>().Where(g => SinglePlayer.IsMatch(Py.Str(G(g, "title", "")))).SelectMany(g => Ids(g["missions"])).ToHashSet();
        foreach (var d in Arr(G(application, "missions", null)).OfType<JsonObject>())
        {
            if (!TryKey(d["id"], out var id))
                continue;
            long gm = 0, em = 0;
            foreach (var text in Arr(d["rewards"]).OfType<JsonObject>().Select(r => Py.IsStr(r["text"]) ? (string)r["text"]! : ""))
                if (Reward.Match(text) is { Success: true } paid && long.TryParse(paid.Groups[1].Value, out var amount))
                    if (paid.Groups[2].Value.Equals("gm", StringComparison.OrdinalIgnoreCase)) gm += amount;
                    else em += amount;
            var listed = Ids(d["species"]).Select(x => x % 100).Distinct().ToArray();
            var mentioned = reader.WeaponsIn(Py.Str(G(d, "desc", "")));  // the weapons the mission's text names
            Rule Build(string title)
            {
                var rule = RuleOf(title, listed, mentioned, Py.Truthy(d["singleExpedition"]), Ids(d["reserves"]));  // a named animal's title names no species: the mission's own one does
                return rule.Species is null && listed.Length == 1 && (rule.Tests ?? []).Any(t => t.Check == Check.Named) ? rule with { Species = listed[0] } : rule;
            }
            var objectives = Arr(d["objectives"]).OfType<JsonObject>().Where(o => TryKey(o["id"], out _))
                .Select(o => new Objective(Py.L(o["id"]), Py.Str(G(o, "title", "")), Build(Py.Str(G(o, "title", ""))))).ToArray();
            var single = Py.Truthy(d["singleplayer"]) || soloGroups.Contains(id);
            missions[id] = new MissionDef(id, Py.Str(G(d, "title", "")), Py.Truthy(d["singleExpedition"]), [.. Ids(d["dependencies"]).Except(Beginner)], gm, em,
                [.. objectives.Select((o, i) => o with { Rule = Settle(Order(o.Rule, o.Title, objectives[..i]), objectives[..i].Select(p => p.Rule)) with { Asks = AsksHarvest(o.Title), Mission = true, Solo = single } })],
                Ids(d["reserves"]), d["rewards"], Solo: single);
        }
        foreach (var g in Arr(G(application, "mission_groups", null)).OfType<JsonObject>().Where(g => TryKey(g["id"], out _)))
            missionGroups[Py.L(g["id"])] = Ids(g["missions"]);
        LoadDailyMissions(title => Settle(RuleOf(title, daily: true), []));
        communityRule = title => Settle(RuleOf(title), []);
        eventInForce = EventInForceOf(Seasonal);
        LoadEventMissions();
    }

    // ---- the missions of events (#2288): hidden and not activatable while their event isn't running

    readonly Dictionary<string, long[]> eventMissions = [];  // facts event → its missions, those of its packs included
    readonly Dictionary<string, HashSet<long>> hiddenWhile = [];  // the running event → the missions of the other events
    HashSet<long> hiddenWithoutEvent = [];  // every mission of an event

    /// <summary>What the facts file's events name that the catalogue lacks (`missions`, `mission_packs`); empty for none, and for a catalogue without missions.</summary>
    public string UnknownEventMissions { get; private set; } = "";

    void LoadEventMissions()
    {
        List<string> unknown = [];
        foreach (var name in facts.EventNames)
        {
            var (own, packs) = (Ids(facts.EventOf(name)?["missions"]), Ids(facts.EventOf(name)?["mission_packs"]));
            eventMissions[name] = [.. own.Concat(packs.SelectMany(p => missionGroups.GetValueOrDefault(p, []))).Distinct()];
            unknown.AddRange(own.Where(m => !missions.ContainsKey(m)).Select(m => $"events.{name}: mission {m}"));
            unknown.AddRange(packs.Where(p => !missionGroups.ContainsKey(p)).Select(p => $"events.{name}: mission pack {p}"));
        }
        hiddenWithoutEvent = [.. eventMissions.Values.SelectMany(m => m)];
        foreach (var (name, own) in eventMissions)
            hiddenWhile[name] = [.. hiddenWithoutEvent.Except(own)];
        if (missions.Count > 0)
            UnknownEventMissions = string.Join(", ", unknown);
    }

    /// <summary>For the operator, at the start and after a change of the `event` setting: per event of the facts file that lists missions, their ids and its pack ids (hidden or not, so that a wrong id shows before the event ends) and what it hides now, and a warning for each mission of no event that needs one of them
    /// (it stays locked while that one is hidden); first a warning when the setting's event is none of the facts file's. Empty for a catalogue without missions.</summary>
    public IEnumerable<string> EventMissionLines()
    {
        if (missions.Count == 0)
            yield break;
        if (Seasonal is { } set && !eventMissions.ContainsKey(set.Name))
            yield return $"event missions: WARNING the facts file has no event {set.Name}: the missions of every event are hidden";
        var hidden = HiddenMissions();
        foreach (var (name, own) in eventMissions)
        {
            if (own.Length == 0)
                continue;
            var count = own.Count(id => missions.ContainsKey(id) && hidden.Contains(id));
            var packs = missionGroups.Where(g => g.Value.Any(own.Contains) && g.Value.All(hidden.Contains)).Select(g => g.Key).Order().ToList();
            static string Listed(IEnumerable<long> ids) => ids.Any() ? string.Join(", ", ids.Order()) : "none";
            yield return $"events.{name}: missions {Listed(own)}; mission packs {Listed(Ids(facts.EventOf(name)?["mission_packs"]))}; hides {count} missions now, packs left out: {Listed(packs)}";
            foreach (var m in missions.Values.Where(m => !hiddenWithoutEvent.Contains(m.Id)).OrderBy(m => m.Id))
                foreach (var needed in m.Dependencies.Where(own.Contains))
                    yield return $"events.{name}: WARNING mission {m.Id}, which no event names, needs mission {needed} of the event: it is locked while that one is hidden";
        }
    }

    long[] MissionsOfEvent(string name) => eventMissions.GetValueOrDefault(name, []);

    /// <summary>The missions that are hidden now: those of every event but the one that is running (<see cref="SeasonalEvent.Running"/>). Their rows stay and are still judged (a harvest made before the
    /// event's end may be reported after it); they are not listed, not activated and place no animals. The same set object as long as the same event runs.</summary>
    HashSet<long> HiddenMissions() => Seasonal is { } e && e.Running(Clock()) && hiddenWhile.TryGetValue(e.Name, out var hidden) ? hidden : hiddenWithoutEvent;

    /// <summary>Takes the hidden missions out of a catalogue reply (`missions`, `mission_groups`): a pack left without a mission goes too. True when something was taken out.</summary>
    static bool HideMissions(JsonObject reply, HashSet<long> hidden)
    {
        if (hidden.Count == 0)
            return false;
        bool Gone(JsonNode? id) => TryKey(id, out _) && hidden.Contains(Py.L(id));
        var changed = false;
        if (reply["missions"] is JsonArray list)
            for (var i = list.Count - 1; i >= 0; i--)
                if (list[i] is JsonObject m && Gone(m["id"]))
                {
                    list.RemoveAt(i);
                    changed = true;
                }
        if (reply["mission_groups"] is JsonArray groups)
            for (var i = groups.Count - 1; i >= 0; i--)
                if (groups[i] is JsonObject g && g["missions"] is JsonArray ids)
                {
                    var before = ids.Count;
                    for (var j = ids.Count - 1; j >= 0; j--)
                        if (Gone(ids[j]))
                            ids.RemoveAt(j);
                    if (ids.Count == before)
                        continue;
                    changed = true;
                    if (ids.Count == 0)
                        groups.RemoveAt(i);
                }
        return changed;
    }

    volatile Tuple<byte[], HashSet<long>, Shelf, byte[]>? visibleCatalogue;

    /// <summary>The catalogue file without the hidden missions and with the store in force (<see cref="Restock"/>), made once per file, running event and `store_items` (the same bytes, so that <see cref="Localized"/> keeps its replies); the file itself when it has nothing of them.</summary>
    public byte[] VisibleCatalogue(byte[] catalogue)
    {
        var (hidden, shelf) = (HiddenMissions(), Shop);
        if (visibleCatalogue is { } made && ReferenceEquals(made.Item1, catalogue) && ReferenceEquals(made.Item2, hidden) && ReferenceEquals(made.Item3, shelf))
            return made.Item4;
        var visible = catalogue;
        try
        {
            if (JsonNode.Parse(catalogue) is JsonObject parsed && (HideMissions(parsed, hidden) | Restock(parsed)))  // both, never short-circuit
                visible = Py.DumpBytes(parsed);
        }
        catch (System.Text.Json.JsonException)
        {
            // not a plain JSON reply (a callback around it): left as it is, as Localized does
        }
        visibleCatalogue = Tuple.Create(catalogue, hidden, shelf, visible);
        return visible;
    }

    static long[] Ids(JsonNode? n) => [.. Arr(n).Where(x => TryKey(x, out _)).Select(Py.L).Distinct()];

    static readonly Regex SinglePlayer = new(@"\bsingle[ -]?player\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The Whitetail Deer missions 0, 1 and 2 (track, spot, harvest) that open most packs in the original: no mission needs them here, the community's players are not beginners (#1012).</summary>
    static readonly long[] Beginner = [0, 1, 2];

    static JsonArray List(IEnumerable<long> ids) => new([.. ids.Select(i => (JsonNode?)i)]);

    // ---- the account's rows

    /// <summary>The account's mission rows and switches exist. The first time (no `mission_prefs` row) they come from the restored mission page
    /// (`Mission_missions.json` of `extras`): `completed` and `active` with the finished objectives of `states`, the three switches and the favourite
    /// mission packs; ids without a definition are kept as they are. `available` is never stored. A restored completed mission is marked as restored (`kept` is `*`), a restored
    /// active one keeps its finished objectives (`kept`), and the events up to `before` (default: the last one) are not the missions': they are older than the rows.
    /// Call inside a transaction.</summary>
    public static void EnsureMissions(Db con, long? before = null)
    {
        if (con.Scalar("SELECT 1 FROM mission_prefs WHERE account_id = $a") is not null)
            return;
        var prefs = new JsonObject { ["favourites"] = new JsonArray() };
        foreach (var key in Switches)
            prefs[key] = 0;
        if (con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = ?", MissionsPath) is string text && JsonNode.Parse(text) is JsonObject saved)
        {
            foreach (var key in Switches)
                prefs[key] = Py.Truthy(saved[key]) ? 1 : 0;
            prefs["favourites"] = List(Ids(saved["favourites"]));
            var (completed, seen) = (Ids(saved["completed"]), before ?? LastEvent(con));
            foreach (var id in completed)
                con.Exec("INSERT INTO missions (account_id, mission_id, state, objectives, since, seen, kept) VALUES ($a, ?, 3, '[]', NULL, ?, ?)", id, seen, RestoredMark);
            foreach (var id in Ids(saved["active"]).Except(completed))
            {
                var done = Py.Dumps(List(Ids((saved["states"] as JsonObject)?[id.ToString()] is JsonObject st ? st["objectives"] : null)));
                con.Exec("INSERT INTO missions (account_id, mission_id, state, objectives, since, seen, kept, earlier) VALUES ($a, ?, 2, ?, ?, ?, ?, ?)", id, done, seen, seen, done, done);
            }
        }
        con.Exec("INSERT INTO mission_prefs (account_id, body) VALUES ($a, ?)", Py.Dumps(prefs));
    }

    static JsonObject PrefsOf(Db con) => Parse(con.Scalar("SELECT body FROM mission_prefs WHERE account_id = $a")!);

    static void SetPref(Db con, string key, JsonNode value)
    {
        var prefs = PrefsOf(con);
        prefs[key] = value;
        con.Exec("UPDATE mission_prefs SET body = ? WHERE account_id = $a", Py.Dumps(prefs));
    }

    /// <summary>The rows by mission id: state (2 active, 3 completed) and the finished objective ids in the order they were finished.</summary>
    static Dictionary<long, (long State, List<long> Done)> MissionRows(Db con) =>
        con.Rows("SELECT mission_id, state, objectives FROM missions WHERE account_id = $a ORDER BY mission_id")
            .ToDictionary(r => (long)r[0], r => ((long)r[1], Ids(JsonNode.Parse((string)r[2])).ToList()));

    /// <summary>The account's rows and switches for a reply that writes nothing, read in one snapshot that waits for no writer (#1159: they began `BEGIN IMMEDIATE`, so each queued behind a heartbeat's or a harvest's transaction, and a player's missions page
    /// or hunt reply was the next one it held up). Only an account without its rows yet (<see cref="EnsureMissions"/> writes them the first time) takes the write lock, once.</summary>
    static (Dictionary<long, (long State, List<long> Done)> Rows, JsonObject Prefs) ReadMissions(Db con, Action? alsoRead = null)
    {
        con.BeginRead();
        if (con.Scalar("SELECT 1 FROM mission_prefs WHERE account_id = $a") is null)
        {
            con.Commit();
            con.Begin();
            EnsureMissions(con);
        }
        var read = (MissionRows(con), PrefsOf(con));
        alsoRead?.Invoke();  // in the same snapshot
        con.Commit();
        return read;
    }

    /// <summary>The missions with a definition that are not hidden (<see cref="HiddenMissions"/>), not started, and whose dependencies are all completed.</summary>
    IEnumerable<MissionDef> Available(Dictionary<long, (long State, List<long> Done)> rows, HashSet<long> hidden) =>
        missions.Values.Where(m => !hidden.Contains(m.Id) && !rows.ContainsKey(m.Id) && m.Dependencies.All(d => rows.TryGetValue(d, out var r) && r.State == 3)).OrderBy(m => m.Id);

    /// <summary>What a row remembers besides its objectives: `Since`, the last event before the mission was activated here (null: not known, the row is older than schema 30);
    /// `Seen`, the last event the mission's progress is not owed from (the harvests after it are the ones to check); `Kept`, the finished objectives a restore brought, or a harvest of an animal
    /// another member shot (<see cref="HarvesterEvent"/>) finished (a JSON list), or `*` for a mission completed before the restore: those are never checked or reopened, no event of the account's
    /// stands behind them; `Earlier`, the objectives finished before `Seen` (a JSON list): no harvest after it finished them.</summary>
    sealed record Mark(long? Since, long Seen, string Kept, string Earlier, string? Counts = null)
    {
        public bool Restored => Kept == RestoredMark;
        public long[] KeptIds => Restored ? [] : Ids(JsonNode.Parse(Kept));
        public long[] EarlierIds => Ids(JsonNode.Parse(Earlier));
    }

    const string RestoredMark = "*";

    static Dictionary<long, Mark> Marks(Db con) =>
        con.Rows("SELECT mission_id, since, seen, kept, earlier, counts FROM missions WHERE account_id = $a")
            .ToDictionary(r => (long)r[0], r => new Mark(r[1] as long?, (long)r[2], (string)r[3], (string)r[4], r[5] as string));

    /// <summary>The store item "Reset All Missions" (#1317): buying it resets the account's missions (<see cref="ResetMissions"/>) and delivers nothing.</summary>
    // It takes effect at the purchase, unlike the Resume Streak card: the original's scripts have no use button for it.
    internal const long MissionResetItem = 221;

    /// <summary>Every regular mission of the account goes back to not started, active ones with their progress too: the rows are deleted, so a mission is available again when its dependencies are, and its reward is paid
    /// again when it is completed again (a reward is paid at completion and remembered nowhere). The personal missions of the facts file's events (`events.<name>.missions` and the missions of `mission_packs`, any event of the file, running or not) are not regular
    /// missions and keep their rows. Rewards paid stay, and so do the switches, the favourites, the daily missions, the challenges and the events' community missions.
    /// A restore's saved states are read first, else the first mission call would bring them back. Call inside a transaction.</summary>
    void ResetMissions(Db con)
    {
        EnsureMissions(con);
        var kept = facts.EventNames.SelectMany(MissionsOfEvent).Distinct();
        con.Exec("DELETE FROM missions WHERE account_id = $a AND mission_id NOT IN (SELECT value FROM json_each(?))", Py.Dumps(List(kept)));
    }

    /// <summary>The mission becomes active; its progress counts the events after `at` (default: the last one stored).</summary>
    static void Activate(Db con, long id, long? at = null)
    {
        var seen = at ?? LastEvent(con);
        con.Exec("INSERT INTO missions (account_id, mission_id, state, objectives, since, seen) VALUES ($a, ?, 2, '[]', ?, ?)", id, seen, seen);
    }

    // ---- the replies

    /// <summary>Mission/missions of the account; null when the catalogue has no missions (the empty reply of EmptyReplies stands).</summary>
    public byte[]? MissionsReply(long account)
    {
        if (missions.Count == 0)
            return null;
        using var con = Con(account);
        var (rows, prefs) = ReadMissions(con);
        var hidden = HiddenMissions();
        var available = Available(rows, hidden).Select(m => m.Id).ToList();
        var states = new JsonObject();
        foreach (var id in available)
            states[id.ToString()] = new JsonObject { ["state"] = 1 };
        // a hidden mission that is active is left out, so that it does not count towards the active ones; a completed one stays, as the number of completed missions does
        var active = rows.Where(r => r.Value.State == 2 && !hidden.Contains(r.Key)).Select(r => r.Key).ToList();
        foreach (var (id, (state, done)) in rows)
            if (state == 3 || !hidden.Contains(id))
                states[id.ToString()] = state == 3 ? new JsonObject { ["state"] = 3 } : new JsonObject { ["state"] = 2, ["objectives"] = List(done) };
        var reply = new JsonObject
        {
            ["available"] = List(available), ["active"] = List(active),
            ["completed"] = List(rows.Where(r => r.Value.State == 3).Select(r => r.Key)), ["states"] = states,
        };
        foreach (var key in Switches)
            reply[key] = prefs[key]!.DeepClone();
        reply["favourites"] = prefs["favourites"]!.DeepClone();
        reply[ReserveBox.Pref] = Py.Truthy(prefs[ReserveBox.Pref]);  // the box "Only this reserve" (ReserveBox.cs) and the hunt it filters by
        reply["hunt_reserve"] = HuntReserve(con);
        return Py.DumpBytes(reply);
    }

    /// <summary>One of the page's writes (`activate`, `activate_all_available`, `update_automatic_activation`, `update_activate_only_favourite`,
    /// `update_hide_completed_favourite`, `update_favourite`, `update_only_this_reserve`): true when it was done, false for a mission that is not available,
    /// a group id that is no number or a box value that is not `true` or `false`; null when the catalogue has no missions.</summary>
    public bool? MissionCall(long account, string call, byte[] formBody)
    {
        if (missions.Count == 0)
            return null;
        var form = Py.ParseQs(Encoding.UTF8.GetString(formBody));
        static bool Yes(string v) => v is "true" or "1";
        using var con = Con(account);
        con.Begin();
        EnsureMissions(con);
        var rows = MissionRows(con);
        var ok = true;
        switch (call)
        {
            case "activate":
                ok = long.TryParse(Form1(form, "mission_id"), out var id) && Available(rows, HiddenMissions()).Any(m => m.Id == id);
                if (ok)
                    Activate(con, id);
                break;
            case "activate_all_available":
                foreach (var m in Available(rows, HiddenMissions()))
                    Activate(con, m.Id);
                break;
            case "update_favourite":
                ok = long.TryParse(Form1(form, "group_id"), out var group);
                if (ok)
                {
                    var favourites = Ids(PrefsOf(con)["favourites"]).Where(g => g != group);
                    SetPref(con, "favourites", List(Yes(Form1(form, "is_favourite")) ? favourites.Append(group) : favourites));
                }
                break;
            case ReserveBox.Call:
                var only = Form1(form, ReserveBox.Pref);
                ok = only is "true" or "false";
                if (ok)
                    SetPref(con, ReserveBox.Pref, only == "true" ? 1 : 0);
                break;
            default:
                var key = call["update_".Length..] switch { "automatic_activation" => Switches[0], var other => other };
                SetPref(con, key, Yes(Form1(form, key)) ? 1 : 0);
                break;
        }
        con.Commit();
        return ok;
    }

    static readonly Regex Tag = new("<[^>]*>", RegexOptions.CultureInvariant), Spaces = new(@"\s+", RegexOptions.CultureInvariant);

    static string Unmarked(string html) => WebUtility.HtmlDecode(Spaces.Replace(Tag.Replace(html, " "), " ").Trim());

    // ---- the counts: how far an open objective is whose rule counts (`Within`, `Each`, `SameShot`, `Different`, several clues of an animal). `missions.counts` and the daily mission's `counts`
    // hold an entry per objective id: `n` the count, or `u` the second each counted event or animal stops counting at (a rule with a time window); `h` the first event of the hunt, for a count
    // that a new hunt ends. A count is never added up here: it is what the judge counts for the latest event that meets the rest of the rule.

    /// <summary>A count that only grows while its hunt lasts (the clues of one animal, the harvests of one shot): the furthest of the hunt is kept, not the latest.</summary>
    static bool KeepsBest(Test counted) => counted.Check is Check.Clue or Check.SameShot;

    /// <summary>Takes the reading of one event into the entry of the counted objective `o`; true when that changed `counts`.</summary>
    static bool Tally(JsonObject counts, Objective o, Reading read, long hunt)
    {
        var (counted, key) = (CountOf(o.Rule)!, o.Id.ToString(CultureInfo.InvariantCulture));
        var old = counts[key] as JsonObject;
        if (KeepsBest(counted) && (read.Count == 0 || old?["n"] is { } n && old["h"] is { } h && Py.L(h) == hunt && Py.L(n) >= read.Count))
            return false;
        if (read.Count == 0)
            return counts.Remove(key);
        var entry = new JsonObject();
        if (read.Until is { } until)
            entry["u"] = new JsonArray([.. until.Select(u => (JsonNode?)u)]);
        else
            entry["n"] = read.Count;
        if (!counted.Across)
            entry["h"] = hunt;
        if (old is not null && Py.Dumps(old) == Py.Dumps(entry))
            return false;
        counts[key] = entry;
        return true;
    }

    /// <summary>The counts of `m` after the event `read`: every open counted objective it counts for takes its reading, whether or not the event went to an earlier objective; a finished one (`done`) drops
    /// its entry. `after` is the last event the progress is not owed from, `hunt` gives the first event of the account's latest hunt. True when `counts` changed.</summary>
    static bool CountInto(JsonObject counts, MissionDef m, List<long> done, Recorded read, long after, Func<long> hunt)
    {
        var changed = false;
        foreach (var o in m.Objectives)
            if (done.Contains(o.Id))
                changed |= counts.Remove(o.Id.ToString(CultureInfo.InvariantCulture));
            else if (o.Rule.Kind == read.Kind && Counts(o.Rule, read.Hand) && read.Read(o.Rule, after) is { } reading)
                changed |= Tally(counts, o, reading, hunt());
        return changed;
    }

    /// <summary>The stored counts of the account's mission rows that have any.</summary>
    static Dictionary<long, JsonObject> CountsOf(Db con) =>
        con.Rows("SELECT mission_id, counts FROM missions WHERE account_id = $a AND counts IS NOT NULL").ToDictionary(r => (long)r[0], r => Parse(r[1]));

    /// <summary>The reply member `objective_counts`: per objective of the mission `{count, target}`, null for one that counts nothing or is finished; null (the member is left out) when the mission has no open
    /// counted objective. `count` is 0 up to one short of `target` (an unfinished objective never shows its target): nothing from an earlier hunt for a count of one hunt, and no event whose window is over.</summary>
    static JsonArray? CountsOnPage(MissionDef m, List<long> done, JsonObject? counts, long hunt, double now)
    {
        JsonArray? list = null;
        for (var i = 0; i < m.Objectives.Length; i++)
        {
            var o = m.Objectives[i];
            if (done.Contains(o.Id) || CountOf(o.Rule) is not { } counted)
                continue;
            var target = (long)counted.Min;
            var entry = counts?[o.Id.ToString(CultureInfo.InvariantCulture)] as JsonObject;
            var count = entry is null || entry["h"] is { } h && Py.L(h) < hunt ? 0 : entry["u"] is JsonArray until ? until.Count(u => Py.D(u) >= now) : entry["n"] is { } n ? Py.L(n) : 0;
            list ??= new JsonArray(new JsonNode?[m.Objectives.Length]);
            list[i] = new JsonObject { ["count"] = Math.Min(count, target - 1), ["target"] = target };
        }
        return list;
    }

    /// <summary>The website's missions page (GET /account/missions): `missions` (every definition: id, title, desc without its tags, state `active`, `available`, `completed` or `locked`,
    /// objective titles and `objectives_done` (one flag per objective: the account holds it, all for a completed one), `objective_weapons` (one list per objective of the weapons it accepts, one name per weapon, empty for an objective that names none: <see cref="WeaponsOnPage"/>), `needs` (the titles of the missions it depends on that are not completed yet, `#<id>` for one with no definition: why a `locked` one is locked; a restored active or completed mission may carry some too), `placed` (the reserves where the server places an animal for an open objective of an active mission when a hunt starts, <see cref="OpenNamedAnimals"/>; for a single-hunt mission the objectives open once that start has forgotten its progress, <see cref="MissionLaunch"/>; empty for any other mission), reward text, and the first reserve, species and weapon name its filter lists name, "" for none), `groups` (id, title, desc, favourite, mission ids in order),
    /// `completed`, and the three switches. A single-player mission (<see cref="Rule.Solo"/>: nothing made in a multiplayer game finishes it) has `solo` true, in every state; the member is absent otherwise. An active mission with an open counted objective also has `objective_counts` (<see cref="CountsOnPage"/>). The titles, descriptions and objectives are in the language `lang` names (<see cref="MissionTexts"/>; English for none or one without texts); the rules never read them. Null when the catalogue has no missions.</summary>
    // The lock lists are for the website only: the in-game missions page works a locked mission out of the catalogue's `dependencies` itself and lists the titles to complete.
    public JsonObject? WebMissions(long account, string? lang = null)
    {
        if (missions.Count == 0)
            return null;
        lang = MissionTexts.Code(lang);  // the request's language, read once: each text asks for it again
        using var con = Con(account);
        Dictionary<long, JsonObject> counts = [];
        var hunt = 0L;
        var (rows, prefs) = ReadMissions(con, () => (counts, hunt) = (CountsOf(con), LatestHunt(con)));
        var now = Clock();
        var hidden = HiddenMissions();
        var available = Available(rows, hidden).Select(m => m.Id).ToHashSet();
        string T(string key, string english) => Texts.Text(lang, key, english);
        string First(JsonNode? ids, Func<long, string?> name) => Ids(ids).Select(name).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? "";
        string Named(Dictionary<long, JsonObject> from, long id) => from.GetValueOrDefault(id) is { } o ? Py.Str(G(o, "name", "")).Split(" (")[0] : "";
        var favourites = Ids(prefs["favourites"]);
        var list = new JsonArray([.. Arr(G(application, "missions", null)).OfType<JsonObject>().Where(d => TryKey(d["id"], out _) && missions.ContainsKey(Py.L(d["id"])) && !hidden.Contains(Py.L(d["id"]))).Select(d =>
        {
            var id = Py.L(d["id"]);
            var mission = new JsonObject
            {
                ["id"] = id, ["title"] = T($"m{id}.title", Py.Str(G(d, "title", ""))), ["desc"] = Unmarked(T($"m{id}.desc", Py.Str(G(d, "desc", "")))),
                ["state"] = rows.TryGetValue(id, out var r) ? r.State == 3 ? "completed" : "active" : available.Contains(id) ? "available" : "locked",
                ["objectives"] = new JsonArray([.. missions[id].Objectives.Select(o => (JsonNode?)T($"m{id}.o{o.Id}", o.Title))]),
                // beside `objectives` (titles), not inside it: a launcher of an earlier release reads `objectives` as strings
                ["objectives_done"] = new JsonArray([.. missions[id].Objectives.Select(o => (JsonNode?)(rows.TryGetValue(id, out var row) && (row.State == 3 || row.Done.Contains(o.Id))))]),
                // the weapons each objective that names one accepts, one list per objective (empty for the others): beside `objectives`, as `objectives_done` is
                ["objective_weapons"] = new JsonArray([.. missions[id].Objectives.Select(o => (JsonNode?)new JsonArray([.. WeaponsOnPage(o.Rule).Select(n => (JsonNode?)n)]))]),
                ["needs"] = new JsonArray([.. missions[id].Dependencies.Where(n => !(rows.TryGetValue(n, out var done) && done.State == 3)).Select(n => (JsonNode?)(missions.TryGetValue(n, out var dep) ? T($"m{n}.title", dep.Title) : $"#{n}"))]),
                // single hunt: as the next hunt will start the mission, with no objective done, because the start of a hunt forgets what such a mission had done
                ["placed"] = new JsonArray([.. (r.State == 2 ? OpenNamedAnimals(missions[id], missions[id].SingleExpedition ? [] : r.Done) : []).Select(a => reserves.GetValueOrDefault(a.Animal.Reserve)).OfType<string>().Distinct().Select(n => (JsonNode?)n)]),
                ["reward"] = string.Join(", ", RewardLines(d["rewards"], EventOfMission(id), r.State != 3).Select(l => l.Text)),
                ["reserve"] = First(d["reserves"], i => reserves.GetValueOrDefault(i)), ["species"] = First(d["species"], i => Named(species, i)),
                ["weapon"] = First(d["weapons"], i => Named(items, i)),
            };
            if (missions[id].Solo)
                mission["solo"] = true;
            if (r.State == 2 && CountsOnPage(missions[id], r.Done, counts.GetValueOrDefault(id), hunt, now) is { } far)
                mission["objective_counts"] = far;
            return (JsonNode?)mission;
        })]);
        var groups = new JsonArray([.. Arr(G(application, "mission_groups", null)).OfType<JsonObject>().Where(g => TryKey(g["id"], out _) && (Ids(g["missions"]) is var ids && (ids.Length == 0 || ids.Any(i => !hidden.Contains(i))))).Select(g => (JsonNode?)new JsonObject
        {
            ["id"] = Py.L(g["id"]), ["title"] = T($"g{Py.L(g["id"])}.title", Py.Str(G(g, "title", ""))), ["desc"] = Unmarked(T($"g{Py.L(g["id"])}.desc", Py.Str(G(g, "desc", "")))),
            ["favourite"] = favourites.Contains(Py.L(g["id"])), ["missions"] = List(Ids(g["missions"]).Where(i => !hidden.Contains(i))),
        })]);
        var reply = new JsonObject { ["missions"] = list, ["groups"] = groups, ["completed"] = rows.Count(r => r.Value.State == 3 && missions.ContainsKey(r.Key) && !hidden.Contains(r.Key)) };  // of the listed ones: the page shows it out of their number
        foreach (var key in Switches)
            reply[key] = Py.Truthy(prefs[key]);
        return reply;
    }

    // ---- progress

    /// <summary>The hunt's event as the missions see it (called by Heartbeat after each stored event): a harvest (3), a spotted animal (11), a clue (12) or a
    /// place entered (101) finishes the first objective of each active mission that it meets. update 15 goes into `updates` (this heartbeat's reply),
    /// the toasts into `pending` (the next one's: after the trophy score update 6 of the harvest). `inSession`: was the account a member of a multiplayer session when the event came (its heartbeat's; null: the event's row already says,
    /// as a harvest another member picked up that <see cref="CreditHarvest"/> stored as this account's does); it is stored with the event (`events.hand`), so the replays judge it as this does (<see cref="HandOf"/>).
    /// A pick's mission objectives are the picker's (<see cref="HarvesterEvent"/>, #2000) and get no progress here; the daily mission and the community missions count it. An event of a session finishes no objective of a single-player mission.
    /// `cleared`: the event row of a harvest the operator just cleared (<see cref="HarvestFlagDecide"/>): only the daily mission (a harvest of today) and the community missions count it now, the active missions are confirmed apart.</summary>
    void MissionEvent(Db con, JsonObject e, JsonArray updates, Func<bool>? inSession = null, long? cleared = null)
    {
        var kind = Is(e["event"], 3) ? Kind.Harvest : Is(e["event"], 11) ? Kind.Spot : Is(e["event"], 12) ? Kind.Track : Is(e["event"], 101) ? Kind.Arrive : Is(e["event"], 24) ? Kind.Pickup : Kind.Other;
        if (kind == Kind.Other)
            return;
        var eventId = cleared ?? LastEvent(con);  // the event itself: the missions it meets are those activated before it
        if (inSession is not null)
            con.Exec("UPDATE events SET hand = ? WHERE account_id = $a AND id = ?", inSession() ? 1 : 0, eventId);
        if (missions.Count == 0 && dailies.Count == 0 && eventInForce.Community.Count == 0)
            return;
        if (kind == Kind.Harvest && Flagged(con, eventId))
            return;  // a flagged harvest (HarvestChecks.cs) counts for no mission until the operator clears it
        if (cleared is null)
            EnsureMissions(con, eventId - 1);
        long? animalSpecies = null, gender = null;
        Kill? kill = null;
        long? pickup = null;
        if (kind == Kind.Pickup && (pickup = JudgedPickup(con, e, eventId)) is null)
            return;  // a pickup the server did not judge as a present (<see cref="PresentEvent"/>): no objective counts it
        if (kind is not (Kind.Arrive or Kind.Pickup))
        {
            var animal = SpawnBefore(con, e["individual"], eventId);
            (animalSpecies, gender) = AnimalOf(animal, kind == Kind.Harvest ? e["extended_species"] : animal["species"]);
            kill = kind == Kind.Harvest ? KillOf(con, e, eventId, animal) : kind == Kind.Spot ? SpotOf(con, e, eventId, animal) : ClueOf(con, eventId, e, animal);
        }
        var row = con.Rows("SELECT picked, hand FROM events WHERE account_id = $a AND id = ?", eventId).First();
        var hand = HandOf(row[0], row[1]);
        var read = kill is null || cleared is not null ? null : new Recorded(eventId, kind, kill, animalSpecies, gender, null, Hand: hand);  // for the counts; a cleared harvest is no new event
        var arrival = ArrivalOf(con, eventId, e);
        if (arrival is not null && lodgeWords.Contains(arrival.Place))  // a lodge entered meets a `Start at ...` objective as the hunt's start does (#1380), before the arrivals: an objective ordered after it counts from here
            Advance(con, Kind.Start, (rule, _) => StartedBy(rule, arrival), Into(updates), eventId, hand, missionsOnly: true);
        Advance(con, kind, (rule, after) =>
            kind == Kind.Arrive ? arrival is not null && ArrivesAt(rule, arrival)
            : kind == Kind.Pickup ? PickupMeets(con, rule, pickup!.Value, eventId, after)
            : (rule.Species is null || rule.Species == animalSpecies) && (rule.Gender is null || rule.Gender == gender) && (kill is null || Meets(rule, kill, after)),
            Into(updates), eventId, hand, cleared: cleared is not null, read: read);
    }

    /// <summary>Whose mission objectives an event (a harvest, a spot, a clue, a place entered, a hunt's start) finishes (#2000, docs/server/multiplayer.md, "Harvests"): `Own`, one made in no multiplayer session, or stored by a server
    /// before #2000, every objective; `Session`, one made in a session, every objective but those of a single-player mission; `Picked`, a harvest another member picked up, stored for this account, who shot the animal (<see cref="CreditHarvest"/>),
    /// no mission objective (the picker's: `Harvester`, <see cref="HarvesterEvent"/>, every objective but those of a single-player mission); `PickedEarlier`, a pick stored by a server before #2000, every objective but those whose title
    /// asks for a harvest, as it was counted (#1124).</summary>
    enum Hand { Own, Session, Picked, PickedEarlier, Harvester }

    /// <summary>Does an event of this hand count for the objective (<see cref="Hand"/>)? The daily mission and the community missions count every event of the account.</summary>
    static bool Counts(Rule r, Hand hand) => hand switch
    {
        Hand.Picked => !r.Mission,
        Hand.PickedEarlier => !r.Asks,
        Hand.Session or Hand.Harvester => !r.Solo,
        _ => true,
    };

    /// <summary>The hand of a stored event from its row's `events.picked` and `events.hand` (#2000: 1 made in a session, 0 not; NULL, stored by a server before #2000, which judged it by the rule before, and so does every path here).</summary>
    static Hand HandOf(object? picked, object? hand) =>
        hand is not long h ? picked is 1L ? Hand.PickedEarlier : Hand.Own
        : picked is 1L ? Hand.Picked
        : h == 1 ? Hand.Session : Hand.Own;

    /// <summary>One update 15 per currency in a reply, as the game's server sends: a kill's css and a mission's reward add into the last balance.</summary>
    static Action<JsonObject> Into(JsonArray updates) => u =>
    {
        if (updates.OfType<JsonObject>().LastOrDefault(x => Is(x["update"], 15) && Py.Str(x["type"]) == Py.Str(u["type"])) is { } same)
            same["amount"] = u["amount"]!.DeepClone();
        else
            updates.Add(u);
    };

    /// <summary>Does the objective's title ask for a harvest in words: is its first word, after `Then`, `At any point ...` and the like, `harvest`? A title that asks to kill or to take an
    /// animal is a harvest objective too (<see cref="Kind.Harvest"/>), and so is any title an operator's rule makes one. Before #2000 only a title that said harvest counted for a member who harvested another's kill (#1041, #1124):
    /// the harvests stored then keep that rule (<see cref="Hand.PickedEarlier"/>).</summary>
    static bool AsksHarvest(string title)
    {
        var rest = title[OrderedWord.Match(title).Length..];
        return Normalise(rest[AtAny.Match(rest).Length..]).Split(' ')[0] == "harvest";
    }

    /// <summary>A harvest the heartbeat credited to the member who shot the animal last (#1041; <see cref="TryCredit"/>): `theirs` is the shooter's account, where it is event `shot`,
    /// `con` the harvester's, where it is still event `eventId`. The harvester's active missions (not the daily mission, the community missions or the challenges) get progress on their harvest objectives, whatever the title
    /// says (Kill, Take, Shoot or Harvest), but those of a single-player mission (<see cref="Hand.Harvester"/>, #2000); the shooter's missions get none (`picked` of <see cref="MissionEvent"/>). They are judged on the shooter's hits and the animal's score as the shooter's are. The animal is the shooter's spawn of it, else, when the
    /// shooter's events have none, the harvester's `e7` (the shooter's own missions then know no gender, coat or weight; the harvester's do). Not on an objective with a sequence (within a time, one
    /// after another, the same shot, different animals): it counts the harvester's own harvests, which this is not. The objectives it finishes are `kept` (<see cref="Mark"/>): the harvester's stored
    /// events have no harvest that meets them. update 15 goes into `updates`, the toasts into `pending`.
    /// The harvester gets them because the community uses this for mentoring: one player shoots, another harvests and gets the objective (#1041, #2000). Picks made before #2000 can't be credited later:
    /// no lasting record says who picked up an animal (the trophy shot deletes its `harvest_links` row).</summary>
    void HarvesterEvent(Db con, Db theirs, JsonObject e3, JsonObject e7, long shot, long eventId, JsonArray updates)
    {
        if (missions.Count == 0 || Flagged(theirs, shot))
            return;
        EnsureMissions(con, eventId - 1);
        var animal = SpawnBefore(theirs, e3["individual"], shot) is { Count: > 0 } seen ? seen : e7;
        var (animalSpecies, gender) = AnimalOf(animal, e3["extended_species"]);
        var kill = KillOf(theirs, e3, shot, animal);
        Advance(con, Kind.Harvest, (rule, after) => (rule.Species is null || rule.Species == animalSpecies) && (rule.Gender is null || rule.Gender == gender)
            && !(rule.Tests ?? []).Any(t => IsSequence(t.Check)) && Meets(rule, kill, after), Into(updates), eventId, Hand.Harvester);
    }

    /// <summary>A hunt starts at location `lodge` (Launch/start, inside its transaction): what a single-hunt mission had done is forgotten, then the
    /// `Start at ...` objectives of the lodge are met (also by entering the lodge in a hunt: <see cref="StartedBy"/>). update 15 goes into `pending`.</summary>
    void MissionLaunch(Db con, long? lodge, bool inSession)
    {
        if (missions.Count == 0 && dailies.Count == 0 && eventInForce.Community.Count == 0)
            return;
        var hand = inSession ? Hand.Session : Hand.Own;
        EnsureMissions(con);
        foreach (var (id, (state, done)) in MissionRows(con))
            if (state == 2 && done.Count > 0 && missions.TryGetValue(id, out var m) && m.SingleExpedition)
                con.Exec("UPDATE missions SET objectives = '[]', kept = '[]', earlier = '[]' WHERE account_id = $a AND mission_id = ?", id);
        Advance(con, Kind.Start, (rule, _) => StartsAt(rule, lodge), Pending(con), long.MaxValue, hand);
    }

    /// <summary>Finish the first unfinished objective of this kind that `meets` accepts and that a harvest of this `hand` counts for (<see cref="Counts"/>); an ordered objective only once every one before it is finished; `after` is the last event the progress is not owed from. The ids of what it finishes are added to
    /// `done` and the objectives are returned, the first one first: more than one when the rule says `together` (the other objectives with the same rule, each in its own order, kind and credit); empty when none is met.</summary>
    static List<Objective> Meet(MissionDef m, List<long> done, Kind kind, Func<Rule, long, bool> meets, long after = 0, Hand hand = Hand.Own, bool all = false)
    {
        List<Objective> every = [];  // `all` (<see cref="MissionDef.FinishAll"/>): every open objective the event meets, in list order (but not an ordered one whose predecessors this same event has just finished)
        bool Open(int i) => m.Objectives[i] is var o && o.Rule.Takes(kind) && !done.Contains(o.Id) && (!o.Rule.Ordered || Before(m, i).All(p => done.Contains(p.Id)) && !Before(m, i).Any(p => every.Contains(p))) && Counts(o.Rule, hand);  // `all`: an ordered objective never finishes with the one before it, but by a later event
        for (var i = 0; i < m.Objectives.Length; i++)
        {
            var o = m.Objectives[i];
            if (!Open(i) || !meets(o.Rule, after))
                continue;
            done.Add(o.Id);
            List<Objective> finished = [o];
            if (all)
                every.Add(o);
            if (o.Rule.Together)  // one animal finishes every objective that asks the same (the operator's `together`): the same rule meets the same event
                for (var j = 0; j < m.Objectives.Length; j++)
                    if (m.Objectives[j] is var p && p.Rule.Together && p.Rule.Text == o.Rule.Text && Open(j))
                    {
                        done.Add(p.Id);
                        finished.Add(p);
                        if (all)
                            every.Add(p);
                    }
            if (!all)
                return finished;
        }
        return every;
    }

    /// <summary>For each active mission that was activated before the event `eventId`, finish its first unfinished objective of this kind that `meets` accepts (and the ones it finishes together with it); then the same
    /// for today's daily mission, and the community missions count it. `hand`: whose a harvest's mission objectives are (<see cref="Counts"/>); `Harvester`, a harvest of an animal another member shot (<see cref="HarvesterEvent"/>):
    /// only the missions, each objective kept (<see cref="Mark"/>). `missionsOnly`: the missions only, not the daily mission and the community missions (a lodge entered: <see cref="StartedBy"/>).</summary>
    void Advance(Db con, Kind kind, Func<Rule, long, bool> meets, Action<JsonObject> now, long eventId, Hand hand = Hand.Own, bool missionsOnly = false, bool cleared = false, Recorded? read = null)
    {
        var credited = hand == Hand.Harvester;
        var marks = Marks(con);
        long? latest = null;
        long Hunt() => latest ??= LatestHunt(con);
        foreach (var (id, (state, done)) in MissionRows(con).Where(_ => !cleared))
        {
            if (state != 2 || !missions.TryGetValue(id, out var m) || marks[id].Seen >= eventId)
                continue;
            var finished = Meet(m, done, kind, meets, marks[id].Seen, hand, m.FinishAll);
            if (read is not null)
            {
                var counts = marks[id].Counts is { } stored ? Parse(stored) : new JsonObject();
                if (CountInto(counts, m, done, read, marks[id].Seen, Hunt))  // written only when a count changed
                    con.Exec("UPDATE missions SET counts = ? WHERE account_id = $a AND mission_id = ?", counts.Count == 0 ? null : Py.Dumps(counts), m.Id);
            }
            if (finished.Count == 0)
                continue;
            Stamp(con, m, finished);
            con.Counted?.Add(new JsonObject
            {
                ["mission"] = m.Id, ["objectives"] = new JsonArray([.. finished.Select(o => (JsonNode?)o.Id)]), ["done"] = m.Objectives.All(x => done.Contains(x.Id)),
            });
            if (credited)
                foreach (var o in finished)
                    con.Exec("UPDATE missions SET kept = json_insert(kept, '$[#]', ?) WHERE account_id = $a AND mission_id = ?", o.Id, m.Id);
            if (m.Objectives.Any(x => !done.Contains(x.Id)))
            {
                con.Exec("UPDATE missions SET objectives = ? WHERE account_id = $a AND mission_id = ?", Py.Dumps(List(done)), m.Id);
                foreach (var o in finished)
                    Toast(con, m, o);
            }
            else
                Complete(con, m, now);
        }
        if (credited || missionsOnly)  // a start entered is no hunt start: the daily mission and the community missions count the hunt's starts only
            return;
        if (kind != Kind.Pickup && (!cleared || con.Scalar("SELECT ts FROM events WHERE account_id = $a AND id = ?", eventId) is double at && DayOf(at) == DayOf(Clock())))  // a present is no hunt event of the daily mission; a cleared harvest of an earlier day is not today's
            DailyAdvance(con, kind, meets, now, eventId, read);
        CommunityCount(con, kind, rule => meets(rule, 0), eventId);
    }

    /// <summary>The rule the objectives are finished under is kept with the row (`missions.rules`: objective id to <see cref="Fingerprint"/>), for the audit.</summary>
    void Stamp(Db con, MissionDef m, IEnumerable<Objective> finished)
    {
        var rules = Parse(con.Scalar("SELECT rules FROM missions WHERE account_id = $a AND mission_id = ?", m.Id)!);
        foreach (var o in finished)
            rules[o.Id.ToString()] = Fingerprint(m, o);
        con.Exec("UPDATE missions SET rules = ? WHERE account_id = $a AND mission_id = ?", Py.Dumps(rules), m.Id);
    }

    /// <summary>The last objective is finished: the mission is completed, its gm$ and em$ are paid (update 15 with the new balance, a wallet row each), an event mission's items and trophy are given once
    /// (<see cref="GiveMissionRewards"/>), the toast follows, and the missions it unlocks are activated when the account's switches say so (counting the events after `at`, default the last one).</summary>
    void Complete(Db con, MissionDef m, Action<JsonObject> now, long? at = null)
    {
        con.Exec("UPDATE missions SET state = 3, objectives = '[]', counts = NULL WHERE account_id = $a AND mission_id = ?", m.Id);
        var paidAt = at is { } finished ? EventTime(con, finished) : Clock();  // a mission the server finishes after the fact is paid by the time of the event that finished it (the mission reward bonus)
        foreach (var (currency, amount) in new[] { ("gm", m.Gm), ("em", m.Em) })
            if (amount > 0 && PayMission(con, currency, amount, $"{currency}$ reward", paidAt) is { } balance)
                now(new JsonObject { ["amount"] = balance, ["type"] = currency, ["update"] = 15 });
        GiveMissionRewards(con, m);
        Toast(con, m);
        var prefs = PrefsOf(con);
        var (auto, onlyFavourite) = (Py.Truthy(prefs["auto_mission_activate"]), Py.Truthy(prefs["activate_only_favourite"]));
        if (!auto && !onlyFavourite)
            return;
        var favourites = Ids(prefs["favourites"]);
        foreach (var next in Available(MissionRows(con), HiddenMissions()).Where(n => n.Dependencies.Contains(m.Id)).ToList())
            if (!onlyFavourite || missionGroups.Any(g => favourites.Contains(g.Key) && g.Value.Contains(next.Id)))
                Activate(con, next.Id, at);
    }

    /// <summary>The game's language of each account's latest launch (`POST /auth/launch`'s `lang`, <see cref="NoteLanguage"/>), a code of <see cref="GameTokens.GameLanguages"/>: what the game started in.</summary>
    // a cache of the account's `launch_language` column, so that a restart keeps it (#2127); filled on first use
    readonly System.Collections.Concurrent.ConcurrentDictionary<long, string?> launchLanguage = new();
    // two launches at once: the cache and the column end with the same language. One lock for all accounts, held over the write: while the database is busy, other players' launches wait here too
    // ponytail: a lock per account if that queue ever shows
    readonly Lock languageNote = new();

    /// <summary>The game's language of a launch (#1320), in our code whichever spelling `lang` has (en_US when missing or unknown): what the game starts in. The toasts and the game's pages (Me/me and the connect's `locale`, which the in-game pages take over the game's own language) speak it until the next launch.</summary>
    public void NoteLanguage(long account, string? lang)
    {
        var code = GameTokens.Ours(lang ?? "");
        if (!GameTokens.GameLanguages.Contains(code)) code = "en_US";
        lock (languageNote)
        {
            launchLanguage[account] = code;
            // a launch must not fail for it (a join has already entered the host's game): unstored, only a restart forgets it
            try { Store.SetLaunchLanguage(account, code); }
            catch (Microsoft.Data.Sqlite.SqliteException e) { Console.WriteLine($"launch language: not stored: {e.Message}"); }
        }
    }

    /// <summary>The game's language of the account's latest launch; null: none ever noted for the account.</summary>
    public string? LaunchLanguageOf(long account) => launchLanguage.GetOrAdd(account, Store.LaunchLanguageOf);

    /// <summary>The game's language of the latest launch when the in-game page has texts for it (<see cref="GameTokens.PageLanguages"/>), else null: the profile's own stays (a page asked for a language it has no file for keeps the texts it has).</summary>
    public string? PageLanguageOf(long account) => LaunchLanguageOf(account) is { } code && GameTokens.PageLanguages.Contains(code) ? code : null;

    string? LanguageOf(Db con) => con.Account is { } account ? LaunchLanguageOf(account) : null;

    /// <summary>The toast of a mission, or of one of its objectives, in the account's launch language, the titles translated like the pages' (<see cref="MissionTexts.Text"/>).</summary>
    void Toast(Db con, MissionDef m, Objective? o = null) => Toast(con, lang =>
    {
        var title = Texts.Text(lang, $"m{m.Id}.title", m.Title);
        return o is null ? MissionTexts.MissionDone(lang, title) : MissionTexts.ObjectiveDone(lang, title, Texts.Text(lang, $"m{m.Id}.o{o.Id}", o.Title));
    });

    /// <summary>A toast in the account's launch language, or all of it in English (titles too) when the game's toast font cannot draw a character of it (<see cref="MissionTexts.ForToast"/>, #1395).</summary>
    void Toast(Db con, Func<string?, string> say) => Toast(con, MissionTexts.ForToast(say, LanguageOf(con)));

    void Toast(Db con, string text) => con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject
    {
        ["text"] = MissionTexts.ToastLetters(text), ["colour"] = COLOUR, ["destination"] = MediaUrl("doc_64.jpg"), ["update"] = 3, ["timer"] = -1, ["type"] = 100,
    }));
}
