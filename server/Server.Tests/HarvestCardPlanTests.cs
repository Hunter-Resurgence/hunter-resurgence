using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>The harvest card the server draws for a share link is the one the website draws (#1962, #1994): <c>HarvestCardPainter.Plan</c> and <c>planCard</c> of <c>shell.js</c> (run under Node) are given the same card and picture, with the same stand-in for the width of a text,
/// and must give the same numbers: the card's box and every text's place, size, colour and squeeze. One case per setting, on pictures of several shapes.</summary>
public class HarvestCardPlanTests
{
    // the width of a text at a size: no font needed, the same formula in both
    static float Measure(string text, float size) => text.Length * size * 0.5f;

    static readonly CardLine[] Lines =
    [
        new("species", "", "Whitetail Deer (Typical) (M)"), new("score", "Trophy score:", "143.9"), new("weapon", "Weapon:", "Rifle A / Ammo Type 1 with a rather long name"), new("distance", "Shot distance:", "85.0 m"),
        new("organs", "Organs hit:", "Heart, Left lung, Right lung, Shoulder blade, Liver, Stomach"), new("shooter", "Shooter:", "Hunter01"), new("reserve", "Reserve:", "Place A"), new("date", "Date:", "2026-10-02"), new("weight", "Weight:", "130.0 kg"),
    ];

    static HarvestCardSettings Card(Func<HarvestCardSettings, HarvestCardSettings>? change = null) => (change ?? (c => c))(HarvestCardSettings.Default with { Fields = [.. HarvestCardSettings.FieldKeys], Place = "free", X = 0, Y = 1, Layout = "column", Size = 0.0195, Pad = 0.8 });  // a free card is the base: the corner, dragged and rounded cases below are free cards

    // a case per new setting, and per old preset (a quick start of the editor)
    static readonly (string Name, HarvestCardSettings Card)[] Cards =
    [
        ("free corner", Card()),
        ("the default", HarvestCardSettings.Default),
        ("corner top-right", Card(c => c with { X = 1, Y = 0 })),
        ("dragged", Card(c => c with { X = 0.37, Y = 0.61 })),
        ("bottom band", Card(c => c with { Place = "band", Y = 1, Layout = "lines" })),
        ("top band", Card(c => c with { Place = "band", Y = 0, Layout = "lines" })),
        ("band between", Card(c => c with { Place = "band", Y = 0.4, Layout = "lines" })),
        ("band in a column", Card(c => c with { Place = "band", Y = 1, Layout = "column" })),
        ("band on one line", Card(c => c with { Place = "band", Y = 0, Layout = "line" })),
        ("smallest text", Card(c => c with { Size = HarvestCardSettings.SizeMin })),
        ("biggest text", Card(c => c with { Size = HarvestCardSettings.SizeMax })),
        ("size between", Card(c => c with { Size = 0.0333 })),
        ("lines", Card(c => c with { Layout = "lines", X = 0.5, Y = 0.5 })),
        ("one line", Card(c => c with { Layout = "line", X = 0.2, Y = 1 })),
        ("spacing", Card(c => c with { Gap = 2.5, Layout = "lines" })),
        ("spacing in a column", Card(c => c with { Gap = 1.25 })),
        ("no padding", Card(c => c with { Pad = 0 })),
        ("wide padding", Card(c => c with { Pad = HarvestCardSettings.PadMax, Y = 0.3 })),
        ("no rounding", Card(c => c with { Radius = 0 })),
        ("round", Card(c => c with { Radius = HarvestCardSettings.RadiusMax })),
        ("shadow", Card(c => c with { Shadow = true, Opacity = 0 })),
        ("values only", Card(c => c with { Bare = ["score", "distance", "date"] })),
        ("all values only", Card(c => c with { Bare = [.. HarvestCardSettings.FieldKeys] })),
        ("accent on other fields", Card(c => c with { Accented = ["score", "date", "weight"] })),
        ("no accent", Card(c => c with { Accented = [] })),
        ("no mark", Card(c => c with { Mark = false })),
        ("no fields", Card(c => c with { Fields = [] })),
    ];

    // 16:9, a 4K wide frame, a very wide one, a portrait one and a small one
    static readonly (int W, int H)[] Pictures = [(1600, 900), (3840, 2160), (4000, 800), (600, 900), (320, 180)];

    const string Harness = """
        const noop = () => { };
        globalThis.window = { scrollTo: noop, scrollY: 0 };
        globalThis.history = { pushState: noop, replaceState: noop };
        globalThis.location = { href: 'http://x/' };
        globalThis.ResizeObserver = class { observe() { } };
        globalThis.addEventListener = noop;
        globalThis.document = { documentElement: {}, addEventListener: noop, activeElement: null };
        const { planCard } = await import(process.argv[2]);
        const { readFileSync } = await import('node:fs');
        const cases = JSON.parse(readFileSync(process.argv[3], 'utf8'));
        const measure = (text, size) => text.length * size * 0.5;
        console.log(JSON.stringify(cases.map(c => planCard({ x: 0, y: 0, w: c.w, h: c.h }, c.card, c.lines, c.mark, measure))));
        """;

    static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "hunter-resurgence.slnx"))) dir = dir.Parent!;
        return dir.FullName;
    }

    // the card's fields, in its order, as the lines both painters are given
    static CardLine[] LinesOf(HarvestCardSettings card) => [.. card.Fields.Select(k => Lines.Single(l => l.Key == k))];

    static JsonNode? WebCard(HarvestCardSettings s) => JsonNode.Parse(s.ToJson().ToJsonString());

    static JsonArray RunShell(IEnumerable<(string Name, HarvestCardSettings Card)> cards, (int W, int H) picture)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cardplan-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var input = new JsonArray([.. cards.Select(c => (JsonNode?)new JsonObject
            {
                ["w"] = picture.W, ["h"] = picture.H, ["card"] = WebCard(c.Card), ["mark"] = c.Card.Mark ? "Hunter Resurgence" : null,
                ["lines"] = new JsonArray([.. LinesOf(c.Card).Select(l => (JsonNode?)new JsonObject { ["key"] = l.Key, ["label"] = l.Label, ["value"] = l.Value })]),
            })]);
            var (script, data) = (Path.Combine(dir, "plan.mjs"), Path.Combine(dir, "cases.json"));
            File.WriteAllText(script, Harness);
            File.WriteAllText(data, input.ToJsonString());
            var shell = new Uri(Path.Combine(Root(), "src", "Ui", "wwwroot", "shell.js")).AbsoluteUri;
            using var node = Process.Start(new ProcessStartInfo("node", [script, shell, data]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var output = node.StandardOutput.ReadToEndAsync();
            var error = node.StandardError.ReadToEndAsync();
            Assert.True(node.WaitForExit(60_000), "node did not end");
            Assert.True(node.ExitCode == 0, error.GetAwaiter().GetResult());
            return JsonNode.Parse(output.GetAwaiter().GetResult())!.AsArray();
        }
        finally { Directory.Delete(dir, true); }
    }

    static void Near(double expected, JsonNode? actual, string what) => Assert.True(Math.Abs(expected - actual!.GetValue<double>()) < 0.02, $"{what}: server {expected}, website {actual}");

    [Fact]
    public void TheServersLayoutIsTheWebsitesForEverySettingOnPicturesOfSeveralShapes()
    {
        foreach (var picture in Pictures)
        {
            var website = RunShell(Cards, picture);
            foreach (var ((name, card), web) in Cards.Zip(website))
            {
                var where = $"{name} on {picture.W}x{picture.H}";
                var plan = HarvestCardPainter.Plan(picture.W, picture.H, card, LinesOf(card), Measure);
                if (web is null) { Assert.Null(plan); continue; }
                Assert.NotNull(plan);
                var box = web["box"]!;
                Near(plan.U, web["u"], where + " u");
                (string, float, JsonNode?)[] boxes = [("x", plan.X, box["x"]), ("y", plan.Y, box["y"]), ("w", plan.W, box["w"]), ("h", plan.H, box["h"]), ("r", plan.Radius, box["r"])];
                foreach (var (key, server, site) in boxes) Near(server, site, $"{where} box {key}");
                var texts = web["texts"]!.AsArray();
                Assert.True(plan.Texts.Count == texts.Count, $"{where}: {plan.Texts.Count} texts on the server, {texts.Count} on the website");
                foreach (var (t, w) in plan.Texts.Zip(texts))
                {
                    Assert.Equal(t.Text, w!["t"]!.GetValue<string>());
                    Assert.Equal(t.Accent, w["accent"]!.GetValue<bool>());
                    Near(t.X, w["x"], $"{where} '{t.Text}' x"); Near(t.Y, w["y"], $"{where} '{t.Text}' y"); Near(t.Size, w["size"], $"{where} '{t.Text}' size"); Near(t.Alpha, w["a"], $"{where} '{t.Text}' alpha");
                    if (t.MaxWidth is { } mw) Near(mw, w["mw"], $"{where} '{t.Text}' squeeze"); else Assert.Null(w["mw"]);
                }
                var shadow = web["shadow"];
                Assert.Equal(plan.Shadow is not null, shadow is not null);
                if (plan.Shadow is var (dx, dy, blur)) { Near(dx, shadow!["dx"], where + " shadow dx"); Near(dy, shadow["dy"], where + " shadow dy"); Near(blur, shadow["blur"], where + " shadow blur"); }
            }
        }
    }

    [Fact]
    public void TheCardAndItsTextStayInsideThePictureAtEveryPositionAndSize()
    {
        foreach (var (w, h) in Pictures)
            foreach (var size in new[] { HarvestCardSettings.SizeMin, 0.0195, HarvestCardSettings.SizeMax })
                foreach (var layout in HarvestCardSettings.Layouts)
                    foreach (var place in HarvestCardSettings.Places)
                        foreach (var (x, y) in new[] { (0.0, 0.0), (1.0, 0.0), (0.0, 1.0), (1.0, 1.0), (0.5, 0.5) })
                        {
                            var plan = HarvestCardPainter.Plan(w, h, Card(c => c with { Size = size, Layout = layout, Place = place, X = x, Y = y, Pad = HarvestCardSettings.PadMax, Gap = HarvestCardSettings.GapMax }), Lines, Measure)!;
                            var where = $"{w}x{h} size {size} {layout} {place} at {x},{y}";
                            Assert.True(plan.X >= -0.01 && plan.Y >= -0.01 && plan.X + plan.W <= w + 0.01 && plan.Y + plan.H <= h + 0.01, $"{where}: box {plan.X},{plan.Y} {plan.W}x{plan.H}");
                            // and so is every text (a one-line card is made smaller until it is, a long value is squeezed)
                            foreach (var t in plan.Texts) Assert.True(t.X + (t.MaxWidth ?? Measure(t.Text, t.Size)) <= w + 0.01, $"{where}: '{t.Text}' ends at {t.X + (t.MaxWidth ?? Measure(t.Text, t.Size))}");
                        }
    }

    static byte[] Grey(int w, int h)
    {
        using var bitmap = new SKBitmap(w, h);
        bitmap.Erase(new SKColor(200, 200, 200));
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray();
    }

    // the drawn picture has the card where the plan says: dark in its box (the default's black at 70 %), plain grey beside it
    [Theory]
    [InlineData(0.0, 1.0)]
    [InlineData(1.0, 0.0)]
    [InlineData(0.4, 0.6)]
    public void TheDrawnCardIsWhereItsPlanSaysAndAFreeCardMovesWithXAndY(double x, double y)
    {
        var card = Card(c => c with { X = x, Y = y, Radius = 0 });
        var jpeg = Grey(1200, 675);
        var (bytes, outcome) = HarvestCardPainter.Draw(jpeg, card, Lines);
        Assert.Equal(CardDraw.Drawn, outcome);
        using var drawn = SKBitmap.Decode(bytes);
        var plan = HarvestCardPainter.Plan(drawn.Width, drawn.Height, card, Lines, (t, s) => { using var f = new SKFont(SKTypeface.Default, s); return f.MeasureText(t); })!;
        // the pad of the box (no text there) is the darkened background; the picture's far corner is untouched
        var inside = drawn.GetPixel((int)(plan.X + plan.U * 0.2f), (int)(plan.Y + plan.U * 0.2f));
        Assert.True(inside.Red < 100, $"the card's corner is {inside}");
        var (cx, cy) = (x < 0.5 ? drawn.Width - 5 : 5, y < 0.5 ? drawn.Height - 5 : 5);
        Assert.True(drawn.GetPixel(cx, cy).Red > 180, "the opposite corner is the picture's own");
    }

    [Fact]
    public void ATextShadowDarkensThePictureAroundTheTextOfACardWithNoBackground()
    {
        var jpeg = Grey(1200, 675);
        static int Dark(byte[] picture)
        {
            using var bitmap = SKBitmap.Decode(picture);
            var dark = 0;
            for (var y = 0; y < bitmap.Height; y++)
                for (var x = 0; x < bitmap.Width; x++)
                    if (bitmap.GetPixel(x, y).Red < 150) dark++;
            return dark;
        }
        var plain = Dark(HarvestCardPainter.Draw(jpeg, Card(c => c with { Place = "free", Layout = "column", Size = 0.0195, Opacity = 0, Colors = c.Colors with { Fg = "#ffffff", Accent = "#ffffff" } }), Lines).Bytes!);
        var shadowed = Dark(HarvestCardPainter.Draw(jpeg, Card(c => c with { Place = "free", Layout = "column", Size = 0.0195, Opacity = 0, Shadow = true, Colors = c.Colors with { Fg = "#ffffff", Accent = "#ffffff" } }), Lines).Bytes!);
        Assert.Equal(0, plain);  // white text on grey: nothing dark
        Assert.True(shadowed > 500, $"{shadowed} dark pixels");
    }
}
