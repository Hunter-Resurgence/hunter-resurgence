namespace Resurgence.Services.Mocks;

/// <summary>Hunter01 is the signed-in player (empty bars, gallery and trophies); any other handle is a top player with full bars. Mock "profile:photos" gives the signed-in player a gallery.
/// The kills of the own hunts 1 to 4 back show the taxidermy states (the older ones are too late); it is paid from <paramref name="wallet"/> (the circuit's, so the status bar follows).
/// Mock "taxidermy:late", "taxidermy:already" and "taxidermy:fail" make every purchase refused that way.</summary>
public sealed class MockProfileService(string? mock = null, IFriendsService? friends = null, MockWalletState? wallet = null) : IProfileService
{
    const string Own = "Hunter01";

    // friend and request state come from the shared friends mock, so the dropdown, this page and the friends tab agree
    public async Task<Profile?> ProfileAsync(string handle) =>
        handle == Own ? new(handle, 50, 200000, "Hunter", true, true, false)
        : friends is null ? new(handle, 115000, 1, "Hunter", false, false, handle.Length % 2 == 0, Ribbon: "elk")
        : new(handle, 115000, 1, "Hunter", false, false, (await friends.FriendsAsync()).Any(f => f.Handle == handle), (await friends.PendingAsync()).Contains(handle), Ribbon: "elk");

    static readonly string[] WeaponTypes = ["Lever Action Rifles", "Bolt Action Rifles", "Semi-Automatic Rifles", "Air Rifles", "Handguns", "Shotguns", "Bows", "Crossbows", "Muzzleloaders", "Revolvers"];
    static readonly string[] Collectables = ["Common Mushrooms", "Rare Mushrooms", "Treasures", "Feathers", "Fossils", "Pumpkins"];

    public Task<IReadOnlyList<RankBar>> RanksAsync(string handle, string kind)
    {
        var own = handle == Own;
        RankBar Bar(string name, int level, int total) => own ? new(name, kind == "collectables" && name == "Common Mushrooms" ? 1 : 0, 0, total) : new(name, level, total, total);
        IReadOnlyList<RankBar> bars = kind switch
        {
            "animals" => Names.Species.Select((s, i) => Bar(s.Name, 3 + i % 6, 100)).ToList(),
            "weapons" => Enumerable.Range(0, 40).Select(i => Bar($"{WeaponTypes[i % WeaponTypes.Length]} {(char)('A' + i / WeaponTypes.Length)}", 2 + i % 5, 100)).ToList(),
            "collectables" => Collectables.Select((c, i) => Bar(c, 1 + i % 3, 100)).ToList(),
            _ => [Bar("Hunter Score", 0, 115000), Bar("Animals", 0, 54), Bar("Weapons", 0, 40), Bar("Collectables", 0, 6)],
        };
        return Task.FromResult(bars);
    }

    public Task<AchievementSummary> AchievementSummaryAsync(string handle) => Task.FromResult(new AchievementSummary(
        [new("Animals", 0, 4, 54), new("Weapons", 0, 1, 100), new("Exploration", 0, 4, 16)], 29,
        [new("1 Moose", "1 Moose harvested in the reserve.", new(2026, 10, 20)), new("1 Water Buffalo", "1 Water Buffalo harvested in the reserve.", new(2026, 10, 20)),
         new("1 Rifle A (Standard)", "1 Rifle A (Standard) harvests in the reserve.", new(2026, 10, 20)), new("1 Sitka Deer", "1 Sitka Deer harvested in the reserve.", new(2026, 10, 19)),
         new("1 Wild Boar", "1 Wild Boar harvested in the reserve.", new(2026, 10, 19)), new("1 Red Fox", "1 Red Fox harvested in the reserve.", new(2026, 10, 18))]));

    // the texts are the catalogue's format strings, "%d" for a step's threshold
    static Milestone M(string title, int value, string stepTitle, string stepText, params int[] steps) => new(title, steps.Count(s => value >= s), steps, value, null, stepTitle, stepText);

