using System.Globalization;
using System.Text;
using Resurgence.Services;

namespace Resurgence.Ui;

/// <summary>The figure the hunting statistics' chart draws; "base" is gm$ at the reward's base, "paid" has the bonus in it.</summary>
public enum HuntingFigure { GmHour, GmHourPaid, HarvestsHour, Hours, Hunters }

/// <summary>The reserve and/or species a series is of; both null: the whole server.</summary>
public readonly record struct HuntingQuery(int? Reserve = null, int? Species = null)
{
    public bool IsWhole => Reserve is null && Species is null;

    /// <summary>A change for one species or reserve concerns the whole server, everything that is of it, and nothing else.</summary>
    public bool Concerns(HuntingMarker m) => IsWhole || (m.Species is null && m.Reserve is null) || (m.Species is { } s && s == Species) || (m.Reserve is { } r && r == Reserve);
}

/// <summary>A change the operator marked, numbered oldest first (the bonus periods and sales are bands, not changes).</summary>
public sealed record HuntingChange(int Number, HuntingMarker Marker)
{
    public DateOnly Day => DateOnly.FromDateTime(Marker.At.UtcDateTime);
    /// <summary>A change made in the course of its day (not at 00:00 UTC): that day is neither before it nor after it.</summary>
    public bool DuringDay => Marker.At.UtcDateTime.TimeOfDay != TimeSpan.Zero;
}

/// <summary>A change measured: the figure over the 7 days before its day against the 7 after it (from its day on, unless it was made <see cref="HuntingChange.DuringDay"/>), each null unless all 7 passed the floor.
/// <paramref name="Index"/> is its day's place in the series, <paramref name="Had"/> days are there before it, <paramref name="Left"/> days after it are still to come.</summary>
public sealed record HuntingMeasure(HuntingChange Change, HuntingQuery Query, int Index, double? Before, double? After, int Had, int Left)
{
    public double? Percent => HuntingFigures.Percent(After, Before);
    /// <summary>The place in the series of the first of the 7 days after.</summary>
    public int First => Index + (Change.DuringDay ? 1 : 0);
}

/// <summary>The arithmetic of the hunting statistics (docs/website.md#hunting-statistics).</summary>
public static class HuntingFigures
{
    public const int Week = 7;
    /// <summary>A figure moves up or down only from this percentage on; below it, it is steady.</summary>
    public const double Steady = 5;

    public static double? Value(HuntingDay d, HuntingFigure f) => d.Hidden ? null : f switch
    {
        HuntingFigure.GmHour => d.BasePerHour,
        HuntingFigure.GmHourPaid => d.PaidPerHour,
        HuntingFigure.HarvestsHour => d.HarvestsPerHour,
        HuntingFigure.Hours => d.Hours,
        _ => d.Hunters,
    };

    /// <summary>The second line of the chart: the median hunter's beside the average, or the base beside the paid figure.</summary>
    public static double? Second(HuntingDay d, HuntingFigure f) => d.Hidden ? null : f switch
    {
        HuntingFigure.GmHour => d.MedianBasePerHour,
        HuntingFigure.GmHourPaid => d.BasePerHour,
        _ => null,
    };

    /// <summary>Weighted over the hours (the sum of the gm$ or harvests over the sum of the hours); hours and hunters are the mean of a day.
    /// Null unless the slice is 7 days, all shown and over: a gap would compare different days.</summary>
    public static double? Average(IReadOnlyList<HuntingDay> days, HuntingFigure f)
    {
        if (days.Count != Week) return null;
        double sum = 0, hours = 0;
        foreach (var d in days)
        {
            if (d.Hidden || d.Partial) return null;
            double? part = f switch
            {
                HuntingFigure.GmHour => d.Base,
                HuntingFigure.GmHourPaid => d.Paid,
                HuntingFigure.HarvestsHour => d.Harvests,
                HuntingFigure.Hours => d.Hours,
                _ => d.Hunters,
            };
            if (part is not { } p) return null;
            sum += p;
            hours += d.Hours ?? 0;
        }
        return f is HuntingFigure.Hours or HuntingFigure.Hunters ? sum / Week : hours > 0 ? sum / hours : null;
    }

