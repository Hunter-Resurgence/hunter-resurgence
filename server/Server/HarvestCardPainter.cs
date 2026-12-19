// The harvest card of a trophy shot, drawn by the server for the share link (#1962): a JPEG in, the same picture with a text box on it out, as a JPEG. SkiaSharp with its native Linux assets, Roboto loaded from the embedded TTFs
// (the build without system libraries has no font manager). Pure: no store, no clock, so a test draws without a server.
using SkiaSharp;

namespace Resurgence.Server;

static class HarvestCardPainter
{
    /// <summary>A picture larger than this is never decoded.</summary>
    const long MaxPixels = 50_000_000;
    const int MaxSide = 12_000;

    /// <summary>The card's picture is at most this long: a share preview is shown small, and a 50-megapixel decode into a bitmap is not held for it.</summary>
    public const int MaxOutput = 2048;

    /// <summary>The mark of a card that shows it (the client-side card's text, #1961).</summary>
    const string MarkText = "Hunter Resurgence";

    // the upright Roboto subsets in the order a character is looked for: the first one that has its glyph draws it
    static readonly Lazy<SKTypeface[]> Faces = new(() => [.. new[] { "latin", "latin-ext", "cyrillic", "cyrillic-ext" }.Select(subset =>
    {
        using var stream = typeof(HarvestCardPainter).Assembly.GetManifestResourceStream($"fonts/roboto-{subset}.ttf") ?? throw new InvalidOperationException($"the embedded font roboto-{subset}.ttf is missing");
        return SKTypeface.FromStream(stream) ?? throw new InvalidOperationException($"roboto-{subset}.ttf is no font SkiaSharp reads");
    })]);

    // a draw holds the decoded picture in memory: two at a time, whatever the number of readers
    static readonly SemaphoreSlim Draws = new(2);
    static readonly TimeSpan WaitForADraw = TimeSpan.FromSeconds(10);

