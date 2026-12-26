namespace Resurgence.Services.Mocks;

/// <summary>Sample hunting statistics of 35 days (?mock=stats:...), the same numbers on every call: totals per reserve and species, and days made from them by a fixed hash with weekends,
/// bonus periods and a few marked changes. <c>stats:young</c>: opened 12 days ago; <c>stats:hidden</c>: three days under the floor of 5 hunters.</summary>
sealed class HuntingSample(string? mock)
{
    /// <summary>Gm$ per hour and per harvest at the base, harvests per hour, hours and hunters since the opening; a species' best reserve.</summary>
    sealed record Row(string Name, double Rate, double PerHarvest, double PerHour, double Hours, int Hunters, string? Best);

    static readonly Row[] Reserves =
    [
        new("Piccabeen Bay", 497, 35, 14.3, 986, 380, null), new("Bushrangers Run", 316, 31, 10.1, 1408, 513, null), new("Rougarou Bayou", 280, 19, 14.9, 523, 334, null),
        new("Whiterime Ridge", 261, 30, 8.6, 2862, 718, null), new("Settler Creeks", 253, 36, 6.9, 835, 349, null), new("Val-des-Bois", 229, 38, 6.1, 1008, 448, null),
        new("Hirschfelden", 203, 22, 9.4, 2095, 652, null), new("Whitehart Island", 184, 38, 4.8, 2309, 597, null), new("Timbergold Trails", 158, 37, 4.3, 1663, 459, null),
        new("Logger's Point", 152, 35, 4.4, 2611, 971, null), new("Redfeather Falls", 143, 34, 4.2, 2258, 595, null), new("Hemmeldal", 136, 34, 4, 5917, 684, null),
    ];

    static readonly Row[] Species =
    [
        new("Magpie Goose", 620, 36, 17.2, 700, 190, "Piccabeen Bay"), new("Mallard", 150, 18, 8.2, 425, 181, "Rougarou Bayou"), new("Snow Goose", 138, 27, 5.1, 1679, 204, "Whiterime Ridge"),
        new("Canada Goose", 119, 20, 6.1, 1543, 278, "Hirschfelden"), new("American Black Duck", 83, 19, 4.3, 410, 156, "Rougarou Bayou"), new("Rock Ptarmigan", 79, 32, 2.5, 463, 115, "Val-des-Bois"),
        new("Turkey", 76, 47, 1.6, 2039, 238, "Whitehart Island"), new("Northern Pintail", 69, 18, 3.9, 394, 147, "Rougarou Bayou"), new("Alpine Ibex", 55, 29, 1.9, 567, 140, "Val-des-Bois"),
        new("Water Buffalo", 53, 41, 1.3, 633, 130, "Piccabeen Bay"), new("Mule Deer (Typical)", 51, 41, 1.2, 3488, 475, "Timbergold Trails"), new("Black Bear", 51, 59, 0.9, 2033, 270, "Redfeather Falls"),
        new("Rocky Mountain Elk", 46, 31, 1.5, 1472, 248, "Timbergold Trails"), new("Gadwall", 42, 18, 2.3, 378, 127, "Rougarou Bayou"), new("Whitetail Deer (Typical)", 41, 35, 1.2, 6427, 646, "Redfeather Falls"),
        new("Red Deer", 39, 37, 1.1, 2133, 351, "Val-des-Bois"), new("Blacktail Deer (Typical)", 36, 44, 0.8, 3323, 355, "Whitehart Island"), new("Wild Boar", 36, 23, 1.5, 1540, 291, "Hirschfelden"),
        new("Brown Bear", 35, 60, 0.6, 6208, 488, "Val-des-Bois"), new("Red Kangaroo", 34, 39, 0.9, 850, 195, "Bushrangers Run"), new("Pheasant", 33, 19, 1.7, 3631, 550, "Hirschfelden"),
        new("Snowshoe Hare", 32, 35, 0.9, 1923, 190, "Whiterime Ridge"), new("European Rabbit", 32, 34, 0.9, 1022, 158, "Bushrangers Run"), new("Cottontail Rabbit", 31, 35, 0.9, 2243, 297, "Settler Creeks"),
        new("Feral Hog", 30, 17, 1.8, 6044, 571, "Bushrangers Run"), new("Reindeer", 30, 24, 1.2, 5686, 478, "Hemmeldal"), new("White-tailed Ptarmigan", 29, 33, 0.9, 264, 35, "Timbergold Trails"),
        new("Red Fox", 29, 56, 0.5, 7720, 521, "Bushrangers Run"), new("Feral Goat", 27, 15, 1.9, 1211, 288, "Bushrangers Run"), new("Sitka Deer", 25, 35, 0.7, 2276, 315, "Whiterime Ridge"),
        new("Sambar Deer", 24, 22, 1.1, 369, 57, "Piccabeen Bay"), new("Dall Sheep", 24, 34, 0.7, 1906, 186, "Whiterime Ridge"), new("Puma", 22, 98, 0.2, 771, 69, "Timbergold Trails"),
        new("Coyote", 22, 49, 0.5, 2955, 255, "Whitehart Island"), new("Bighorn Sheep", 22, 26, 0.8, 625, 69, "Timbergold Trails"), new("Bobcat", 21, 69, 0.3, 2827, 212, "Rougarou Bayou"),
        new("Grey Wolf", 21, 32, 0.7, 1260, 160, "Timbergold Trails"), new("Roosevelt Elk", 21, 22, 0.9, 3953, 394, "Redfeather Falls"), new("Axis Deer", 20, 28, 0.7, 818, 159, "Bushrangers Run"),
        new("Roe Deer", 20, 28, 0.7, 7752, 628, "Val-des-Bois"), new("Bison", 20, 21, 1, 2431, 356, "Whiterime Ridge"), new("Moose", 18, 21, 0.9, 10372, 811, "Whiterime Ridge"),
        new("Grizzly Bear", 18, 38, 0.5, 1350, 182, "Timbergold Trails"), new("Fallow Deer", 17, 28, 0.6, 1492, 239, "Hirschfelden"), new("Eurasian Lynx", 17, 66, 0.3, 4293, 250, "Hemmeldal"),
        new("Rusa Deer", 13, 14, 0.9, 480, 101, "Piccabeen Bay"), new("Banteng", 11, 19, 0.6, 527, 94, "Piccabeen Bay"), new("Arctic Fox", 10, 26, 0.4, 1406, 113, "Whiterime Ridge"),
        new("Polar Bear", 9, 32, 0.3, 1219, 111, "Whiterime Ridge"), new("Wood Grouse", 8, 24, 0.3, 6685, 448, "Val-des-Bois"), new("Willow Ptarmigan", 8, 33, 0.3, 4317, 247, "Hemmeldal"),
    ];

