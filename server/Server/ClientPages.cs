// Which page `/client` is (docs/server/current-build.md#previous-page): the mirror's page when the mirror has one, else the previous page of the install's archives (PreviousPage.cs).
// Some routes have a page of this server's own (pages/): the server never sees the part of the address after `#`, so whichever page is served carries those routes in a script at the
// start of its head, which picks there. So far they are the two lodge routes, which the previous page has not.
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

/// <summary>A script or style sheet of an in-game page, held in memory. The page names it with a token of its content (<see cref="Version"/>), so a browser keeps it until it changes.</summary>
public sealed class PageFile(byte[] body, string type)
{
    public string Version { get; } = Convert.ToHexStringLower(SHA256.HashData(body), 0, 8);

    public Reply Served(Req r) => ClientPages.Compressed(r, new(200, [("Content-Type", type), ("Cache-Control", "public, max-age=31536000, immutable")], body, "patch"));
}

public static class ClientPages
{
    /// <summary>The routes with a page of this server's own, each with its script's address. Both are pages the previous page has not, so it takes them without being told to.</summary>
    public static readonly string[] OwnRoutes = ["lodge_select", "lodge_edit"];
    const string LodgePath = "/own/lodge.js";

    static readonly Lazy<PageFile> Lodge = new(() => new(Encoding.UTF8.GetBytes(Embedded("lodge.js")), "text/javascript; charset=utf-8"));

    static readonly Regex Head = new(@"<head\b[^>]*>", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    /// <summary>The previous page's words: the install's locale script (<see cref="Replay.ArchiveFile"/>), with the server's labels.</summary>
    const string InstallTexts = "/static/app/previous/locale/";

    internal static string Embedded(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("pages/" + name) ?? throw new InvalidOperationException("missing embedded file pages/" + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The setting `client_pages`: for a route of <see cref="OwnRoutes"/>, `own` (this server's page) or `default` (the page that is served anyway). Absent: null.</summary>
    public static JsonObject? ParseSetting(JsonNode? node) => node switch
    {
        null => null,
        JsonObject o when o.All(p => OwnRoutes.Contains(p.Key) && p.Value is JsonValue v && v.TryGetValue<string>(out var s) && s is "own" or "default") => (JsonObject)o.DeepClone(),
        _ => throw new InvalidDataException($"client_pages: an object whose keys are pages with an own version ({string.Join(", ", OwnRoutes)}) and whose values are \"own\" or \"default\""),
    };

    static bool SetOwn(JsonObject cfg, string route) => (string?)(cfg["client_pages"] as JsonObject)?[route] == "own";

    static bool MirrorHasPage(Replay.Game game) => Replay.MirrorPath(game.MirrorDir, game.GameWeb, "/client") is not null;

    /// <summary>At the server's start: reads the previous page where it is needed, so that a file it lacks is logged now, and lists the pages that are not the default.</summary>
    public static void LogChoice(Replay.Game game, TextWriter log)
    {
        if (!MirrorHasPage(game) && game.Previous.Value is not null) log.WriteLine("in-game pages: the mirror has no page, /client is the install's previous page");
        if (OwnRoutes.Where(route => SetOwn(game.Cfg, route)).ToList() is { Count: > 0 } own)
            log.WriteLine($"in-game pages: this server's own page for {string.Join(", ", own)} (client_pages)");
    }

    /// <summary>The reply for the addresses of the in-game pages that are not served as the other files are; null for every other request, `/client` included when the mirror's page is
    /// served as it is. <paramref name="serve"/> answers a request as the other files are answered.</summary>
    public static Reply? Serve(Replay.Game game, Req r, Func<Req, Reply> serve)
    {
        if (r.Method is not ("GET" or "HEAD") || r.Host != game.GameWeb) return null;
        if (r.Path == LodgePath) return Lodge.Value.Served(r);
        if (r.Path.StartsWith("/previous/", StringComparison.Ordinal)) return MirrorHasPage(game) ? null : game.Previous.Value?.FileAt(r.Path)?.Served(r);
        if (r.Path.StartsWith(InstallTexts, StringComparison.Ordinal)) return Compressed(r, FirstLoad.Apply(r, serve(r)));
        if (FixedTexts.Serve(r, serve) is { } worded) return FirstLoad.Apply(r, worded);  // a page script asked for in the player's language (#2286)
        if (r.Path != "/client") return null;

        var mirror = MirrorHasPage(game);
        var cfg = game.Cfg;
        var own = OwnRoutes.Where(route => !mirror || SetOwn(cfg, route)).ToDictionary(route => route, _ => $"{LodgePath}?v={Lodge.Value.Version}");
        if (mirror && own.Count == 0) return null;  // as without this file
        if ((mirror ? serve(r) : game.Previous.Value?.Page()) is not { Status: 200 } reply) return null;
        var page = Encoding.Latin1.GetString(reply.Body);
        if (own.Count > 0 && Head.Match(page) is { Success: true } head)
        {
            var script = "<script>" + Embedded("own-pages.js").Replace("__PAGES__", JsonSerializer.Serialize(own)) + "</script>";
            reply = new(200, [.. reply.Headers.Where(h => !h.Name.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase)), ("Cache-Control", "no-cache")],
                Encoding.Latin1.GetBytes(page.Insert(head.Index + head.Length, script)), "patch");
        }
        return FirstLoad.Apply(r, reply);
    }

    static readonly ConditionalWeakTable<byte[], byte[]> Packed = [];
    static readonly ConcurrentDictionary<string, byte[]> Tagged = [];  // a body that is made again at each request (a locale script), by its `ETag`

    /// <summary>A 200 reply compressed with gzip for a browser that takes it; a body served again is compressed once.</summary>
    internal static Reply Compressed(Req r, Reply reply)
    {
        if (reply.Status != 200) return reply;
        List<(string Name, string Value)> headers = [.. reply.Headers, ("Vary", "Accept-Encoding")];
        if (r.Header("Accept-Encoding")?.Contains("gzip", StringComparison.OrdinalIgnoreCase) != true) return reply with { Headers = headers };
        headers.Add(("Content-Encoding", "gzip"));
        var tag = reply.Headers.FirstOrDefault(h => h.Name == "ETag").Value;
        return reply with { Headers = headers, Body = tag is null ? Packed.GetValue(reply.Body, Gzip) : Tagged.GetOrAdd(tag, static (_, body) => Gzip(body), reply.Body) };
    }

    static byte[] Gzip(byte[] body)
    {
        using var into = new MemoryStream();
        using (var zip = new GZipStream(into, CompressionLevel.Optimal)) zip.Write(body);
        return into.ToArray();
    }
}
