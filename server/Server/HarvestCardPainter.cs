// The harvest card of a trophy shot, drawn by the server for the share link (#1962): a JPEG in, the same picture with a text box on it out, as a JPEG. SkiaSharp with its native Linux assets, Roboto loaded from the embedded TTFs
// (the build without system libraries has no font manager). Pure: no store, no clock, so a test draws without a server.
using SkiaSharp;

namespace Resurgence.Server;

/// <summary>One line of the card: its field's key, its label (empty for the species) and its value.</summary>
internal readonly record struct CardLine(string Key, string Label, string Value);

/// <summary>How a draw ended (<see cref="HarvestCardPainter.Draw"/>).</summary>
internal enum CardDraw { Drawn, Plain, Retry }

static class HarvestCardPainter
{
    /// <summary>A picture larger than this is never decoded.</summary>
    const long MaxPixels = 50_000_000;
    const int MaxSide = 12_000;

    /// <summary>The card's picture is at most this long: a share preview is shown small, and a 50-megapixel decode into a bitmap is not held for it.</summary>
    public const int MaxOutput = 2048;

    /// <summary>The mark of a card that shows it (the website's, `HarvestCardLines.Mark`).</summary>
    const string MarkText = "Hunter Resurgence";

    // the upright Roboto subsets in the order a character is looked for: the first one that has its glyph draws it
    // One Roboto weight only: the bold texts look lighter than in the website's viewer. A known difference, the layout is the same.
    static readonly Lazy<SKTypeface[]> Faces = new(() => [.. new[] { "latin", "latin-ext", "cyrillic", "cyrillic-ext" }.Select(subset =>
    {
        var stream = typeof(HarvestCardPainter).Assembly.GetManifestResourceStream($"fonts/roboto-{subset}.ttf") ?? throw new InvalidOperationException($"the embedded font roboto-{subset}.ttf is missing");
        // the typeface takes the stream over and reads it for as long as it lives (the process): it is not disposed here, only when no typeface came of it
        var face = SKTypeface.FromStream(stream);
        if (face is null) stream.Dispose();
        return face ?? throw new InvalidOperationException($"roboto-{subset}.ttf is no font SkiaSharp reads");
    })]);

    // a draw holds the picture and its decoded pixels in memory: two at a time, whatever the number of readers. A request asks for its turn before it reads anything (State.CardPictureAsync): it waits without holding a thread,
    // up to 10 seconds, and at most MaxWaiting of them wait (the next is told to ask again at once): a burst of uncached links costs memory for a counter, not for a picture each. Settable for the tests.
    internal static SemaphoreSlim Draws = new(2);
    internal static TimeSpan WaitForADraw = TimeSpan.FromSeconds(10);
    internal static int MaxWaiting = 16;
    static int waiting;

    /// <summary>How many draws wait for a turn now (the tests wait for it).</summary>
    internal static int Waiting => Volatile.Read(ref waiting);

    /// <summary>Wait for a turn to draw, which <see cref="Leave"/> gives back; false when there is none to wait for (too many waiting, or over <see cref="WaitForADraw"/> for it): the request is 503.</summary>
    public static async Task<bool> EnterAsync()
    {
        if (Draws.Wait(0)) return true;
        if (Interlocked.Increment(ref waiting) > MaxWaiting)
        {
            Interlocked.Decrement(ref waiting);
            return false;
        }
        try
        {
            return await Draws.WaitAsync(WaitForADraw);
        }
        finally
        {
            Interlocked.Decrement(ref waiting);
        }
    }

    public static void Leave() => Draws.Release();

    /// <summary>The picture with the card on it, a JPEG, by a caller that has a turn (<see cref="EnterAsync"/>): `Drawn`; `Plain` with no bytes for bytes that are no JPEG this reads (not a JPEG, a side over 12,000 px, over 50 megapixels, a decode that
    /// failed: the picture's fault, so it is served as it is); `Retry` for a draw that could not finish (no memory, a resize or encode that gave nothing: not the picture's fault, nothing is stored and the request is 503).
    /// `lines` are the card's items in order; the settings' mark adds the server's name.</summary>
    public static (byte[]? Bytes, CardDraw Outcome) Draw(byte[] jpeg, HarvestCardSettings settings, IReadOnlyList<CardLine> lines)
    {
        try
        {
            return Render(jpeg, settings, lines);
        }
        catch (Exception e) when (e.GetType() == typeof(Exception))  // SkiaSharp throws a plain Exception when it cannot allocate: try again later; a missing native library or font is another type and reaches the error handler
        {
            return (null, CardDraw.Retry);
        }
    }