    static readonly DateOnly Opened = new(2026, 11, 21), Today = new(2026, 12, 25);

    // gm$ from harvests are multiplied; the first and the last day are in the period
    static readonly (DateOnly From, DateOnly To, double Times)[] Bonuses =
    [
        (Day(11, 21), Day(11, 23), 2), (Day(11, 24), Day(11, 26), 1.25), (Day(11, 27), Day(11, 29), 2), (Day(11, 30), Day(12, 3), 1.25), (Day(12, 4), Day(12, 6), 2),
        (Day(12, 7), Day(12, 10), 1.25), (Day(12, 11), Day(12, 13), 2), (Day(12, 14), Day(12, 17), 1.25), (Day(12, 18), Day(12, 20), 2), (Day(12, 21), Day(12, 25), 1.25),
    ];

    const int Magpie = 47, Whiterime = 4;

    static DateOnly Day(int month, int day) => new(2026, month, day);
    static DateTimeOffset Midnight(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    readonly DateOnly since = mock == "stats:young" ? Today.AddDays(-11) : Opened;
    readonly Dictionary<(int? Reserve, int? Species), HuntingDay[]> series = [];

    static int SpeciesId(string name) => Names.Species.First(s => s.Name == name).Id;

    static double Bonus(DateOnly d) => Bonuses.Where(b => d >= b.From && d <= b.To).Select(b => b.Times).DefaultIfEmpty(1).Max();

    /// <summary>A number from 0 to 1 fixed by the text (FNV-1a, mixed).</summary>
    static double Random(string key)
    {
        var h = 2166136261u;
        foreach (var c in key) h = unchecked((h ^ c) * 16777619u);
        h ^= h >> 13;
        h = unchecked(h * 1274126177u);
        return (h ^ h >> 16) / 4294967296d;
    }

    HuntingDay[] Series(int? reserve, int? species)
    {
        if (series.TryGetValue((reserve, species), out var read)) return read;
        var all = Reserves.Sum(r => r.Hours);
        var r = reserve is { } ri && ri >= 1 && ri <= Reserves.Length ? Reserves[ri - 1] : null;
        var s = species is { } si ? Species.FirstOrDefault(x => SpeciesId(x.Name) == si) : null;
        double hours, hunters, rate, perHour;
        if (s is not null)
        {
            (rate, perHour, hours, hunters) = (s.Rate, s.PerHour, s.Hours, s.Hunters);
            if (r is not null)
            {
                var share = r.Name == s.Best ? .45 : r.Hours / all;
                (hours, hunters) = (hours * share, hunters * Math.Sqrt(share));
            }
        }
        else if (r is not null) (rate, perHour, hours, hunters) = (r.Rate, r.PerHour, r.Hours, r.Hunters);
        else (rate, perHour, hours, hunters) = (Reserves.Sum(x => x.Rate * x.Hours) / all, Reserves.Sum(x => x.PerHour * x.Hours) / all, all, 2140);

        var key = reserve + "|" + species;
        var dates = Enumerable.Range(0, Today.DayNumber - Opened.DayNumber + 1).Select(i => Opened.AddDays(i)).ToArray();
        var weight = dates.Select((d, i) => (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 1.35 : d.DayOfWeek == DayOfWeek.Friday ? 1.12 : .86)
            * (1.12 - .006 * i) * (Bonus(d) == 2 ? 1.12 : 1) * (.9 + .2 * Random(key + d.DayNumber)) * (d == Today ? .45 : 1)).ToArray();
        var sum = weight.Sum();

        var days = new List<HuntingDay>();
        for (var i = 0; i < dates.Length; i++)
        {
            var d = dates[i];
            if (d < since) continue;
            var h = hours * weight[i] / sum;
            var n = (int)Math.Round(hunters * .19 * weight[i] * 35 / sum);
            if (n < 5 || mock == "stats:hidden" && d >= Day(12, 16) && d <= Day(12, 18))
            {
                days.Add(new(d, true, d == Today));
                continue;
            }
            var move = .93 + .14 * Random("r" + key + d.DayNumber);
            if (species == Magpie) move *= d >= Day(12, 13) ? .72 : 1.2;
            if (reserve == Whiterime) move *= d >= Day(12, 16) ? 1.17 : .94;
            if (species is null && d >= Day(12, 5)) move *= 1.05;
            var each = perHour * (.94 + .12 * Random("q" + key + d.DayNumber));
            var gm = rate * move;
            var bonus = Bonus(d);
            var harvests = (int)Math.Round(each * h);
            days.Add(new(d, false, d == Today, Math.Round(h, 1), n, n * 2, harvests, Math.Round(gm), Math.Round(gm * bonus), Math.Round(gm / each), Math.Round(gm * bonus / each),
                Math.Round(gm * .71), Math.Round(gm * bonus * .71), Math.Round(each, 1), Math.Round(gm * h), Math.Round(gm * bonus * h)));
        }
        return series[(reserve, species)] = [.. days];
    }

    public HuntingDaily Daily(DateOnly? from, DateOnly? to, int? reserve, int? species)
    {
        var days = Series(reserve, species).Where(d => (from is null || d.Day >= from) && (to is null || d.Day <= to)).ToArray();
        return new(days.Length > 0 ? days[0].Day : Today, days.Length > 0 ? days[^1].Day : Today, since, days, Markers());
    }

    IReadOnlyList<HuntingMarker> Markers()
    {
        HuntingMarker Change(long id, int month, int day, string kind, string title, int? species = null, int? reserve = null, int? issue = null) =>
            new(Midnight(Day(month, day)), null, kind, title, Species: species, Reserve: reserve, Issue: issue, Id: id);

        HuntingMarker[] all =
        [
            .. Bonuses.Select(b => new HuntingMarker(Midnight(b.From), Midnight(b.To.AddDays(1)), "bonus", "bonus", b.Times)),
            new(Midnight(Day(12, 5)), Midnight(Day(12, 8)), "sale", "sale"),
            Change(11, 11, 28, "store", "Every store item can be bought with gm$", issue: 1070),
            Change(12, 12, 5, "missions", "Double rewards for missions, for a limited time", issue: 1392),
            Change(13, 12, 9, "behaviour", "Mission animals appear in groups", issue: 1588),
            Change(15, 12, 13, "payout", "Magpie Goose pays less per harvest", species: Magpie),
            Change(16, 12, 16, "behaviour", "More moose at Whiterime Ridge", reserve: Whiterime),
            Change(19, 12, 24, "payout", "Birds shot on the ground pay nothing", issue: 2272),
        ];
        return [.. all.Where(m => DateOnly.FromDateTime(m.At.UtcDateTime) >= since || m.End > Midnight(since)).OrderBy(m => m.At)];
    }

    /// <summary>Base gm$ per hour of <paramref name="days"/>, weighted by their hours; null when every day is hidden.</summary>
    static double? PerHourOf(IEnumerable<HuntingDay> days)
    {
        double gm = 0, hours = 0;
        foreach (var d in days)
            if (!d.Hidden) (gm, hours) = (gm + d.Base!.Value, hours + d.Hours!.Value);
        return hours > 0 ? Math.Round(gm / hours, 1) : null;
    }

    /// <summary>The <paramref name="count"/> full days ending <paramref name="ago"/> days before the last full one; null where the server has none.</summary>
    static IEnumerable<HuntingDay?> Full(HuntingDay[] days, int count, int ago = 0)
    {
        for (var i = days.Length - 1 - count - ago; i < days.Length - 1 - ago; i++) yield return i >= 0 ? days[i] : null;
    }

    HuntingNowRow NowRow(int id, string name, int? reserve, int? species)
    {
        var days = Series(reserve, species);
        var now = PerHourOf(Full(days, 7).OfType<HuntingDay>());
        var before = Full(days, 7, 7).All(d => d is not null) ? PerHourOf(Full(days, 7, 7).OfType<HuntingDay>()) : null;
        return new(id, name, now is null, now, before, [.. Full(days, 30).Select(d => d is { Hidden: false } ? d.BasePerHour : null)]);
    }

    public HuntingNow Now()
    {
        var pairs = new List<HuntingPair>();
        for (var r = 1; r <= Reserves.Length; r++)
            foreach (var s in Species)
            {
                var week = Full(Series(r, SpeciesId(s.Name)), 7).OfType<HuntingDay>().ToList();
                // a pair only with 5 hunters in the week
                if (week.Any(d => !d.Hidden) && PerHourOf(week) is { } rate) pairs.Add(new(SpeciesId(s.Name), r, rate));
            }
        return new(Today.AddDays(-7), Today.AddDays(-1), NowRow(0, "", null, null),
            [.. Reserves.Select((r, i) => NowRow(i + 1, r.Name, i + 1, null))],
            [.. Species.Select(s => NowRow(SpeciesId(s.Name), s.Name, null, SpeciesId(s.Name)) with { Since = new(s.Rate, s.PerHarvest, s.PerHour, s.Hours, s.Hunters) })],
            pairs);
    }

    public HuntingMore More()
    {
        var hidden = new List<int>();
        var hours = new double[168];
        for (var k = 0; k < 168; k++)
        {
            int d = k / 24, h = k % 24;
            if (mock is "stats:hidden" or "stats:young" && d < 5 && h is >= 3 and <= 5) hidden.Add(k);
            else hours[k] = Math.Round((d > 4 ? 1.3 : 1) * (8 + 34 * Math.Exp(-Math.Pow(h - 20.5, 2) / 14) + (d > 4 ? 16 : 7) * Math.Exp(-Math.Pow(h - 14, 2) / 18)) * (.92 + .16 * Random("h" + k)));
        }

        var last = Enumerable.Range(0, 30).Select(i => Today.AddDays(i - 29)).ToArray();
        var top = Species.OrderByDescending(s => s.PerHour * s.Hours).Take(6).ToArray();
        var harvests = last.Select(day => Species.Select(s => s.PerHour * s.Hours * (.85 + .3 * Random("s" + s.Name + day.DayNumber)) * (SpeciesId(s.Name) == Magpie && day >= Day(12, 13) ? .6 : 1)).ToArray()).ToArray();
        var shares = top.Select(s => new SpeciesShare(SpeciesId(s.Name),
            [.. last.Select((day, i) => day < since ? (double?)null : Math.Round(100 * harvests[i][Array.IndexOf(Species, s)] / harvests[i].Sum(), 1))])).ToArray();

        var rare = new List<RareWeek>();
        foreach (var name in (string[])["Whitetail Deer (Typical)", "Red Fox", "Moose", "Red Deer", "Roe Deer", "Brown Bear", "Reindeer", "Feral Hog", "Coyote"])
            for (var monday = Day(11, 23); monday <= Today; monday = monday.AddDays(7))
                if (monday.AddDays(6) >= since)
                    rare.Add(new(monday, SpeciesId(name), 5 + (int)Math.Round(24 * Random("v" + name + monday.DayNumber)), 1 + (int)Math.Round(8 * Random("t" + name + monday.DayNumber)), monday.AddDays(6) >= Today));

        var whole = Series(null, null).ToDictionary(d => d.Day);
        var hunters = last.Select((day, i) =>
        {
            if (!whole.TryGetValue(day, out var d) || d.Hunters is not { } n) return new HunterDay(day, null, null, day == Today);
            var first = (int)Math.Round(n * (.08 + .3 * Math.Exp(-(day.DayNumber - since.DayNumber) / 6d)));
            return new HunterDay(day, first, n - first, day == Today);
        }).ToArray();
        return new(hours, hidden, shares, rare, hunters);
    }

    public HuntingStats Totals() => new(
        [.. Reserves.Select(r => new ReserveHunting(r.Name, r.Hours, r.PerHour, r.Hunters, r.Rate, r.PerHarvest))],
        [.. Species.Select(s => new SpeciesHunting(s.Name, s.Hours, s.PerHour, s.Hunters, s.Rate, s.PerHarvest, s.Best))],
        [new("weekend", Midnight(Day(11, 21)), Midnight(Day(11, 24)), 2), new("bonus", Midnight(Day(11, 24)), Midnight(Day(11, 28)), 1.25)]);
}
