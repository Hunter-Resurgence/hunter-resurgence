// The words the in-game pages' own scripts (`client.js`, the lodge editor's `main.js`) hold as fixed English, shown in the player's language (docs/server.md, "Page texts"). A page that is not in English
// asks for the script with `lang=<its locale>`; each word is then the text the served locale script has under its key (the original's, or ours merged in by PageTexts). A word without one, the English
// script and every script asked without `lang` stay as they are.
// Not in this table: the loading screen's `Loading <reserve> ...`, which the game itself draws.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Resurgence.Server;

public static class FixedTexts
{
    /// <summary>A word as the scripts write it, the locale key whose text replaces it and that key's English text (the word counts as translated when the served text differs from it). `hr_ui_` keys are
    /// ours and `page-texts build` adds them to `en.json`; every other key is the original's.</summary>
    public sealed record Word(string Literal, string Key, string English);

    static Word Own(string literal, string key, string? english = null) => new(literal, "hr_ui_" + key, english ?? literal);

    public static readonly Word[] Words =
    [
        new("Missions", "menu_missions", "Missions"),
        new("Weapons", "inventory_category_weapon", "Weapons"),
        new("Ammo", "inventory_category_ammo", "Ammo"),
        new("Scopes", "inventory_category_scopes", "Sights"),
        new("Equipment", "inventory_category_equipment", "Equipment"),
        new("Large Equipment", "cli_inventory_large_equipment", "Large Equipment"),
        new("Dogs", "menu_dogs", "Dogs"),
        new("Vehicles", "cli_inventory_vehicles", "Vehicles"),
        Own("Body", "body"),  // the original's text of the body part is wrong for the clothing slot (fi)
        new("Head", "animal_body_part_head", "Head"),
        new("Search", "mission_filters_search", "Search"),
        new("Capacity", "cli_inventory_capacity", "Capacity"),
        new("Confirm", "cli_inventory_name_dog_btn", "Confirm"),
        Own("close", "close", "Close"),  // the original's "Close" is "quit" in German
        new("km", "statistics_unit_km", "km"),
        new("miles", "statistics_unit_miles", "miles"),
        new("OK", "cli_ok", "OK"),
        new("ACTIVATE", "daily_missions_activate", "ACTIVATE"),
        new("Your Hunter Score", "statusbar_your_hs", "Your Hunter Score"),
        new("minutes", "general_time_minutes", "Minutes"),
        new("Never", "never", "Never"),
        new("Resume Game", "hun_web_gui_resume_game", "Resume Game"),
        new("Trophy Lodge Editor", "hun_webgui_trophy_lodge_editor_title", "Trophy Lodge Editor"),
        new("Trophies", "widget_trophy", "Trophies"),
        new("TODO Personal Bests", "statistics_personal_bests", "Personal Bests"),
        Own(@"Loading\u2026", "loading", "Loading..."),
        Own("Loading ...", "loading", "Loading..."),
        new("Distance", "cli_map_distance", "Distance"),
        new("Name", "statistics_collectables_name", "Name"),
        Own("Color", "color"),  // a loadout's colour, not an animal's coat
        new("You need to equip a weapon before you can equip ammo", "cli_inventory_equip_weapon_first", "You need to equip a weapon before you can equip ammo"),
        new("Your lodge inventory contains all the items that you own. You need to be near a lodge or a tent to be able to move items from your lodge inventory to your loadout", "cli_inventory_lodge_inventory_tooltip",
            "Your lodge inventory contains all the items that you own. You need to be near a lodge or a tent to be able to move items from your lodge inventory to your loadout"),

        // inventory
        Own("Legs", "legs"), Own("Feet", "feet"), Own("Hands", "hands"), Own("Glasses", "glasses"), Own("Face", "face"), Own("Backpacks", "backpacks"), Own("Callers", "callers"),
        Own("Dog Equipment", "dog_equipment"), Own("Backpack", "backpack"), Own("Equipped", "equipped"), Own("Drop to put item in lodge", "drop_in_lodge"),
        Own("You are only able to move items to or from your lodge inventory if you are near a lodge or tent.", "move_near_lodge"),
        Own("You need to equip a weapon before you can equip a scope", "equip_weapon_for_scope"),
        Own("You need to equip a combination gun before you can use this slot", "equip_combination_gun"),
        Own("Click an item to equip it in this slot", "click_to_equip"), Own("Loadout settings", "loadout_settings"), Own("Type to search", "type_to_search"),
        // missions
        Own("All selected", "all_selected"), Own("Select all", "select_all"), Own("selected", "selected"), Own("Confirm Activation", "confirm_activation"),
        Own("Activation complete!", "activation_complete"), Own("Enjoy your service!", "enjoy_service"), Own("Oops.", "oops"),
        Own(@"Something went wrong and you didn\'t get your item. Sorry. Please try again!", "item_not_given", "Something went wrong and you didn't get your item. Sorry. Please try again!"),
        Own("Click to Favourite/Un-favourite", "toggle_favourite"),
        // map
        Own("Click to start at", "click_to_start"), Own("Click to fast travel to this location", "click_to_travel"), Own("Are you sure you want to fast travel?", "sure_travel"),
        Own("Are you sure you want to fast travel to this location?", "sure_travel_here"),
        Own("Welcome to Whitehart Island Hunting Rerserve!", "welcome", "Welcome to Whitehart Island Hunting Reserve!"),
        Own("You may start your hunt from a lodge or any of the tents you have placed in the reserve. Click a starting point on the map to enter the reserve and start your hunt.", "welcome_start"),
        Own("You need to retire to a lodge, tent or camp site. Click an icon on the map to fast travel to that location", "retire"),
        // confirm kill, options, teams
        Own("Confirm kill", "confirm_kill"), Own("Taxidermize", "taxidermize"), Own("Trophy shot", "trophy_shot"), Own("Taxidermy", "taxidermy"), Own("Mounted Skull", "mounted_skull"), Own("Hits", "hits"),
        Own("Calculating score", "calculating_score"), Own("You can continue to play", "continue_play"), Own("Show Status Bar", "show_status_bar"), Own("Always", "always"), Own("Contextual", "contextual"),
        Own("Not available", "not_available"), Own("is already bound to", "already_bound_to"), Own("are you sure you want to assign it to this function as well?", "assign_as_well"),
        Own("Public teams", "public_teams"), Own("Private teams", "private_teams"), Own("Round timer", "round_timer"), Own("Start timer", "start_timer"),
        // lodge editor
        Own("Gun Racks", "gun_racks"), Own("Styles", "styles"), Own("Back to lodge", "back_to_lodge"), Own("Search items ...", "search_items"), Own("Variation", "variation"),
        Own("TODO Select species", "select_species", "Select species"), Own("TODO Select reserve", "select_reserve", "Select reserve"), Own("TODO Rares Only", "rares_only", "Rares Only"),
        Own("Page not found", "page_not_found"), Own("Error", "error"), Own("Oops, a woodpecker ate your lodge.", "woodpecker"), Own("Try to restart the game if this occurs again.", "try_restart"),
    ];