    public Task<IReadOnlyList<Milestone>> MilestonesAsync(string handle, string kind)
    {
        int[] six = [1, 25, 100, 250, 500, 1000];
        IReadOnlyList<Milestone> rows = kind switch
        {
            "animals" => [M("Total", 0, "%d animals", "%d animals harvested in the reserve.", 50, 250, 500, 1000, 2000, 4000, 8000, 16000, 32000), .. Names.Species.Select(s => M(s.Name, 0, $"%d {s.Name}", $"%d {s.Name} harvested in the reserve.", six))],
            "weapons" => [M("Total", 0, "%d harvests", "%d harvests in the reserve.", 50, 250, 500, 1000, 2000, 4000, 8000, 16000, 32000), .. Enumerable.Range(0, 40).Select(i => WeaponTypes[i % WeaponTypes.Length] + " " + (char)('A' + i / WeaponTypes.Length)).Select(w => M(w, 0, $"%d {w}", $"%d {w} harvests in the reserve.", six))],
            "exploration" => [M("Distance", 80, "%d km", "%d km travelled in total.", 10, 42, 233, 522, 1185, 1987, 5851, 40076), M("Duration", 30, "%d hours", "%d total hours spent hunting.", 1, 24, 48, 72, 168, 336, 720, 8760)],
            _ => [M("Easy missions", 0, "%d easy missions", "%d easy missions completed.", 1, 25, 50, 100, 250), M("Medium missions", 0, "%d medium missions", "%d medium missions completed.", 1, 10, 25, 50, 100), M("Hard missions", 0, "%d hard missions", "%d hard missions completed.", 1, 5, 10, 25, 50)],
        };
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyList<Challenge>> ChallengesAsync(string handle) => Task.FromResult<IReadOnlyList<Challenge>>(
    [
        new("Quick Draw", "Kill three animals within 5 minutes"), new("Truffle Hunter", "Find five mushrooms in one hunt"), new("Rainy Day", "Kill three ducks with the same shot"),
        new("Far and Away", "Harvest a rabbit shot from over 250m"), new("Fast Food", "Harvest 10 elk within 5 minutes"), new("Triple Score", "Kill three land animals with the same shot"),
        new("Pincushion", "Hit the same animal five or more times with arrows"), new("Early Bird", "Harvest an animal within a minute of starting"),
    ]);

    public Task<IReadOnlyList<Skill>> SkillsAsync(string handle, string kind) => Task.FromResult<IReadOnlyList<Skill>>(kind == "weapons"
        ? Enumerable.Range(0, 30).Select(i => new Skill($"Weapon {(char)('A' + i % 26)}{i / 26 + 1} (Standard)", WeaponTypes[i / 3], [new("Shooting", 1, 0)],
            Finishes: i == 0 ? ["Winter", "Engraved", "Weapon Falcon (Camo)", "Weapon Ember (Oriental)", "Black Walnut", "Gilded", "Midnight", "Dune Camo", "Hunter Orange", "Glacier"] : i % 3 == 0 ? ["Winter", "Engraved", "Weapon Falcon (Camo)", "Weapon Ember (Oriental)", "Black Walnut"] : i % 3 == 1 ? ["Winter"] : null)).ToList()
        : Names.Species.Select(s => new Skill(s.Name, null, [new("Spotting", 1, 0), new("Tracking", 1, 0)])).ToList());

    static Page<T> Slice<T>(IReadOnlyList<T> all, int page, int size)
    {
        var pages = Math.Max(1, (all.Count + size - 1) / size);
        var n = Math.Clamp(page, 1, pages);
        return new(all.Skip((n - 1) * size).Take(size).ToList(), n, pages);
    }

    // the own gallery starts empty (as captured), with the hook "profile:photos" it has 30 pictures; deleting changes the list. The second is a trophy shot of another member's kill (#1041): his, linked to his kill; the fourth is an imported picture (#1454), with no score and no kill
    readonly List<Photo> own = mock == "profile:photos" ? [.. Photos()] : [];

    static IEnumerable<Photo> Photos() => Enumerable.Range(0, 30).Select(i => new Photo(5000000 + i, i switch { 1 => "Mule Deer (Typical)", 2 => "Mule Deer (Non-Typical)", _ => Names.Species[i * 3 % Names.Species.Length].Name }, i == 3 ? 0 : 10.5 + i * 1.25, $"https://example.test/gallery/{5000000 + i}.jpg",
        Kill: i is 1 or 4 ? 1107254527 : null, Hunter: i == 1 ? "Hunter02" : null, Imported: i == 3 ? new ImportedPhoto("Test Reserve", "2026-11-29 21:11") : null,
        CardShare: i is 0 or 2 ? $"https://example.test/gallery/card-{5000000 + i}.jpg" : null,
        Taken: i is 0 or 1 or 4 ? new DateTime(2026, 12, 1, 14, 3, 0, DateTimeKind.Utc) : null, X: i is 1 or 4 ? 1234 + i : null, Y: i is 1 or 4 ? 5678 : null));

    bool detailsShared;

    public Task<Result> SetPhotoDetailsAsync(bool shared)
    {
        detailsShared = shared;
        return Task.FromResult(Result.Success);
    }

    public Task<Page<Photo>> GalleryAsync(string handle, int page) => Task.FromResult(Slice<Photo>(handle == Own ? [.. own.Select(p => p.Hunter is null ? p with { DetailsShared = detailsShared } : p)] : [.. Photos()], page, 24));

    public Task<Result> DeleteGalleryImageAsync(long id) => Task.FromResult(own.RemoveAll(p => p.Id == id) > 0 ? Result.Success : Result.Fail("Mis.Failed"));

    // a small real zip of the pictures' names, so the browser has a file to save
    public Task<Result<Stream>> GalleryZipAsync(string handle)
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        using (var w = new StreamWriter(zip.CreateEntry("gallery.txt").Open()))
            foreach (var p in handle == Own ? own : Photos()) w.WriteLine($"{p.Id} {p.Animal} {p.Score}");
        return Task.FromResult(Result<Stream>.Success(new MemoryStream(ms.ToArray())));
    }

    public Task<Page<Trophy>> TrophiesAsync(string handle, int page) => Task.FromResult(Slice<Trophy>(
        handle == Own ? [] : Enumerable.Range(0, 26).Select(i => i % 3 == 0 ? new Trophy($"Competition Trophy {i}", new(2026, 9, 1 + i), 100 + i, $"Competition {i}") : new Trophy($"Trophy {i}", new(2026, 9, 1 + i), null, null)).ToList(), page, 24));

    public Task<IReadOnlyList<Dog>> DogsAsync(string handle) => Task.FromResult<IReadOnlyList<Dog>>(handle == Own ? []
        : [new(622, "Rex", "Hound", "Brown", 3, 64, [new("LOYALTY_STAMINA", "Loyalty Stamina", "loyalty", 2), new("TRACK_BLOOD", "Track Blood", "scent", 2), new("TRACK_SPEED", "Track Speed", "scent", 1)], 2),
           new(501, "", "Retriever", "Golden", 1, 10, [new("LOYALTY_STAMINA", "Loyalty Stamina", "loyalty", 1), new("RETRIEVE_RABBIT", "Retrieve Rabbit", "retrieving", 1)], 0),
           new(842, "Pip", "Pointer", "Orange", 1, 0, [], 0)]);