    /// <summary>The picture with the card on it, a JPEG; null for bytes that are no JPEG this reads (not a JPEG, a side over 12,000 px, over 50 megapixels), and with `retry` for a draw that had to wait over 10 seconds for its turn or could not allocate (not the picture's fault: nothing is stored). `lines` are the card's texts in order (the first is the species); the settings' mark adds the server's name.</summary>
    public static byte[]? Draw(byte[] jpeg, HarvestCardSettings settings, IReadOnlyList<string> lines, out bool retry)
    {
        retry = false;
        if (jpeg.Length < 3 || jpeg[0] != 0xFF || jpeg[1] != 0xD8 || jpeg[2] != 0xFF) return null;  // nothing else is decoded
        if (!Draws.Wait(WaitForADraw))
        {
            retry = true;
            return null;
        }
        try
        {
            using var codec = SKCodec.Create(new SKMemoryStream(jpeg));
            if (codec is not { EncodedFormat: SKEncodedImageFormat.Jpeg }) return null;
            var (width, height) = (codec.Info.Width, codec.Info.Height);
            if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || (long)width * height > MaxPixels) return null;
            var longest = Math.Max(width, height);
            var scaled = longest <= MaxOutput ? codec.Info.Size : codec.GetScaledDimensions(Math.Min(1f, (float)Math.Ceiling(MaxOutput * 8.0 / longest) / 8));  // a JPEG decodes at the smallest eighth that still covers the box
            using var decoded = new SKBitmap(new SKImageInfo(scaled.Width, scaled.Height, SKImageInfo.PlatformColorType, SKAlphaType.Opaque));
            if (codec.GetPixels(decoded.Info, decoded.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;
            var side = Math.Max(decoded.Width, decoded.Height);
            using var fitted = side > MaxOutput  // the decoder leaves it when one side already fits
                ? decoded.Resize(new SKImageInfo((int)Math.Max(1, Math.Round((double)decoded.Width * MaxOutput / side)), (int)Math.Max(1, Math.Round((double)decoded.Height * MaxOutput / side)), decoded.ColorType, SKAlphaType.Opaque), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
                : null;
            if (side > MaxOutput && fitted is null) return null;
            var bitmap = fitted ?? decoded;
            using (var canvas = new SKCanvas(bitmap))
                Paint(canvas, bitmap.Width, bitmap.Height, settings, lines);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);  // a new encode carries none of the original's metadata
            return data?.ToArray();
        }
        catch (Exception e) when (e.GetType() == typeof(Exception))  // SkiaSharp throws a plain Exception when it cannot allocate: try again later; a missing native library or font is another type and reaches the error handler
        {
            retry = true;
            return null;
        }
        finally
        {
            Draws.Release();
        }
    }

    static readonly Dictionary<string, float> Sizes = new() { ["small"] = 0.022f, ["medium"] = 0.03f, ["large"] = 0.042f };  // of the shorter side of the picture

    static void Paint(SKCanvas canvas, int width, int height, HarvestCardSettings s, IReadOnlyList<string> lines)
    {
        var mark = s.Mark ? MarkText : "";
        if (lines.Count == 0 && mark == "") return;
        var size = Math.Min(width, height) * Sizes.GetValueOrDefault(s.Size, Sizes["medium"]);
        var (pad, gap, rowHeight) = (size * 0.6f, size * 0.8f, size * 1.35f);
        var band = s.Place is "top-band" or "bottom-band";
        var items = lines.Select((l, n) => (Text: l, Width: Width(l, size, bold: n == 0))).ToList();
        var accent = Color(s.Colors.Accent);
        var markWidth = mark != "" ? Width(mark, size * 0.8f, bold: false) : 0;

        // rows: a corner card has one field a row; a band flows its fields along the row and wraps
        var rows = new List<List<(string Text, float Width)>>();
        if (band)
        {
            var room = width - 2 * pad - markWidth - gap;
            foreach (var item in items)
            {
                if (rows.Count == 0 || rows[^1].Sum(i => i.Width + gap) + item.Width > room) rows.Add([]);
                rows[^1].Add(item);
            }
        }
        else
            rows.AddRange(items.Select(i => new List<(string, float)> { i }));
        var markOnOwnRow = markWidth > 0 && !band;
        var rowCount = rows.Count + (markOnOwnRow ? 1 : 0);
        if (rowCount == 0) rowCount = 1;  // the mark alone, on a band
        var innerWidth = band ? width - 2 * pad : Math.Max(items.Select(i => i.Width).DefaultIfEmpty(0).Max(), markOnOwnRow ? markWidth : 0);
        var boxWidth = band ? width : innerWidth + 2 * pad;
        var boxHeight = rowCount * rowHeight + 2 * pad - (rowHeight - size);
        var margin = band ? 0 : size * 0.6f;
        var left = s.Place.EndsWith("right", StringComparison.Ordinal) ? width - margin - boxWidth : margin;
        var top = s.Place.StartsWith("top", StringComparison.Ordinal) ? margin : height - margin - boxHeight;

        using (var fill = new SKPaint { Color = Color(s.Colors.Bg).WithAlpha((byte)Math.Round(255 * Math.Clamp(s.Opacity, 0, 1))), IsAntialias = true })
            canvas.DrawRoundRect(left, top, boxWidth, boxHeight, band ? 0 : size * 0.4f, band ? 0 : size * 0.4f, fill);
        var y = top + pad + size * 0.95f;  // the baseline of the first row
        var first = true;
        foreach (var row in rows)
        {
            var x = left + pad;
            foreach (var (text, w) in row)
            {
                // the species, the first field, is the accent colour and heavier
                Text(canvas, text, x, y, size, first ? accent : Color(s.Colors.Fg), bold: first);
                first = false;
                x += w + gap;
            }
            y += rowHeight;
        }
        if (markWidth > 0)
        {
            var markY = markOnOwnRow || rows.Count == 0 ? y : y - rowHeight;
            Text(canvas, mark, band ? left + boxWidth - pad - markWidth : left + pad, markY, size * 0.8f, accent, bold: false);
        }
    }

    // `#rrggbb` is checked where the settings are saved; a value that is none is the default's, never an exception on a public route
    static SKColor Color(string hex) => SKColor.TryParse(hex, out var c) ? c.WithAlpha(255) : SKColors.White;

    static float Width(string text, float size, bool bold)
    {
        var total = 0f;
        foreach (var (run, face) in Runs(text))
        {
            using var font = Font(face, size, bold);
            total += font.MeasureText(run);
        }
        return total;
    }

    static void Text(SKCanvas canvas, string text, float x, float baseline, float size, SKColor color, bool bold)
    {
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        foreach (var (run, face) in Runs(text))
        {
            using var font = Font(face, size, bold);
            canvas.DrawText(run, x, baseline, SKTextAlign.Left, font, paint);
            x += font.MeasureText(run);
        }
    }

    static SKFont Font(SKTypeface face, float size, bool bold) => new(face, size) { Embolden = bold, Subpixel = true, Edging = SKFontEdging.SubpixelAntialias };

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