    static readonly Dictionary<string, Word> ByLiteral = Words.ToDictionary(w => w.Literal, StringComparer.Ordinal);

    /// <summary>A place of a script: its source with `§` around each word of <see cref="Words"/>, how often it is there, whether the words stand in markup (their texts are then entity-encoded), and the
    /// source as the script has it where the translated one says more than it.</summary>
    public sealed record Place(string Source, int Count = 1, bool Html = false, string? Find = null);

    static Place Html(string source, int count = 1) => new(source, count, true);

    // the in-game page's script (3.0.81). A value a script compares (a slot group's number, a location key) is outside the marks.
    public static readonly Place[] Page =
    [
        new("title:\"§Missions§\",url:\"missions\""),
        new("group:1,name:\"§Weapons§\"", 3), new("group:3,name:\"§Ammo§\"", 2), new("group:2,name:\"§Scopes§\"", 2), new("group:4,name:\"§Equipment§\"", 2),
        new("group:5,name:\"§Large Equipment§\"", 2), new("group:13,name:\"§Callers§\"", 2), new("group:18,name:\"§Dogs§\"", 2), new("group:23,name:\"§Vehicles§\""),
        new("group:6,name:\"§Body§\""), new("group:7,name:\"§Legs§\""), new("group:8,name:\"§Feet§\""), new("group:9,name:\"§Head§\""), new("group:10,name:\"§Hands§\""),
        new("group:11,name:\"§Glasses§\""), new("group:20,name:\"§Face§\""), new("group:21,name:\"§Backpacks§\""), new("group:18,name:\"§Dog Equipment§\""),
        // the missions page's filters: the drop-down plugin's own English words are given too
        new("nonSelectedText:\"§All selected§\",selectAllText:\" §Select all§\",filterPlaceholder:\"§Search§\",nSelectedText:\"§selected§\",", 3, Find: "nonSelectedText:\"All selected\","),
        Html("\"§Click to start at§ \"+", 2), Html("\"<br>§Click to fast travel to this location§\"", 2), Html("setContent(\"§Click to fast travel to this location§\")"),
        new("\" §Are you sure you want to fast travel?§\":\"§Are you sure you want to fast travel to this location?§\"", 2),
        Html("<h2>§Welcome to Whitehart Island Hunting Rerserve!§</h2><p>§You may start your hunt from a lodge or any of the tents you have placed in the reserve. Click a starting point on the map to enter the reserve and start your hunt.§</p>", 2),
        Html("<div id=\"forceFastTravel\">§You need to retire to a lodge, tent or camp site. Click an icon on the map to fast travel to that location§</div>", 2),
        Html("></span> §km§<br>", 2), Html("></span> §miles§<br>", 2),
        Html("</i></div>§Drop to put item in lodge§</div>", 3),
        Html("</i></div>§You are only able to move items to or from your lodge inventory if you are near a lodge or tent.§</div>"),
        Html("title=\"§Your lodge inventory contains all the items that you own. You need to be near a lodge or a tent to be able to move items from your lodge inventory to your loadout§\"", 2),
        Html("slotLabel\">§You need to equip a weapon before you can equip ammo§<", 8), Html("slotLabel\">§You need to equip a weapon before you can equip a scope§<", 6),
        Html("slotLabel\">§You need to equip a combination gun before you can use this slot§<", 2),
        Html("class=\"capacity-title\">§Capacity§ <", 2), Html("class=\"top-bar\">§Click an item to equip it in this slot§</div>"), Html("class=\"close\" title=\"§close§\""),
        Html("item-equip-status\">§Equipped§<"), Html("item-equip-status\">§Backpack§<"), Html("<strong>§Loadout settings§</strong><div>§Name§:</div>"), Html("<div>§Color§:</div>"),
        Html("btn-confirm\">§Confirm§</button>"), Html("placeholder=\"§Type to search§\""),
        Html("<h5>§Confirm Activation§</h5>"), Html(">§ACTIVATE§</button>"), Html("title=\"§Click to Favourite/Un-favourite§\"", 2),
        Html("<h2>§Activation complete!§</h2><p>§Enjoy your service!§</p>"),
        Html(@"<h2>§Oops.§</h2> <p>§Something went wrong and you didn\'t get your item. Sorry. Please try again!§</p>"),
        Html("class=\"btn btn-primary remove\">§OK§</button>"),
        Html(">§Confirm kill§<"), Html(">§Taxidermize§</button>", 2), Html(">§Trophy shot§</button>"), Html(">§Resume Game§</button>"), Html(">§Taxidermy§</div>"), Html(">§Mounted Skull§</div>"),
        Html(">§Distance§: </span>"), Html(">§Hits§: </span>"), Html("<p>§Calculating score§</p>"), Html("\"<p>§You can continue to play§</p>\""),
        Html(">§Show Status Bar§<?"), Html(">§Always§</button>"), Html(">§Never§</button>"), Html(">§Contextual§</button>"), Html("\"<div>§Not available§</div>\""),
        new("'\" §is already bound to§ \"'"), new("'\", §are you sure you want to assign it to this function as well?§'"),
        Html(">§Public teams§</button>"), Html(">§Private teams§</button>"), Html("data-original-title=\"§Your Hunter Score§\""), Html("<h4>§Round timer§</h4>"), Html("\"time-label\">§minutes§<"),
        Html("id=\"start-timer\">§Start timer§<"),
        Html(@"class=""lodge-select__loading"">§Loading\u2026§</p>"), Html("title=\"§Trophy Lodge Editor§\""),
    ];