    public async Task<Page<ProfileFriend>> FriendsAsync(string handle, int page) => Slice<ProfileFriend>(handle == Own
        ? (friends is null ? ["Ranger_Test", "Moss_Walker", "Hunter02"] : (await friends.FriendsAsync()).Select(f => f.Handle)).Select(h => new ProfileFriend(h, h switch { "Ranger_Test" => 100, "Moss_Walker" => 115000, "Hunter02" => 7000, _ => h.Length * 311 })).ToList()
        : Enumerable.Range(1, 45).Select(i => new ProfileFriend($"Friend_{i:00}", i * 311 % 9000)).ToList(), page, 20);

    static SheetRow R(string label, string key, double? a, double? b) => new(label, a, b, a is { } x && b is { } y ? Math.Round(Math.Abs(x - y), 4) : null, key);

    public Task<ScoreSheet?> SheetAsync(string handle, string kind, long id)
    {
        var when = new DateTime(2026, 10, 2, 13, 42, 0);
        if (kind == "antler")
        {
            var n = (int)Math.Clamp(id - ShedBase, 0, 54);  // the shed antler of the hunt Make(Latest - n, n) lists
            var species = SpeciesOf(n);
            return Task.FromResult<ScoreSheet?>(new("shed", species, [], [], [], [], "", false, "", 0, "", "", "", "", 0, "", 0, 0, "", 0, StartOf(n).AddMinutes(25), Latest - n, 40.5, null, Define: Define(species), Double: n % 2 == 0));
        }
        var tines = new ScoreSheet("antler", "Axis Deer", [],
                [new("1. Length of Main Beam", 40.0, 40.0, 80.0, "score_length_of_main_beam", "1."), new("2.1 Length of Typical Tines T-1", 12.0, 12.0, 24.0, "tine:1", "2.1"), new("2.2 Length of Typical Tines T-2", 10.0, 10.0, 20.0, "tine:2", "2.2"),
                 new("2.3 Length of Typical Tines T-3", 1.0, 1.0, 2.0, "tine:3", "2.3"), new("3. Circumference of Burr", 6.0, 6.0, 12.0, "burr", "3."), new("4. Circumference of Main Beam", 6.0, 6.0, 12.0, "beam_circumference", "4."),
                 new("5. Inside Span of Main Beams", null, null, 45.0, "inside_span", "5.")], [], [], "", false, "", 0, "", "", "", "", 0, "Common (M)", 0, 100, "Place B (2000, 3000)", 0, when.AddYears(-1), 100000050, 97.5, null, Gender: "male", Texture: "common");
        var typical = new ScoreSheet("score", "Mule Deer (Typical)", [new("A. No. Points on Right Antler", 5, "score_deer_a"), new("No. Points on Left Antler", 5, "score_deer_no_points_on_left_antler"), new("B. Tip to Tip Spread", 20.0, "score_deer_b"),
             new("C. Greatest Spread", 24.0, "score_deer_c"), new("D. Inside Spread of Main Beams", 22.0, "score_deer_d")],
            [new("E. Total of Lengths of Abnormal Points", null, null, 0.0, "score_deer_e"), R("F. Length of Main Beam", "score_deer_f", 22.0, 24.0), R("G-1. Length of First Point, if Present", "score_deer_g1", 4.0, 4.0), R("G-2. Length of Second Point", "score_deer_g2", 18.0, 17.0), R("G-3. Length of Third Point, if Present", "score_deer_g3", 13.0, 13.0),
             R("G-4. Length of Fourth Point, if Present", "score_deer_g4", 14.0, 14.0), R("H-1. Circumference at Smallest Place Between Burr and First Point", "score_deer_h1", 4.5, 4.5),
             R("H-2. Circumference at Smallest Place Between First and Second Points", "score_deer_h2", 4.0, 4.5), R("H-3. Circumference at Smallest Place Between Main Beam and Third Point", "score_deer_h3", 4.5, 4.0),
             R("H-4. Circumference at Smallest Place Between Second and Fourth Points", "score_deer_h4", 4.0, 4.0), new("Total", 88.0, 89.0, 4.0, "score_total")],
            [(0, 0), (0, 0), (0, 0), (0, 0), (0, 0), (0, 0)],
            [new("Column 1", 22.0, "score_column:1"), new("Column 2", 88.0, "score_column:2"), new("Column 3", 89.0, "score_column:3"), new("Subtotal", 199.0, "score_subtotal"), new("Subtract Column 4", 4.0, "score_deer_subtract_column_4"), new("Total", 195.0, "score_total")],
            "Rifle A", true, "Ammo Type 1", 60.0, "Idle", "Body (Right Lung, Shoulder Blade)", "Prone", "None", 130.0, "Common (M)", 6.0, 100, "Place A (1000, 2000)", 3, when, 100000060, 195.0, 90.0, Gender: "male", Reserve: 2, Hits: [new(1, 30, 70, 43, 58), new(2, 30, 70, 44, 57), new(3, 34, 67, 45, 56)], Photo: TrophyShot,
            ShotRows: [new(1, "Rifle B", "", "Ammo Type 2", 58.25, "Walking", "Body (Heart)", "Standing", "None", "animal_state_walking", ["animal_body_part_body"], ["animal_organ_heart"], "pose_stand", "score_none"),
                       new(2, "Rifle A", "Scope A", "Ammo Type 1", 59.5, "Idle", "Body (Left Lung)", "Prone", "None", "animal_state_idle", ["animal_body_part_body"], ["animal_organ_leftlung"], "pose_prone", "score_none"),
                       new(3, "Rifle A", "Scope A", "Ammo Type 1", 60.0, "Idle", "Body (Right Lung, Shoulder Blade)", "Prone", "None", "animal_state_idle", ["animal_body_part_body"], ["animal_organ_rightlung", "animal_organ_shoulder_blade"], "pose_prone", "score_none")],
            Sponsors: [new(1, "Ammo Type 1", "nosler_logo.jpg")], IntegrityExact: 97.532, Texture: "common");
        return Task.FromResult<ScoreSheet?>(id switch
        {
            100000050 => tines,
            100000061 => Deer(typical, "Roosevelt Elk"),
            100000062 => Deer(typical, "Whitetail Deer (Non-Typical)"),
            100000063 => Moose(typical),
            100000064 => Bison(typical),
            100000065 => Skull(typical),
            100000066 => Weight(typical),
            100000067 => Tusks(typical),
            100000068 => Sheep(typical),
            100000069 => Cic(typical),
            100000070 => Reindeer(typical),
            _ => typical,
        });
    }

