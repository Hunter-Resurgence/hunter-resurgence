using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

/// <summary>The game opens the in-game page twice at the start of a hunt (`/client#loading`, then `/client?cb=…` as soon as `connect` is answered). When the second load starts while the first page is still
/// loading its style sheets and scripts, the browser cancels the first, and the game takes that cancel for the failure of the second and shows its error page (#476). Served here, a `#loading` page has nothing left to
/// load once its HTML is parsed: each `<link rel="stylesheet">` becomes `rel="hr-defer"` and each `<script src>` a `data-hr-src`, and a small script puts them back in place, in their order, on the turn after
/// the window's `load` event, so the page's own load ends one round trip after the request and a later cancel can no longer be reported as a failure. Every other page (the menus: `#inventory`, `#missions`,
/// `#pause_menu`, … are opened once) gets them back at `DOMContentLoaded`, before its load ends, so the load waits for them as on the original page and the game shows its browser only once the page is built
/// (#1652: a load that ended on the bare page showed the previous page's last picture and a black gap). A reply the browser must revalidate (`Cache-Control: no-cache`:
/// the rewritten page, scripts, style sheets and locale scripts) gets an `ETag` of its body, and a request that names it gets `304 Not Modified` without the body.</summary>
public static class FirstLoad
{
    static readonly Regex Sheet = new(@"(<link\b[^>]*?\srel=([""']?))stylesheet(?=\2[\s/>])", RegexOptions.ECMAScript | RegexOptions.IgnoreCase),
        Src = new(@"(<script\b[^>]*?\s)src=", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    // scripts added with async=false run in the order they were added, while they download side by side. A `#loading` page may set `window.hrReady` (a promise) to hold them until it has what they read at their start (<see cref="Replay.Game"/> sets the in-game page's locale);
    // a menu page does not wait for it (an answer comes after the load would have ended): the language is fixed for the game's run and the start's `#loading` page has already stored it
    const string Loader = "<script>(function(){function put(){var d=document;[].forEach.call(d.querySelectorAll(\"link[rel=hr-defer],script[data-hr-src]\"),function(o){var n=d.createElement(o.tagName);"
        + "if(o.tagName===\"LINK\"){n.rel=\"stylesheet\";n.href=o.getAttribute(\"href\")}else{n.async=false;var s=o.getAttribute(\"data-hr-src\"),l;try{l=localStorage.getItem(\"hrLocale\")||JSON.parse(localStorage.getItem(\"jStorage\")).locale}catch(e){}"
        // the game's language as the head script last stored it (`hrLocale`), else the page's: a page stores a reply's locale over its own, and a menu page puts its scripts in before the head script has put it back
        // the page's script in another language than English is asked for with it: its fixed words are then that language's (FixedTexts, #2286)
        + "if(/^(?!en)[a-z]{2}_/i.test(l||\"\")&&s.indexOf(\"/client.js\")>0)s+=(s.indexOf(\"?\")<0?\"?\":\"&\")+\"lang=\"+encodeURIComponent(l);n.src=s}o.parentNode.replaceChild(n,o)})}"
        + "if(/^#loading/.test(location.hash))addEventListener(\"load\",function(){Promise.resolve(window.hrReady).then(function(){setTimeout(put)})});else document.addEventListener(\"DOMContentLoaded\",put)})()</script>";

    /// <summary>The loading page (`/client#loading/&lt;reserve&gt;`) takes the reserve's name, and with it the picture its style sheet has for that reserve, from `reserves` of the page's local storage (`jStorage`), which the page stores only
    /// with the application data a later page loads: an empty profile showed a black "LOADING" (#2265). This head script, after the one that stores the game's language and holds the page's scripts (<see cref="Replay"/>), puts each reserve's id and
    /// name there first, in that language. It writes only into a storage without the data's mark `globalApplicationToken` (the page stores its list together with it, so a list without it is this script's own, refreshed each time) and never writes the mark, so the page still loads the whole data and replaces this list. "" without a named reserve.</summary>
    public static string ReserveList(IEnumerable<KeyValuePair<long, string?>> reserves, ItemTexts texts)
    {
        var english = reserves.Where(r => !string.IsNullOrEmpty(r.Value)).ToDictionary(r => r.Key, r => r.Value!);
        if (english.Count == 0) return "";
        // by the page's language code, the names that differ from the English ones; the serialiser's default escaping keeps every name inside the script, and in ASCII (the page is rewritten as Latin1)
        var others = GameTokens.PageLanguages
            .Select(l => (Code: l, Names: english.Select(r => (r.Key, English: r.Value, Name: texts.Reserve(l, r.Key, r.Value))).Where(n => n.Name != n.English).ToDictionary(n => n.Key, n => n.Name)))
            .Where(l => l.Names.Count > 0).ToDictionary(l => l.Code, l => l.Names);
        return "<script>(function(){if(!/^#loading/.test(location.hash))return;var R=" + JsonSerializer.Serialize(english) + ",T=" + JsonSerializer.Serialize(others)
            + ";window.hrReady=window.hrReady.then(function(){try{var o={};try{o=JSON.parse(localStorage.getItem(\"jStorage\")||\"{}\")||{}}catch(e){}if(o.globalApplicationToken)return;var n=T[o.locale]||{};"
            + "o.reserves=Object.keys(R).map(function(k){return{id:+k,name:n[k]||R[k]}});localStorage.setItem(\"jStorage\",JSON.stringify(o))}catch(e){}})})()</script>";
    }

    // The Game settings' Page size (#1972) reaches the page only through the game's browser: `GET /client` carries no account, cookie or token, so the server cannot know the player's choice. The launcher (`LauncherBridge.PageSizeSwitches`) sets the
    // browser's default size of fixed-width text to 14 (125 %) or 15 (150 %) and turns its viewport handling on; this script reads that number back from an element it removes again, and asks with a viewport tag for the page to be laid out on the
    // window divided by the size and drawn at that size. It is the browser's own page scale, so positions in scripts stay those of the page. The pages' own boxes are 1024 wide, and a scaled page cannot be scrolled sideways by the game's wheel,
    // and its root does not scroll, so the size is at most the window's width over 1024 and its height over PageHeight (never under 100 %). Any other number, or a probe that fails, leaves the page at 100 %. It must stay the first thing in the head: before any style sheet or script, so before the first paint.
    // Why the browser and not the server: the page's first #loading load goes out together with the connect, so there is no time to ask; the size belongs to the computer's screen, not to the account; and a page that asked with its token after loading would be drawn at 100 % and then jump.
    // The changed default shows nowhere else because the game's pages give code and pre text a size of their own: a page of ours that shows fixed-width text without one would follow the player's page size.
    // Known limit: the size is worked out once per page load, so a resized window keeps it until the next one. With the cap, 150 % is full at 1920x1080, about 108 % at 1366x768, and 100 % at a width of 1024 or a height of 710 and below.
    const string PageHeight = "710";  // in the page's own pixels: the lowest control of the tallest page (the missions list) ends at about 694, and the root does not scroll
    const string SizeScript = "<script>(function(){try{var d=document,e=d.documentElement,p=e.appendChild(d.createElement(\"i\"));p.style.font=\"medium monospace\";"
        + "try{var k={\"14px\":1.25,\"15px\":1.5}[getComputedStyle(p).fontSize]}finally{e.removeChild(p)}if(k){k=Math.max(1,Math.min(k,innerWidth/1024,innerHeight/" + PageHeight + "));var m=d.createElement(\"meta\");m.name=\"viewport\";"
        + "m.content=\"initial-scale=\"+k+\",minimum-scale=\"+k+\",maximum-scale=\"+k+\",user-scalable=no\";d.head.appendChild(m)}}catch(x){}})()</script>";
    static readonly Regex Head = new(@"<head\b[^>]*>", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);

    /// <summary>The page with <see cref="SizeScript"/> first in its head; as it was without a `&lt;head&gt;`.</summary>
    static Reply Sized(Reply reply)
    {
        var page = Encoding.Latin1.GetString(reply.Body);
        return Head.Match(page) is { Success: true } head ? reply with { Body = Encoding.Latin1.GetBytes(page.Insert(head.Index + head.Length, SizeScript)), Source = "patch" } : reply;
    }

    public static Reply Apply(Req r, Reply reply)
    {
        if (reply.Status != 200 || r.Method != "GET") return reply;
        if (r.Path == "/client") reply = Defer(Sized(reply));
        if (!reply.Headers.Any(h => h.Name.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase) && h.Value == "no-cache")) return reply;
        var tag = "\"" + Convert.ToHexStringLower(SHA256.HashData(reply.Body), 0, 12) + "\"";
        List<(string Name, string Value)> headers = [.. reply.Headers, ("ETag", tag)];
        return r.Header("If-None-Match")?.Split(',', StringSplitOptions.TrimEntries).Any(t => t == tag || t == "W/" + tag) == true  // weak comparison: a proxy may weaken the tag
            ? new(304, headers, [], reply.Source) : reply with { Headers = headers };
    }

    /// <summary>The page with its style sheets and scripts added back by the loader (after its load on a `#loading` page, before its load ends on the others); as it was when it has no `</head>` for the loader or nothing to defer.</summary>
    static Reply Defer(Reply reply)
    {
        var was = Encoding.Latin1.GetString(reply.Body);  // Latin1 keeps every byte of the rest of the page as it was
        var page = Src.Replace(Sheet.Replace(was, "${1}hr-defer"), "${1}data-hr-src=");
        var head = page.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return page == was || head < 0 ? reply : reply with { Body = Encoding.Latin1.GetBytes(page.Insert(head, Loader)), Source = "patch" };
    }
}

public sealed partial class State
{
    volatile Tuple<ItemTexts, string>? reserveList;

    /// <summary><see cref="FirstLoad.ReserveList"/> of this server's reserves; made again only for other item texts.</summary>
    public string ReserveListScript()
    {
        var texts = ItemTexts;
        if (reserveList is { } made && made.Item1 == texts) return made.Item2;
        var script = FirstLoad.ReserveList(reserves, texts);
        reserveList = Tuple.Create(texts, script);
        return script;
    }
}