    // the trophy lodge editor's script (the install's; its words are React texts, not markup)
    public static readonly Place[] Editor =
    [
        new("'§Loading ...§'"), new("'§Name§: '", 2), new("'§Variation§: '", 2), new("' §Back to lodge§'"), new("placeholder: '§Search items ...§'", 2),
        new("{ title: '§Trophies§'"), new("{ title: '§Gun Racks§'"), new("{ title: '§Styles§'"),
        new("title: '§TODO Select species§'"), new("title: '§TODO Select reserve§'"), new("label: '§TODO Rares Only§'"), new("label: '§TODO Personal Bests§'"),
        new("'§Page not found§'"), new("['§Error§', '§Oops, a woodpecker ate your lodge.§']"), new("'§Try to restart the game if this occurs again.§'"),
    ];

    /// <summary>The script with the words of <paramref name="texts"/> (the locale script's, by key) in <paramref name="places"/>; the script itself (the same string) when no word of it has a text. A place
    /// that is not there as often as it says is left as it is and given to <paramref name="missing"/>.</summary>
    public static string Apply(string script, IEnumerable<Place> places, IReadOnlyDictionary<string, string> texts, Action<Place>? missing = null)
    {
        List<(int At, int Length, string With)> edits = [];
        foreach (var place in places)
        {
            var parts = place.Source.Split('§');
            var translated = false;
            for (var i = 1; i < parts.Length; i += 2)
            {
                var word = ByLiteral[parts[i]];
                if (texts.TryGetValue(word.Key, out var text) && text.Trim() is { Length: > 0 } said && said != word.English)
                    (parts[i], translated) = (Literal(said, place.Html), true);
            }
            if (!translated) continue;
            var find = place.Find ?? place.Source.Replace("§", "");
            List<int> at = [];
            for (var i = script.IndexOf(find, StringComparison.Ordinal); i >= 0; i = script.IndexOf(find, i + find.Length, StringComparison.Ordinal)) at.Add(i);
            if (at.Count != place.Count) { missing?.Invoke(place); continue; }
            var with = string.Concat(parts);
            edits.AddRange(at.Select(i => (i, find.Length, with)));
        }
        if (edits.Count == 0) return script;
        var made = new StringBuilder(script.Length + 4096);
        var from = 0;
        foreach (var (at, length, with) in edits.OrderBy(e => e.At))
        {
            if (at < from) continue;  // places do not overlap; a text that does is dropped rather than garbled
            made.Append(script, from, at - from).Append(with);
            from = at + length;
        }
        return made.Append(script, from, script.Length - from).ToString();
    }