    static double R4(double x) => Math.Round(x, 4);

    /// <summary>The sheet of an elk or a non-typical rack (invented measurements, worked as the server works them): the abnormal and crown points, and the columns' sums.</summary>
    static ScoreSheet Deer(ScoreSheet s, string species)
    {
        var elk = species.Contains("Elk");
        (string Label, string Key, double A, double B)[] lines =
        [
            ("F. Length of Main Beam", "score_deer_f", 35.4331, 34.6457), ("G-1. Length of First Point", "score_whitetail_g1", 11.811, 11.4173), ("G-2. Length of Second Point", "score_whitetail_g2", 11.811, 12.2047),
            ("G-3. Length of Third Point", "score_whitetail_g3", 9.8425, 10.2362), ("G-4. Length of Fourth Point, if Present", "score_whitetail_g4", 7.874, 8.2677), ("G-5. Length of Fifth Point, if Present", "score_whitetail_g5", 5.9055, 0),
            ("G-6. Length of Sixth Point, if Present", "score_whitetail_g6", 0, 0), ("G-7. Length of Seventh Point, if Present", "score_whitetail_g7", 0, 0),
            ("H-1. Circumference at Smallest Place Between Burr and First Point", "score_whitetail_h1", 5.9055, 6.1024), ("H-2. Circumference at Smallest Place Between First and Second Points", "score_whitetail_h2", 5.9055, 5.9055),
            ("H-3. Circumference at Smallest Place Between Second and Third Points", "score_whitetail_h3", 5.5118, 5.5118), ("H-4. Circumference at Smallest Place Between Third and Fourth Points", "score_whitetail_h4", 5.1181, 5.315),
        ];
        if (elk) lines = [.. lines.Select(l => (l.Label, l.Key.Replace("whitetail", "elk"), l.A, l.B))];
        var rows = lines.Select(l => new SheetRow(l.Label, l.A, l.B, R4(Math.Abs(l.A - l.B)), l.Key)).ToList();
        (double R, double L)[] abnormal = elk ? [(3.937, 0), (1.9685, 0)] : [(2.3622, 2.1654), (1.9685, 1.7717), (1.5748, 0)];
        (double R, double L)[] crown = [(7.874, 8.2677), (0, 3.5433)];
        double c1 = 31.4961, c2 = R4(lines.Sum(l => l.A)), c3 = R4(lines.Sum(l => l.B)), diff = R4(rows.Sum(r => r.C!.Value)), e = R4(abnormal.Sum(a => a.R + a.L)), crowns = elk ? R4(crown.Sum(c => c.R + c.L)) : 0;
        var subtotal = R4(c1 + c2 + c3 + crowns);
        var subtract = elk ? R4(diff + e) : diff;
        List<SheetFact> sums = [new("Column 1", c1, "score_column:1"), new("Column 2", c2, "score_column:2"), new("Column 3", c3, "score_column:3")];
        if (elk) sums.Add(new("Total I", crowns, "score_total_suffix:I"));
        sums.AddRange([new("Subtotal", subtotal, "score_subtotal"), new("Subtract Column 4", subtract, "score_deer_subtract_column_4")]);
        if (elk) sums.Add(new("Total", R4(subtotal - subtract), "score_total"));
        else sums.AddRange([new("Subtotal", R4(subtotal - subtract), "score_subtotal"), new("Add line E. Total", e, "score_deer_add_abnormal"), new("Total", R4(subtotal - subtract + e), "score_total")]);
        if (elk) rows.Insert(0, new("E. Total of Lengths of Abnormal Points", null, null, e, "score_deer_e"));
        rows.Add(new("Total", c2, c3, subtract, "score_total"));
        return s with { Species = species, Rows = rows, Abnormal = abnormal, Crown = elk ? crown : null, Sums = sums, Score = sums[^1].Value };
    }