    static IReadOnlyList<HuntingDay> Slice(IReadOnlyList<HuntingDay> days, int from, int count)
    {
        from = Math.Clamp(from, 0, days.Count);
        var list = new HuntingDay[Math.Clamp(count, 0, days.Count - from)];
        for (var i = 0; i < list.Length; i++) list[i] = days[from + i];
        return list;
    }

    /// <summary>The last 7 full days and the 7 before them.</summary>
    public static (double? Now, double? Before) Weeks(IReadOnlyList<HuntingDay> days, HuntingFigure f)
    {
        var full = days.Count;
        while (full > 0 && days[full - 1].Partial) full--;
        return (full >= Week ? Average(Slice(days, full - Week, Week), f) : null,
            full >= 2 * Week ? Average(Slice(days, full - 2 * Week, Week), f) : null);
    }

    /// <summary><paramref name="days"/> are one per date, oldest first. A change before the first day or after the last has no place in them.</summary>
    public static HuntingMeasure Measure(HuntingChange change, HuntingQuery query, IReadOnlyList<HuntingDay> days, HuntingFigure f)
    {
        var i = days.Count == 0 ? 0 : change.Day.DayNumber - days[0].Day.DayNumber;
        var had = Math.Clamp(i, 0, Week);
        var first = i + (change.DuringDay ? 1 : 0);
        var after = Slice(days, first, Week);
        var over = 0;
        foreach (var d in after) if (!d.Partial) over++;
        return new(change, query, i, i >= Week && i <= days.Count ? Average(Slice(days, i - Week, Week), f) : null, first >= 0 ? Average(after, f) : null, had, Week - over);
    }

    public static double? Percent(double? now, double? before) => now is { } n && before is > 0 ? (n / before.Value - 1) * 100 : null;

    /// <summary>1 up, -1 down, 0 steady.</summary>
    public static int Direction(double percent) => percent >= Steady ? 1 : percent <= -Steady ? -1 : 0;

    /// <summary>The operator's changes, numbered oldest first.</summary>
    public static IReadOnlyList<HuntingChange> Changes(IEnumerable<HuntingMarker> markers) =>
        [.. markers.Where(m => m.Kind is not ("bonus" or "sale")).OrderBy(m => m.At).Select((m, i) => new HuntingChange(i + 1, m))];

    /// <summary>The highest multiplier (a sale without one: 1) of the bands of <paramref name="kind"/> that touch <paramref name="day"/>; 0 when none does. The end is exclusive.
    /// A bonus marker without a multiplier is a seasonal event: it pays no more and has no band.</summary>
    public static double Band(IEnumerable<HuntingMarker> markers, string kind, DateOnly day)
    {
        double best = 0;
        foreach (var m in markers)
        {
            if (m.Kind != kind || kind == "bonus" && m.Multiplier is null) continue;
            var from = DateOnly.FromDateTime(m.At.UtcDateTime);
            var to = m.End is { } e && e > m.At ? DateOnly.FromDateTime(e.UtcDateTime.AddTicks(-1)) : from;
            if (day >= from && day <= to) best = Math.Max(best, m.Multiplier ?? 1);
        }
        return best;
    }

    /// <summary>A grid step of at most 5 lines up to <paramref name="max"/>: 1, 2, 2.5 or 5 times a power of ten.</summary>
    public static double Step(double max)
    {
        var p = Math.Pow(10, Math.Floor(Math.Log10(max / 4)));
        var s = p * 10;
        foreach (var k in (ReadOnlySpan<double>)[1, 2, 2.5, 5, 10])
            if (max / (k * p) <= 5) { s = k * p; break; }
        return p < 1 && s == 2.5 * p ? 5 * p : s;
    }

    /// <summary>A coordinate of an SVG path: one decimal, a point as separator.</summary>
    public static string Xy(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>The line through the values as SVG path data, cut where a value is missing (the floor's gaps are not bridged); a lone value is a zero-length piece
    /// (with round line caps, a dot).</summary>
    public static string Path(int count, Func<int, double?> value, Func<int, double> x, Func<double, double> y)
    {
        var d = new StringBuilder();
        var run = 0;
        for (var i = 0; i <= count; i++)
        {
            if (i < count && value(i) is { } v)
            {
                d.Append(run++ == 0 ? 'M' : 'L').Append(Xy(x(i))).Append(' ').Append(Xy(y(v)));
                continue;
            }
            if (run == 1) d.Append("h0");
            run = 0;
        }
        return d.ToString();
    }
}
