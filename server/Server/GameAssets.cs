// Files the in-game pages used to load from third-party hosts, served by the server itself (docs/server.md, "The in-game pages load Roboto from this server" and "The lodge editor's map style comes from this server too"):
// Roboto's variable fonts (upright and italic, every weight in one file each, SIL Open Font License 1.1) in the subsets of Google's own CSS for those pages that the game's languages need (cyrillic-ext, cyrillic, latin-ext, latin; the
// `unicode-range` of each is Google's), and Leaflet 0.7.1's style sheet with its two pictures (BSD 2-clause); each family with its licence text. Embedded in the server (`fonts/`, `leaflet/`), so no folder has to be deployed.
using System.Reflection;

namespace Resurgence.Server;

public static class GameAssets
{
    public const string Licence = "/static/font/roboto-LICENSE.txt";
    /// <summary>The folder of Leaflet's style sheet: its pictures are `images/layers.png` and `images/layers-2x.png` below it, as the style sheet names them.</summary>
    public const string LeafletFolder = "/static/leaflet/0.7.1/";
    public const string LeafletCss = LeafletFolder + "leaflet.css";

    /// <summary>The paws of the original website's missions pages (`.icon-paw` in both style sheets). Served only when neither the mirror nor the install has the original's picture, with our own drawing.</summary>
    public const string PawIcon = "/static/img/missions/paw_icon.png";
    static readonly Lazy<byte[]> paw = new(() => Read("pictures/paw_icon.png"));
    public static byte[] Paw => paw.Value;

    /// <summary>The subsets of Roboto and their `unicode-range`, as Google's CSS gives them (the same for the upright and the italic file); the later one wins where ranges overlap, as in Google's order.</summary>
    static readonly (string Subset, string Range)[] Subsets =
    [
        ("cyrillic-ext", "U+0460-052F, U+1C80-1C8A, U+20B4, U+2DE0-2DFF, U+A640-A69F, U+FE2E-FE2F"),
        ("cyrillic", "U+0301, U+0400-045F, U+0490-0491, U+04B0-04B1, U+2116"),
        ("latin-ext", "U+0100-02BA, U+02BD-02C5, U+02C7-02CC, U+02CE-02D7, U+02DD-02FF, U+0304, U+0308, U+0329, U+1D00-1DBF, U+1E00-1E9F, U+1EF2-1EFF, U+2020, U+20A0-20AB, U+20AD-20C4, U+2113, U+2C60-2C7F, U+A720-A7FF"),
        ("latin", "U+0000-00FF, U+0131, U+0152-0153, U+02BB-02BC, U+02C6, U+02DA, U+02DC, U+0304, U+0308, U+0329, U+2000-206F, U+20AC, U+2122, U+2191, U+2193, U+2212, U+2215, U+FEFF, U+FFFD")
    ];

    public static string FontPath(string subset, bool italic) => $"/static/font/roboto-{subset}{(italic ? "-italic" : "")}.woff2";

    /// <summary>The `@font-face` rules of the lodge editor's frame page: the upright face for weights 300 to 700 and the italic for 400 to 700, in every subset, each file asked only for the characters of its range.</summary>
    public static readonly string RobotoFaces = string.Concat(new[] { false, true }.SelectMany(italic => Subsets.Select(s =>
        $"@font-face{{font-family:'Roboto';font-style:{(italic ? "italic" : "normal")};font-weight:{(italic ? "400 700" : "300 700")};src:url({FontPath(s.Subset, italic)}) format('woff2');unicode-range:{s.Range}}}")));

    static readonly Dictionary<string, (Lazy<byte[]> Body, string Type)> Files = Build();

    static Dictionary<string, (Lazy<byte[]> Body, string Type)> Build()
    {
        var files = new Dictionary<string, (Lazy<byte[]>, string)>();
        void Add(string path, string resource, string type) => files[path] = (new(() => Read(resource)), type);
        foreach (var (subset, _) in Subsets)
            foreach (var italic in new[] { false, true })
                Add(FontPath(subset, italic), $"fonts/roboto-{subset}{(italic ? "-italic" : "")}.woff2", "font/woff2");
        Add(Licence, "fonts/roboto-LICENSE.txt", "text/plain; charset=utf-8");
        Add(LeafletCss, "leaflet/leaflet.css", "text/css");
        Add(LeafletFolder + "images/layers.png", "leaflet/layers.png", "image/png");
        Add(LeafletFolder + "images/layers-2x.png", "leaflet/layers-2x.png", "image/png");
        Add(LeafletFolder + "LICENSE.txt", "leaflet/LICENSE.txt", "text/plain; charset=utf-8");
        return files;
    }

    /// <summary>The embedded file's bytes (read once) and Content-Type for a request path on the game web host; null for any other path.</summary>
    public static (byte[] Body, string Type)? Find(string path) => Files.TryGetValue(path, out var file) ? (file.Body.Value, file.Type) : null;

    static byte[] Read(string resource)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource) ?? throw new InvalidOperationException("missing embedded file " + resource);
        var bytes = new byte[s.Length];
        s.ReadExactly(bytes);
        return bytes;
    }
}