    /// <summary>The moose's sheet: counts of abnormal points, a spread, and the palm and beam rows.</summary>
    static ScoreSheet Moose(ScoreSheet s)
    {
        (string Label, string Key, double A, double B)[] lines = [("C. Number of Normal Points", "score_moose_c", 6, 5), ("D. Width of Palm", "score_moose_d", 11.811, 12.2047), ("E. Length of Palm Including Brow Palm", "score_moose_e", 33.4646, 32.6772), ("F. Circumference of Beam at Smallest Place", "score_moose_f", 7.874, 7.4803)];
        List<SheetRow> rows = [new("B. Number of Abnormal Points on Both Antlers", null, null, 3, "score_moose_b"), .. lines.Select(l => new SheetRow(l.Label, l.A, l.B, R4(Math.Abs(l.A - l.B)), l.Key))];
        double spread = 51.1811, c2 = lines.Sum(l => l.A), c3 = lines.Sum(l => l.B), column4 = R4(rows.Sum(r => r.C!.Value));
        rows.Add(new("Total", R4(c2), R4(c3), column4, "score_total"));
        var subtotal = R4(spread + c2 + c3);
        return s with
        {
            Kind = "moose",
            Species = "Moose (Typical)",
            Facts = [new("A. Greatest Spread", spread, "score_moose_a")],
            Rows = rows,
            Abnormal = [(2, 1)],
            Sums = [new("Column 1", spread, "score_column:1"), new("Column 2", R4(c2), "score_column:2"), new("Column 3", R4(c3), "score_column:3"), new("Subtotal", subtotal, "score_subtotal"),
                    new("Subtract Column 4", column4, "score_deer_subtract_column_4"), new("Total", R4(subtotal - column4), "score_total")],
            Score = R4(subtotal - column4),
        };
    }

    /// <summary>The bison's sheet: the two spreads that are not added, the horn's length and four circumferences with their places, and the columns' sums.</summary>
    static ScoreSheet Bison(ScoreSheet s)
    {
        (string Label, string Key, double A, double B)[] lines =
        [
            ("C. Length of Horn", "score_bison_length", 35.4331, 36.0236), ("D-1. Circumference at Base", "score_bison_horn_circumference_base", 20.4724, 20.2756), ("D-2. Circumference at First Quarter", "score_bison_horn_circumference_two", 17.3228, 17.5197),
            ("D-3. Circumference at Second Quarter", "score_bison_horn_circumference_three", 13.7795, 13.3858), ("D-4. Circumference at Third Quarter", "score_bison_horn_circumference_four", 7.874, 8.2677),
        ];
        var rows = lines.Select((l, i) => new SheetRow(l.Label, l.A, l.B, R4(Math.Abs(l.A - l.B)), l.Key, Location: i > 1 ? R4(36.0236 / 4 * (i - 1)) : null)).ToList();
        double c1 = R4(lines.Sum(l => l.A)), c2 = R4(lines.Sum(l => l.B)), diffs = R4(rows.Sum(r => r.C!.Value));
        return s with
        {
            Kind = "horn",
            Species = "Bison",
            Facts = [new("A. Greatest Spread (not added to score)", 47.2441, "score_bison_greatest_spread"), new("B. Tip to Tip Spread (not added to score)", 39.3701, "score_bison_tip_spread")],
            Rows = rows,
            Abnormal = [],
            Sums = [new("Column 1", c1, "score_column:1"), new("Column 2", c2, "score_column:2"), new("Subtotal", R4(c1 + c2), "score_subtotal"),
                new("Subtract Column 3", diffs, "score_subtract_column_three"), new("FINAL SCORE", R4(c1 + c2 - diffs), "score_final_score")],
            Score = R4(c1 + c2 - diffs),
        };
    }

    /// <summary>A sheet that has no abnormal points, the way a horn, skull or weight sheet is: the shots and the summary of <paramref name="s"/> with its own table.</summary>
    static ScoreSheet Plain(ScoreSheet s, string kind, string species, IReadOnlyList<SheetFact> facts, IReadOnlyList<SheetRow> rows, IReadOnlyList<SheetFact> sums, double score) =>
        s with { Kind = kind, Species = species, Facts = facts, Rows = rows, Abnormal = [], Sums = sums, Score = score };

    /// <summary>A bear's skull: length and width, one total (invented measurements).</summary>
    static ScoreSheet Skull(ScoreSheet s) =>
        Plain(s, "skull", "Brown Bear", [], [new("A. Greatest Length Without Lower Jaw", null, null, 13.4252, "score_bear_a"), new("B. Greatest Width", null, null, 8.0709, "score_bear_b")], [new("TOTALS", 21.4961, "score_totals")], 21.4961);

    /// <summary>A coyote: the weight in pounds is the whole sheet.</summary>
    static ScoreSheet Weight(ScoreSheet s) => Plain(s, "weight", "Coyote", [], [new("Weight", null, null, 31.085, "score_weight")], [], 31.085);

    /// <summary>A feral hog: weight, the two tusks' length and circumference, the length counted fifty times.</summary>
    static ScoreSheet Tusks(ScoreSheet s)
    {
        double weight = 215.2, length = R4(3.1496 + 3.0709), circ = R4(2.9921 + 2.9134), score = R4(weight + circ + length * 50);
        return Plain(s, "tusks", "Feral Hog", [],
            [new("Total weight", weight, null, null, "score_total_weight"), new("Left tusk", null, 3.1496, 2.9921, "score_feral_hog_left_tusk"), new("Right tusk", null, 3.0709, 2.9134, "score_feral_hog_right_tusk"), new("TOTALS", weight, length, circ, "score_totals")],
            [new("Column 1", weight, "score_column:1"), new("Column 2 x 50", R4(length * 50), "score_column_times:2:50"), new("Column 3", circ, "score_column:3"), new("Total", score, "score_total")], score);
    }