    static (byte[]? Bytes, CardDraw Outcome) Render(byte[] jpeg, HarvestCardSettings settings, IReadOnlyList<CardLine> lines)
    {
        const CardDraw Plain = CardDraw.Plain, Retry = CardDraw.Retry;
        if (jpeg.Length < 3 || jpeg[0] != 0xFF || jpeg[1] != 0xD8 || jpeg[2] != 0xFF) return (null, Plain);  // nothing else is decoded
        using var codec = SKCodec.Create(new SKMemoryStream(jpeg));
        if (codec is not { EncodedFormat: SKEncodedImageFormat.Jpeg }) return (null, Plain);
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || (long)width * height > MaxPixels) return (null, Plain);
        var longest = Math.Max(width, height);
        var scaled = longest <= MaxOutput ? codec.Info.Size : codec.GetScaledDimensions(Math.Min(1f, (float)Math.Ceiling(MaxOutput * 8.0 / longest) / 8));  // a JPEG decodes at the smallest eighth that still covers the box
        using var decoded = new SKBitmap(new SKImageInfo(scaled.Width, scaled.Height, SKImageInfo.PlatformColorType, SKAlphaType.Opaque));
        if (codec.GetPixels(decoded.Info, decoded.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return (null, Plain);
        var side = Math.Max(decoded.Width, decoded.Height);
        using var fitted = side > MaxOutput  // the decoder leaves it when one side already fits
            ? decoded.Resize(new SKImageInfo((int)Math.Max(1, Math.Round((double)decoded.Width * MaxOutput / side)), (int)Math.Max(1, Math.Round((double)decoded.Height * MaxOutput / side)), decoded.ColorType, SKAlphaType.Opaque), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            : null;
        if (side > MaxOutput && fitted is null) return (null, Retry);
        var bitmap = fitted ?? decoded;
        using (var canvas = new SKCanvas(bitmap))
            Paint(canvas, bitmap.Width, bitmap.Height, settings, lines);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);  // a new encode carries none of the original's metadata
        return data is null ? (null, Retry) : (data.ToArray(), CardDraw.Drawn);
    }

    // The layout of the website's card (`planCard` and `paintCard` of `shell.js`, #1961 and #1994), item for item: sizes are fractions of the picture's width, the numbers of both are compared by a test.
    // `Plan` is the arithmetic alone (where the box and every text go), with the width of a text given; `Paint` draws a plan.
    internal sealed record PlanText(string Text, float X, float Y, float Size, bool Accent, float Alpha, float? MaxWidth);

    /// <summary>The card's box (a band is the picture's width; a corner of radius 0 is square) and its texts; <see cref="Shadow"/> the text shadow's offset and blur when the card has one.</summary>
    internal sealed record CardPlan(float U, float X, float Y, float W, float H, float Radius, List<PlanText> Texts, (float Dx, float Dy, float Blur)? Shadow);

    // an item of the card: a label and its value (the species is bigger), or the mark; Lw the label's width with its gap, Vw the value's, squeezed to fit the card's width
    sealed record Item(string Label, string Value, bool Species, bool Accent, bool Mark, float Lw, float Vw, float H)
    {
        public float W => Lw + Vw;
    }

    sealed record Layout(float Need, float W, float H, float Pad, float Margin, List<Item> Items, List<List<Item>>? Rows, float GapH, float GapV);

    static Layout Measure(float width, HarvestCardSettings s, IReadOnlyList<CardLine> lines, string? mark, float u, Func<string, float, float> measure)
    {
        var (pad, line, margin) = ((float)s.Pad * u, u * 1.4f, u * 0.9f);
        var (gapH, gapV) = ((1.4f + (float)s.Gap) * u, (float)s.Gap * u);
        var band = IsBand(s);
        var maxW = band ? width - 2 * pad : s.Layout == "line" ? width - 2 * margin - 2 * pad : width * 0.62f - 2 * pad;
        var items = lines.Select(l =>
        {
            var species = l.Key == "species";
            var label = species || s.Bare.Contains(l.Key) ? "" : l.Label;
            var lw = label == "" ? 0 : measure(label, u) + u * 0.4f;
            return new Item(label, l.Value, species, s.Accented.Contains(l.Key), false, lw, Math.Max(1, Math.Min(measure(l.Value, species ? u * 1.25f : u), maxW - lw)), species ? line * 1.25f : line);
        }).ToList();
        if (mark is not null) items.Add(new Item("", mark, false, true, true, 0, measure(mark, u * 0.8f), line * 0.8f));
        if (s.Layout == "column")
            return new Layout(items.Max(i => i.W) + 2 * pad, items.Max(i => i.W) + 2 * pad, items.Sum(i => i.H) + gapV * (items.Count - 1) + 2 * pad, pad, margin, items, null, gapH, gapV);
        // the items flow across the card and wrap (one line: they do not); the mark ends the last row
        var rows = new List<List<Item>> { new() };
        var x = 0f;
        foreach (var item in items)
        {
            if (s.Layout == "lines" && x > 0 && x + item.W > maxW) { rows.Add([]); x = 0; }
            rows[^1].Add(item);
            x += item.W + gapH;
        }
        var rowsWidth = rows.Max(r => r.Sum(i => i.W) + gapH * (r.Count - 1));
        return new Layout(rowsWidth + 2 * pad, band ? width : rowsWidth + 2 * pad, rows.Sum(r => r.Max(i => i.H)) + gapV * (rows.Count - 1) + 2 * pad, pad, margin, items, rows, gapH, gapV);
    }

    static bool IsBand(HarvestCardSettings s) => s.Place == "band";

    /// <summary>Where the card and its texts go on a picture of `width` x `height`; null when there is nothing to draw. `measure` is the width of a text at a size.</summary>
    internal static CardPlan? Plan(float width, float height, HarvestCardSettings s, IReadOnlyList<CardLine> lines, Func<string, float, float> measure)
    {
        var mark = s.Mark ? MarkText : null;
        if (lines.Count == 0 && mark is null) return null;
        // the size is a fraction of the picture's width, then made smaller until the card fits the picture too (a very wide picture, a one-line card)
        var band = IsBand(s);
        var u = width * (float)s.Size;
        var layout = Measure(width, s, lines, mark, u, measure);
        for (var i = 0; i < 8; i++)
        {
            float tooTall = layout.H > height * 0.9f ? height * 0.9f / layout.H : 1, room = band ? width : width - 2 * layout.Margin, tooWide = layout.Need > room ? room / layout.Need : 1;
            if (tooTall == 1 && tooWide == 1) break;
            u *= Math.Max(0.5f, Math.Min(tooTall, tooWide) * 0.98f);
            layout = Measure(width, s, lines, mark, u, measure);
        }
        var (pad, margin) = (layout.Pad, layout.Margin);
        float x, y, radius = 0;
        if (band) (x, y) = (0, (float)s.Y * Math.Max(0, height - layout.H));
        else
        {
            // X and Y are 0 to 1 across the room the card has inside the picture's margins
            x = margin + (float)s.X * Math.Max(0, width - 2 * margin - layout.W);
            y = margin + (float)s.Y * Math.Max(0, height - 2 * margin - layout.H);
            radius = (float)s.Radius * u;
        }
        var texts = new List<PlanText>();
        void Add(Item it, float left, float baseline)
        {
            if (it.Label != "") texts.Add(new(it.Label, left, baseline, u, false, 0.8f, null));
            texts.Add(new(it.Value, left + it.Lw, baseline, it.Mark ? u * 0.8f : it.Species ? u * 1.25f : u, it.Accent, 1, it.Vw));
        }
        var top = y + pad;
        if (layout.Rows is { } rows)
            foreach (var row in rows)
            {
                var rowHeight = row.Max(i => i.H);
                var px = x + pad;
                foreach (var it in row)
                {
                    Add(it, px, top + rowHeight * 0.75f);
                    px += it.W + layout.GapH;
                }
                top += rowHeight + layout.GapV;
            }
        else
            foreach (var it in layout.Items)
            {
                Add(it, x + pad, top + it.H * 0.75f);
                top += it.H + layout.GapV;
            }
        return new(u, x, y, band ? width : layout.W, layout.H, radius, texts, s.Shadow ? (u * 0.05f, u * 0.08f, u * 0.3f) : null);
    }

    static void Paint(SKCanvas canvas, int width, int height, HarvestCardSettings s, IReadOnlyList<CardLine> lines)
    {
        if (Plan(width, height, s, lines, Width) is not { } plan) return;
        var (fg, accent) = (Color(s.Colors.Fg), Color(s.Colors.Accent));
        var alpha = (byte)Math.Round(255 * Math.Clamp(s.Opacity, 0, 1));
        if (alpha > 0)
        {
            using var fill = new SKPaint { Color = Color(s.Colors.Bg).WithAlpha(alpha), IsAntialias = true };
            if (plan.Radius > 0) canvas.DrawRoundRect(plan.X, plan.Y, plan.W, plan.H, plan.Radius, plan.Radius, fill);
            else canvas.DrawRect(plan.X, plan.Y, plan.W, plan.H, fill);
        }
        foreach (var t in plan.Texts)
        {
            // the shadow first, a blur of the same text (the canvas's `shadowBlur` is twice the blur's sigma; its colour's alpha is scaled by the text's)
            if (plan.Shadow is var (dx, dy, blur)) Text(canvas, t.Text, t.X + dx, t.Y + dy, t.Size, SKColors.Black.WithAlpha((byte)Math.Round(255 * 0.75f * t.Alpha)), t.MaxWidth ?? float.MaxValue, blur / 2);
            Text(canvas, t.Text, t.X, t.Y, t.Size, (t.Accent ? accent : fg).WithAlpha((byte)Math.Round(255 * t.Alpha)), t.MaxWidth ?? float.MaxValue);
        }
    }

    // `#rrggbb` is checked where the settings are saved; a value that is none is the default's, never an exception on a public route
    static SKColor Color(string hex) => SKColor.TryParse(hex, out var c) ? c.WithAlpha(255) : SKColors.White;

    static float Width(string text, float size)
    {
        var total = 0f;
        foreach (var (run, face) in Runs(text))
        {
            using var font = Font(face, size);
            total += font.MeasureText(run);
        }
        return total;
    }

    // the text at `size`, squeezed horizontally to `maxWidth` when it is wider (the canvas does the same with `fillText`'s fourth argument)
    static void Text(SKCanvas canvas, string text, float x, float baseline, float size, SKColor color, float maxWidth, float blur = 0)
    {
        var width = Width(text, size);
        var scale = width > maxWidth ? maxWidth / width : 1f;
        using var filter = blur > 0 ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, blur) : null;
        using var paint = new SKPaint { Color = color, IsAntialias = true, MaskFilter = filter };
        foreach (var (run, face) in Runs(text))
        {
            using var font = Font(face, size);
            var advance = font.MeasureText(run) * scale;
            font.ScaleX = scale;
            canvas.DrawText(run, x, baseline, SKTextAlign.Left, font, paint);
            x += advance;
        }
    }

    static SKFont Font(SKTypeface face, float size) => new(face, size) { Subpixel = true, Edging = SKFontEdging.SubpixelAntialias };

    /// <summary>The text cut into runs, each in the first Roboto subset that has the glyphs of all its characters (a character no subset has stays in the run before it, drawn as that font's missing glyph).</summary>
    internal static IEnumerable<(string Run, SKTypeface Face)> Runs(string text)
    {
        var faces = Faces.Value;
        SKTypeface FaceOf(int codepoint) => faces.FirstOrDefault(f => f.GetGlyph(codepoint) != 0) ?? faces[0];
        var start = 0;
        SKTypeface? current = null;
        for (var i = 0; i < text.Length; i += char.IsSurrogatePair(text, i) ? 2 : 1)
        {
            var face = FaceOf(char.ConvertToUtf32(text, i));
            if (current is not null && face != current && i > start)
            {
                yield return (text[start..i], current);
                start = i;
            }
            current = face;
        }
        if (current is not null) yield return (text[start..], current);
    }
}