    // a text as the inside of a JavaScript string of either quote: the scripts are Latin-1 bytes, so anything beyond ASCII is written as an escape
    static string Literal(string text, bool html)
    {
        if (html) text = text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        var made = new StringBuilder(text.Length);
        foreach (var c in text)
            if (c is >= ' ' and <= '~' and not ('"' or '\'' or '\\' or '`')) made.Append(c);
            else made.Append($"\\u{(int)c:x4}");
        return made.ToString();
    }

    static readonly Regex PageScript = new(@"\A/static/app/([\w.-]+)/client\.js\z", RegexOptions.ECMAScript), Version = new(@"\A[\w.-]+\z", RegexOptions.ECMAScript);
    const string EditorScript = "/dist/main.js";

    // one entry per script and language, whatever version a request names (a client chooses it): the hashes of what it was made from, and the rewritten script (null: nothing in it changed)
    static readonly ConcurrentDictionary<(bool Page, string Code), (byte[] Script, byte[] Locale, byte[]? Made)> Made = [];
    static readonly ConcurrentDictionary<string, bool> Warned = [];

    /// <summary>The reply for a page script asked for with `lang` (the editor's also with `app`, the page's version, which names the locale scripts): the script as <paramref name="serve"/> gives it, with
    /// the words of that language's locale script. Null for every other request and for English, which are served as before.</summary>
    public static Reply? Serve(Req r, Func<Req, Reply> serve)
    {
        var page = PageScript.Match(r.Path);
        if (!page.Success && r.Path != EditorScript) return null;
        var query = QueryHelpers.ParseQuery(r.Query);
        if (!query.TryGetValue("lang", out var lang) || MissionTexts.Code(lang.ToString()) is not { } code) return null;
        var version = page.Success ? page.Groups[1].Value : query.TryGetValue("app", out var app) && Version.IsMatch(app.ToString()) ? app.ToString() : null;
        if (version is null) return null;

        var script = serve(r);
        if (script.Status != 200) return script;
        var locale = serve(r with { Path = $"/static/app/{version}/locale/{PageTexts.FileCode(code)}.js", Query = "" });
        if (locale.Status != 200) return script;

        var key = (page.Success, code);
        byte[] from = SHA256.HashData(script.Body), words = SHA256.HashData(locale.Body);
        if (!Made.TryGetValue(key, out var made) || !made.Script.AsSpan().SequenceEqual(from) || !made.Locale.AsSpan().SequenceEqual(words))
        {
            Dictionary<string, string> texts;
            try { texts = PageTexts.ReadScript(Encoding.UTF8.GetString(locale.Body).Replace("\r", "")); }
            catch (InvalidDataException e)
            {
                if (Warned.TryAdd(code, true)) Console.Error.WriteLine($"warning: the page's locale script for {code} is not read ({e.Message}); its scripts keep their English words");
                return script;
            }
            var body = Encoding.Latin1.GetString(script.Body);
            var said = Apply(body, page.Success ? Page : Editor, texts, place =>
            {
                if (Warned.TryAdd(place.Source, true)) Console.Error.WriteLine($"warning: {r.Path}: not found as expected, stays English: {place.Source.Replace("§", "")}");
            });
            made = (from, words, ReferenceEquals(said, body) ? null : Encoding.Latin1.GetBytes(said));
            Made[key] = made;
        }
        return new(200, [.. script.Headers.Where(h => !h.Name.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase)), ("Cache-Control", "no-cache")], made.Made ?? script.Body, "patch");
    }
}