    /// <summary>A bighorn sheep: the horn's length has no difference, a Total row of the columns.</summary>
    static ScoreSheet Sheep(ScoreSheet s)
    {
        (string Label, string Key, double A, double B, bool Diff)[] lines =
        [
            ("C. Length of Horn", "score_horn_length", 38.5827, 37.7953, false), ("D-1. Circumference at Base", "score_bison_horn_circumference_base", 14.9606, 14.8031, true), ("D-2. Circumference at First Quarter", "score_bison_horn_circumference_two", 13.7795, 13.8189, true),
            ("D-3. Circumference at Second Quarter", "score_bison_horn_circumference_three", 10.2362, 10.2362, true), ("D-4. Circumference at Third Quarter", "score_bison_horn_circumference_four", 6.2992, 6.063, true),
        ];
        var rows = lines.Select(l => new SheetRow(l.Label, l.A, l.B, l.Diff ? R4(Math.Abs(l.A - l.B)) : null, l.Key)).ToList();
        double c1 = R4(lines.Sum(l => l.A)), c2 = R4(lines.Sum(l => l.B)), diffs = R4(rows.Sum(r => r.C ?? 0)), score = R4(c1 + c2 - diffs);
        rows.Add(new("Total", c1, c2, diffs, "score_total"));
        return Plain(s, "sheep", "Bighorn Sheep", [new("A. Greatest Spread (Is Often Tip to Tip Spread)", 28.3465, "score_sheep_greatest_spread"), new("B. Tip to Tip Spread", 24.4094, "score_deer_b")], rows,
            [new("Column 1", c1, "score_column:1"), new("Column 2", c2, "score_column:2"), new("Subtotal", R4(c1 + c2), "score_subtotal"), new("Subtract Column 3", diffs, "score_sheep_subtract_column_3"), new("Total", score, "score_total")], score);
    }

    /// <summary>An alpine ibex on the CIC sheet: lengths in centimetres, the pair's total and average, the beauty points.</summary>
    static ScoreSheet Cic(ScoreSheet s)
    {
        double left = 61.234, right = 59.876, average = 60.555, cl = 10.9, cr = 11.2, spread = 52.3, score = R4(average + cl + cr + spread + 2 + 3 + 2);
        return Plain(s, "cic", "Alpine Ibex", [],
            [new("Measurements", null, null, null, "score_measurements", "1."), new("Length of horn, left", left, R4(left + right), average, "score_horn_left_length", "1.1"), new("Length of horn, right", right, null, null, "score_horn_right_length"),
             new("Circumference of horn, left", cl, null, cl, "score_horn_circumference_left", "1.2"), new("Circumference of horn, right", cr, null, cr, "score_horn_circumference_right"), new("Greatest spread", spread, null, spread, "score_ibex_greatest_spread", "1.3"),
             new("Beauty Points", null, null, null, "score_horn_beauty", "2."), new("Colour", null, null, 2, "score_horn_colour", "2.1"), new("Age rings and ridges", null, null, 3, "score_horn_ridges", "2.2"), new("Horn curve", null, null, 2, "score_horn_curve", "2.3")],
            [new("Total", score, "score_total")], score);
    }

    /// <summary>A reindeer: the bison's table on antlers, two rows of point counts, a spread credit.</summary>
    static ScoreSheet Reindeer(ScoreSheet s)
    {
        (string Label, string Key, double A, double B)[] lines =
        [
            ("E. Length of Main Beam", "score_reindeer_e", 43.3071, 42.5197), ("F-1. Length of Brow Palm or First Point", "score_reindeer_f1", 9.0551, 8.2677), ("F-2. Length of Bez or Second Point", "score_reindeer_f2", 7.0866, 7.4803),
            ("F-3. Length of Rear Point, If Present", "score_reindeer_f3", 3.1496, 0), ("F-4. Length of Second Longest Top Point", "score_reindeer_f4", 8.2677, 8.6614), ("F-5. Length of Longest Top Point", "score_reindeer_f5", 9.8425, 9.4488),
            ("G-1. Width of Brow Palm", "score_reindeer_g1", 4.7244, 4.3307), ("G-2. Width of Top Palm", "score_reindeer_g2", 7.4803, 7.0866),
            ("H-1. Circumference at Smallest Place Between Brow and Bez Point", "score_reindeer_h1", 4.3307, 4.4094), ("H-2. Circumference at Smallest Place Between Bez and Rear Points", "score_reindeer_h2", 3.937, 3.937),
            ("H-3. Circumference at Smallest Place Between Rear Point and First Top Point", "score_reindeer_h3", 4.1339, 4.0551), ("H-4. Circumference at Smallest Place Between Two Longest Top Palm Points", "score_reindeer_h4", 4.9213, 4.7244),
        ];
        List<SheetRow> rows = [new("D. Number of Points on Each Antler Excluding Brows", 14, 13, null, "score_reindeer_d"), new("Number of Points on Each Brow", 2, 2, null, "score_reindeer_brow"),
            .. lines.Select(l => new SheetRow(l.Label, l.A, l.B, R4(Math.Abs(l.A - l.B)), l.Key))];
        double credit = 31.4961, c1 = R4(rows.Sum(r => r.A!.Value)), c2 = R4(rows.Sum(r => r.B!.Value)), diffs = R4(rows.Sum(r => r.C ?? 0)), score = R4(c1 + c2 + credit - diffs);
        return Plain(s, "reindeer", "Reindeer", [new("A. Tip to Tip Spread (not added to score)", 33.4646, "score_reindeer_a"), new("B. Greatest Spread (not added to score)", 38.5827, "score_reindeer_b"), new("C. Inside Spread of Main Beams", credit, "score_reindeer_c")], rows,
            [new("Spread Credit", credit, "score_deer_spread_credit"), new("Column 1", c1, "score_column:1"), new("Column 2", c2, "score_column:2"), new("Subtotal", R4(c1 + c2 + credit), "score_subtotal"),
             new("Subtract Column 3", diffs, "score_subtract_column_three"), new("FINAL SCORE", score, "score_final_score")], score);
    }

