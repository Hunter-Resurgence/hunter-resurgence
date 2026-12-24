// The previous in-game page of the install's archives (`webgui/`), served for `/client` when the mirror has no page (ClientPages.cs; docs/server/current-build.md#previous-page).
// It is read from the install into memory and changed there to run with today's game and this server; nothing of it is written to disk. Every change is found a known number of times, or
// the page is not served at all: a different build of the install gets one line in the log, not a half-working page.
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed class PreviousPage
{
    /// <summary>A change of the page's script: what is found, what is put there (a `$` in it is a group of the match), and how often the install's script has it.</summary>
    public sealed record Edit(string What, Regex Pattern, string With, int Count);

    static Edit Exact(string what, string find, string with, int count = 1) => new(what, new Regex(Regex.Escape(find)), with.Replace("$", "$$"), count);
    static Edit Match(string what, string pattern, string with, int count = 1) => new(what, new Regex(pattern, RegexOptions.ECMAScript), with, count);

    static readonly Edit[] ScriptEdits =
    [
        // addresses built from fixed hosts go to this server
        Match("the loadout addresses", @"""https?://apiv2\.""\+hunter\.getServer\(\)\+""/", "\"/v1/", 3),
        Match("the API addresses", @"""https?://api\.""\+(?:hunter\.getServer\(\)|\w\.server)\+""/", "\"/", 12),
        Match("the site's address helpers", @"return""(?:www\.|http://static\.)""\+hunter\.getServer\(\)", "return\"\"", 2),
        Exact("the locked slot's picture", "src=\"http://static.'+hunter.getServer()+\"/static/", "src=\"'+\"/static/"),
        Exact("the picture addresses in a style attribute", @"url(\'static/img/", @"url(\'/content/img/", 2),
        Exact("the tab bar's links", "href=\"http://client.'+hunter.getServer()+t.url+'\"", "href=\"/client#'+t.url.slice(1)+'\""),
        // the game counts the reserves from 1, the page's list from 0; a reserve the list has not gets the plain loading page
        Exact("the loading page's reserve", "if(t){var n=b[t];n.name=", "if(b[t-1]){var n=b[t-1];n.name="),
        // the game answers these with a promise
        Exact("the refill of one slot", "this.syncRefilledItems(e,hunter.refillAmmoItems(e)),this.items.trigger(\"change\")",
            "Promise.resolve(hunter.refillAmmoItems(e)).then(function(r){this.syncRefilledItems(e,r),this.items.trigger(\"change\")}.bind(this))"),
        Exact("the refill of every slot", "var t=this.getAmmoItemsToRefill(),e=hunter.refillAmmoItems(t);this.syncRefilledItems(t,e)",
            "var t=this.getAmmoItemsToRefill();Promise.resolve(hunter.refillAmmoItems(t)).then(function(e){this.syncRefilledItems(t,e)}.bind(this))"),
        Exact("the confirm-kill page's purchase", "a.status=hunter.storePurchase(t,e),a.type_id=e,a.item_id=t,n.resolve(a)",
            "Promise.resolve(hunter.storePurchase(t,e)).then(function(s){a.status=s,a.type_id=e,a.item_id=t,n.resolve(a)},function(){n.reject()})"),
        // as on the current page (Replay.TimerFix): a tab waits for the inventory's save before the page reloads, and the missions' rows get their open mark
        Exact("the inventory page's tab links", ".tab-row a\").click(function(t){I.updateServerPositions(function(){I.updateClientPositions()})})",
            ".tab-row a\").click(function(t){var e=this.getAttribute(\"href\").split(\"#\")[1];t.preventDefault(),t.stopPropagation(),I.hrGo=e;if(I.hrSync)return;I.hrSync=!0;"
            + "var n=function(){I.hrSync&&(I.hrSync=!1,window.location.hash=I.hrGo,window.location.reload())};I.updateServerPositions(function(){I.updateClientPositions(),n()}),setTimeout(n,5e3)})"),
        Exact("the mission packs' rows", "toggleSet:function(){l(\".set-missions\",this.$el).toggle()}",
            "toggleSet:function(){l(\".set-missions\",this.$el).toggle(),l(\".set-row\",this.$el).first().toggleClass(\"hr-open\")}"),
        Exact("the missions' rows", "toggleDetails:function(){l(\".mission-details\",this.$el).toggle()}",
            "toggleDetails:function(){l(\".mission-details\",this.$el).toggle(),l(\".mission-row\",this.$el).first().toggleClass(\"hr-open\")}"),
        Exact("the pack the address names", "e.find(\".set-missions\").toggle(),", "e.find(\".set-missions\").toggle(),e.find(\".set-row\").toggleClass(\"hr-open\"),"),
    ];

    /// <summary>The picture, font and drawing addresses of the script and of the style sheet: a `static/img/` one goes to <see cref="Replay.PictureAlias"/> (the game takes an address with
    /// `static/img` in it from its own disk and never asks for it), the others stay under `/static/`.</summary>
    static readonly Regex Asset = new(@"(?:(?:https?:)?//static\.[\w.-]+)?/static/(img|font|svg)/", RegexOptions.ECMAScript);
    const int AssetsInScript = 114, AssetsInStyle = 67;

    /// <summary>The settings the options page reads, one `getSettingValue` each.</summary>
    static readonly Regex Setting = new(@"id:(\d+),name:""E[Hh]unter_\w+""", RegexOptions.ECMAScript);
    const int SettingsRead = 33;

    static readonly Regex PageScript = new(@"<script\b[\s\S]*?</script>", RegexOptions.ECMAScript | RegexOptions.IgnoreCase),
        StyleLink = new(@"<link\b[^>]*\bhref=[""']compiled_client\.css[""'][^>]*>", RegexOptions.ECMAScript | RegexOptions.IgnoreCase),
        HeadEnd = new(@"</head>", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);

    const string Index = "webgui/index.html", Script = "webgui/compiled_client.min.js", Style = "webgui/compiled_client.css", English = "webgui/locales/en_us.js";
    public const string ScriptPath = "/previous/client.js", StylePath = "/previous/client.css";

    readonly PageFile script, style;
    readonly byte[] page;

    PreviousPage(string installDir)
    {
        var idx = ArcList.ArchiveIndex(installDir);
        // Latin-1 keeps every byte of the rest of a file as it is
        string Read(string name) => ArcList.Find(name, idx) is { } hit ? Encoding.Latin1.GetString(ArcList.ReadEntry(hit)) : throw new InvalidDataException($"the install's archives lack {name}");
        static InvalidDataException Other(string what, int found, int count) => new($"{what}: found {found} times, not {count} (another build of the install)");
        static PageFile Held(string text, string type) => new(Encoding.Latin1.GetBytes(text), type);
        static string Assets(string what, string text, int count)
        {
            var found = Asset.Count(text);
            return found == count ? Asset.Replace(text, m => m.Groups[1].Value == "img" ? Replay.PictureAlias : $"/static/{m.Groups[1].Value}/") : throw Other(what, found, count);
        }

        var (html, js, css) = (Read(Index), Read(Script), Read(Style));
        Read(English);  // the page's words, asked for by the page itself

        foreach (var edit in ScriptEdits)
        {
            var found = edit.Pattern.Count(js);
            js = found == edit.Count ? edit.Pattern.Replace(js, edit.With) : throw Other(edit.What, found, edit.Count);
        }
        js = Replay.TimerFix.AskAboutScreen(js, "hunter") ?? throw new InvalidDataException("the confirm-kill page's Taxidermize button was not found (another build of the install)");
        js = Replay.TimerFix.UnbindTaxidermize(js) ?? throw new InvalidDataException("the confirm-kill page's Taxidermize click was not found (another build of the install)");
        js = Assets("the script's picture addresses", js, AssetsInScript);

        var settings = Setting.Matches(js).Select(m => int.Parse(m.Groups[1].Value)).Distinct().ToList();
        if (settings.Count != SettingsRead) throw Other("the options page's settings", settings.Count, SettingsRead);

        script = Held(js, "text/javascript; charset=utf-8");
        style = Held(Assets("the style sheet's picture addresses", css, AssetsInStyle), "text/css; charset=utf-8");

        html = PageScript.Replace(html, "");
        var (links, heads) = (StyleLink.Count(html), HeadEnd.Count(html));
        if (links != 1) throw Other("the page's style sheet link", links, 1);
        if (heads != 1) throw Other("the page's head", heads, 1);
        var standIn = ClientPages.Embedded("stand-in.js").Replace("__PAGE__", JsonSerializer.Serialize(new { css = style.Version, js = script.Version, settings }));
        var head = $"<script>{standIn}</script>{Replay.TimerFix.KeybindingScript}{Replay.TimerFix.PaintFix}{Replay.TimerFix.CarryFix}{Replay.TimerFix.DragFix}{Replay.TimerFix.ClientStyle}";  // the last of them ends with `</head>`
        page = Encoding.Latin1.GetBytes(HeadEnd.Replace(StyleLink.Replace(html, ""), head.Replace("$", "$$")));
    }

    /// <summary>The install's previous page; null, with the reason in one line of the log, when the archives lack a file of it or it is not the build the changes are for.</summary>
    public static PreviousPage? Load(string installDir, TextWriter log)
    {
        try { return new(installDir); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            log.WriteLine($"in-game pages: the install's previous page is not served, {e.Message}; with no page in the mirror, /client has none");
            return null;
        }
    }

    /// <summary>The page itself, with the stand-in for the game's object in its head.</summary>
    public Reply Page() => new(200, [("Content-Type", "text/html; charset=utf-8"), ("Cache-Control", "no-cache")], page, "patch");

    /// <summary>The page's script or style sheet; null for any other address.</summary>
    public PageFile? FileAt(string path) => path == ScriptPath ? script : path == StylePath ? style : null;
}