    /// <summary>The trophy shot of the mock sheet: a drawn stand-in (a data link, so it needs no file).</summary>
    const string TrophyShot = "data:image/svg+xml;utf8,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 160 90'%3E%3Crect width='160' height='90' fill='%23566b3d'/%3E%3Crect y='62' width='160' height='28' fill='%233d4b2a'/%3E%3Ccircle cx='108' cy='34' r='14' fill='%23c9a46a'/%3E%3Crect x='96' y='44' width='26' height='24' fill='%23c9a46a'/%3E%3Ctext x='8' y='16' fill='white' font-size='10'%3ETrophy shot%3C/text%3E%3C/svg%3E";

    static readonly string[] Reserves = ["Reserve 01", "Reserve 02", "Reserve 03"], Lodges = ["Lodge A", "Lodge B", "Lodge C"];
    const long Latest = 100000100;
    /// <summary>A shed antler's id is this plus its hunt's number n (the hunt <c>Latest - n</c>).</summary>
    const long ShedBase = 200000000;

    static readonly WeaponStat[] WeaponStats =
    [
        new("Rifle A", "Ammo Type 1", 20, 80, 16, 100, 120.0), new("Rifle B", "Ammo Type 2", 10, 50, 5, 100, 150.0), new("Rifle C", "Ammo Type 3", 1, 100, 0, 0, null),
        new("Rifle D", "Ammo Type 4", 2, 50, 1, 100, 90.0), new("Shotgun A", "Ammo Type 5", 1, 100, 1, 100, 80.0),
    ];

    public Task<Totals> TotalsAsync(string handle) => Task.FromResult(new Totals(WeaponStats,
        [.. Names.Species.Take(22).Select((s, i) => new SpeciesStat(s.Name, i * 7 % 6, i * 5 % 21, i * 3 % 11)), new("Mule Deer (Typical)", 4, 3, 2), new("Mule Deer (Non-Typical)", 2, 1, 1)],
        // in the server's order, ascending by type id; three types share the knife's name
        [new("Common Mushroom", 1, 12.345, 12.345), new("Byzantine Coin", 2, 6.5, 4.25), new("Old Aboriginal Knife", 1, 883, 883), new("Old Aboriginal Knife", 1, 1780, 1780), new("Old Aboriginal Knife", 1, 2828, 2828)], 2005.0, 903 * 3600, 12.5, 5 * 3600));

    static DateTime StartOf(int n) => new DateTime(2026, 10, 22, 11, 16, 0).AddHours(-n * 9).AddMinutes(-n * 7);

    static string SpeciesOf(int n) => n switch { 1 => "Mule Deer (Typical)", 2 => "Mule Deer (Non-Typical)", _ => Names.Species[(n * 5) % Names.Species.Length].Name };

    Expedition Make(long id, int n)
    {
        // the latest expedition is empty (profile:ongoing: in progress, with what its events have made so far, no distance and no achievement); the others have shots and kills
        var start = StartOf(n);
        var open = id == Latest && mock == "profile:ongoing";
        if (id == Latest && !open) return new(id, Reserves[0], Lodges[0], start, start.AddMinutes(2), [], [], [], [], 0, 90, [], []);
        var species = SpeciesOf(n);
        return new(id, Reserves[n % 3], n % 5 == 3 || n % 7 == 5 ? "" : Lodges[n % 3], start, open ? null : start.AddMinutes(38 + n), [WeaponStats[n % 5]], [new(species, 2, 1, 1)], [new Pickup("Common Mushroom", 12.5, start.AddMinutes(10))],
            open ? [] : [new Achievement("Hunter", "Harvest 1 " + species, DateOnly.FromDateTime(start), "0/7_90", 1), new Achievement("Long shot", "Hit an animal at 100 m", DateOnly.FromDateTime(start), "1/2_90", 100)], open ? 0 : 3.2 + n, (38 + n) * 60 + n * 17 % 60, [new ShedAntler(species, n % 2 == 0, 40.5, Define(species), start.AddMinutes(25), ShedBase + n)],
            [new(100000200 + n, species, WeaponStats[n % 5].Weapon, WeaponStats[n % 5].Ammo, 120.0 + n, 100.0 + n, 85.0 + n, start.AddMinutes(20), HarvestValue: 62.5 + n, Shots: 1 + n % 3, Define: Define(species), Gender: n % 2 == 0 ? "male" : "female", Texture: n % 4 == 1 ? "albino" : "common", ScoreType: n % 3 == 0 ? "T" : "", SpeciesId: 3 + n % 3, Organs: n % 4 == 3 ? [] : [1, 2 + n % 2],
                WeaponsUsed: [.. new[] { WeaponStats[n % 5].Weapon, WeaponStats[(n + 1) % 5].Weapon }.Take(1 + n % 2)])], LodgeUnknown: n % 7 == 5,
            CollectableTypes: open ? [] : [new("Common Mushroom", 2, 25.4, 14.2, "mushroom"), new("Byzantine Coin", 1, 1, 1, "artifact"), new("Easter Egg Gold", 1, 3, 3, "easter_egg"),
                new("Old Aboriginal Knife", 1, 883, 883, "artifact"), new("Old Aboriginal Knife", 1, 1780, 1780, "artifact"), new("Old Aboriginal Knife", 1, 2828, 2828, "artifact"), new("Skull Rare", 1, 20, 20, "skull")]);
    }

    // the picture name of a species as the server sends it: "Mule Deer (Typical)" is mule_deer
    static string Define(string species) => species.Split(" (")[0].ToLowerInvariant().Replace(' ', '_');

    const int TaxidermyEms = 10, TaxidermyGms = 2000;
    const long FirstKill = 100000200;
    readonly Dictionary<long, string> taxidermized = [];

    // the own hunts 1 to 4 back: allowed with 71 h left and a skull, allowed with 2 h left and no skull, taxidermized, skull mounted; the older ones are past the 72 hours
    TaxidermyOffer? Offer(int n, long kill) => taxidermized.GetValueOrDefault(kill) is { } done ? new(DateTime.UtcNow, TaxidermyEms, TaxidermyGms, n % 2 == 1, done) : n switch
    {
        1 => new(DateTime.UtcNow.AddHours(71.5), TaxidermyEms, TaxidermyGms, true),
        2 => new(DateTime.UtcNow.AddHours(2.5), TaxidermyEms, TaxidermyGms),
        3 => new(DateTime.UtcNow.AddHours(40), TaxidermyEms, TaxidermyGms, true, "taxidermy"),
        4 => new(DateTime.UtcNow.AddHours(10), TaxidermyEms, TaxidermyGms, true, "skull"),
        _ => null,
    };

    public Task<Expedition?> ExpeditionAsync(string handle, long? id)
    {
        // an id outside the made-up history (the captured one is a real id) shows the nearest entry
        var n = id is null ? 0 : (int)Math.Clamp(Latest - id.Value, 0, 54);
        var e = Make(id ?? Latest, n);
        if (handle == Own) e = e with { HarvestGm = 1250, Kills = [.. e.Kills.Select(k => k with { Taxidermy = Offer((int)(k.Id - FirstKill), k.Id) })] };
        return Task.FromResult<Expedition?>(e);
    }

    public Task<Result<TaxidermyDone>> TaxidermizeAsync(long killId, string product, string currency)
    {
        var n = (int)(killId - FirstKill);
        var state = wallet ??= new();
        if (mock == "taxidermy:late") return Task.FromResult(Result<TaxidermyDone>.Fail("Taxidermy.TooLate"));
        if (mock == "taxidermy:already" || taxidermized.ContainsKey(killId) || n is 3 or 4) return Task.FromResult(Result<TaxidermyDone>.Fail("Taxidermy.Already"));
        if (n >= 5) return Task.FromResult(Result<TaxidermyDone>.Fail("Taxidermy.TooLate"));
        if (mock == "taxidermy:fail" || n is not (1 or 2) || product == "skull" && n % 2 == 0) return Task.FromResult(Result<TaxidermyDone>.Fail("Taxidermy.Failed"));
        var gms = currency == "gms";
        if (!state.Spend(gms, gms ? TaxidermyGms : TaxidermyEms, "Taxidermy (immediate)")) return Task.FromResult(Result<TaxidermyDone>.Fail(gms ? "Taxidermy.NotEnoughGms" : "Taxidermy.NotEnoughEms"));
        taxidermized[killId] = product;
        return Task.FromResult(Result<TaxidermyDone>.Success(new(product, state.Ems, state.Gms)));
    }

    public Task<Page<HistoryRow>> HistoryAsync(string handle, int page)
    {
        var all = Enumerable.Range(0, 55).Select(n => Make(Latest - n, n)).Select(e => new HistoryRow(e.Id, e.Start, e.Seconds, e.Reserve, e.Lodge, e.Collectables.Count, e.Kills.Count, e.LodgeUnknown)).ToList();
        var n = Math.Clamp(page, 1, 2);
        return Task.FromResult(new Page<HistoryRow>(all.Skip((n - 1) * 40).Take(40).ToList(), n, 2));
    }

    // the own bests show only the disabled box; another hunter's bests are made up. Season 3 is queued then building then done, season 4 building then done: each read goes a step on
    readonly Dictionary<int, int> reads = [];

    public Task<PersonalBest> BestAsync(string handle, int season)
    {
        if (handle == Own) return Task.FromResult(new PersonalBest("disabled", []));
        var step = reads[season] = reads.GetValueOrDefault(season) + 1;
        if (season == 5) return Task.FromResult(new PersonalBest("empty", []));
        if (season == 3 && step == 1) return Task.FromResult(new PersonalBest("queued", []));
        if (season == 3 && step == 2 || season == 4 && step == 1) return Task.FromResult(new PersonalBest("building", []));
        return Task.FromResult(new PersonalBest("done", Names.Species.Take(12).Select((s, i) => new BestRow(s.Name, 8.5 + i * 1.3, 60 + i * 11.7, WeaponStats[i % 5].Weapon, new DateTime(2026, 10, 2, 13, 42, 0).AddDays(-i * 3), 100000200 + i)).ToList()));
    }

    public Task<Progress> ProgressAsync() => Task.FromResult(new Progress(50, 100, 12, new("Achievement One", "Placeholder description of the achievement.", new(2026, 7, 9))));
    public Task<int> ExpeditionCountAsync() => Task.FromResult(42);
}
