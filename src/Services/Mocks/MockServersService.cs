using Microsoft.Extensions.Logging;

namespace Resurgence.Services.Mocks;

/// <param name="mock">Development states: "start:blocked" (Windows blocks every try of a start), "servers:none" (no games), "servers:nodots" (the games without a distance: an older server's list), "loadouts" (three saved loadouts; the player has none otherwise, as in the capture), "loadouts:many" (30 of them), "tents" (the player has tents), "range" (the server offers a range session; it offers none otherwise), "start:part" (a start whose optional part did not run), "start:part:second" (the second in a row) and "start:part:clock" (with the PC's clock off). The games always include the three event cases: Ranger_Test's game runs the seasonal event and differs from the player's own, Hunter15's runs it and does not differ, Hunter14's runs none and differs.</param>
public sealed class MockServersService(ILogger<MockServersService> log, ILauncherBridge bridge, string? mock = null, StartQuestion? question = null, StartRetry? retry = null) : IServersService
{
    static readonly (string Host, Distance? Distance, int Reserve, int Players, int Max, bool Password)[] Rows =
    [
        ("Hunter05", Distance.Short, 2, 1, 3, false), ("Ranger_Test", Distance.Short, 11, 1, 8, false), ("Moss_Walker", Distance.Short, 4, 1, 8, false),
        ("Hunter08", Distance.Short, 4, 1, 8, false), ("Hunter09", Distance.Short, 1, 1, 8, false), ("Pine_Walker", Distance.Short, 10, 1, 8, false),
        ("River_Test", Distance.Short, 4, 1, 8, true), ("Hunter12", Distance.Medium, 12, 2, 3, false), ("Hunter13", Distance.Medium, 10, 1, 8, true),
        ("Hunter14", Distance.Medium, 6, 2, 8, false), ("Hunter15", Distance.Medium, 5, 1, 4, false), ("Hunter16", Distance.Medium, 9, 1, 8, false),
        ("Hunter17", Distance.Medium, 1, 1, 8, false), ("Hunter18", Distance.Medium, 6, 1, 2, false), ("Hunter19", Distance.Medium, 12, 1, 8, false),
        ("Hunter20", Distance.Long, 10, 1, 8, false), ("Hunter21", null, 8, 1, 8, false),  // the server does not know where the last one is
    ];

    /// <summary>The language of each game of <see cref="Rows"/> (a code of `Languages.Host`, some of them spoken-only); the eighth has none, as a game hosted by an older launcher.</summary>
    static readonly string[] Languages = ["en", "fr", "de", "es", "pt-BR", "ru", "it", "", "en", "pt-BR", "nl", "es-419", "uk", "ja", "de", "en-GB", "es"];

    static readonly IReadOnlyList<GameServer> Servers = Rows.Select((r, i) => new GameServer(i + 1, $"{r.Host}'s game", i == 0 ? "Placeholder description of the game. The host writes a short text here for the other players." : "",
        r.Reserve, r.Players, r.Max, r.Host, r.Password, r.Distance, 1299 + i * 61, i == 0 ? 1000 : 0, 99999,
        // the hunters stand at fixed spots of the reserve map: the host near a lodge, the others further out
        Enumerable.Range(0, r.Players).Select(p => new GamePlayer(p == 0 ? r.Host : $"Hunter{40 + p}", 15300 - p * 4200, p == 0 ? 56 + i % 5 : 30 + p * 17, p == 0 ? 58 : 44 + p * 9)).ToList(),
        // a few games the player cannot join, to see the reasons
        i switch { 2 => "friends", 3 => "starting", 4 => "own", 5 => "network", 6 => "punch", 7 => "banned", _ => null }, Languages[i],
        i switch { 1 or 10 => "halloween_2026", _ => null }, i is 1 or 9, i is 4 or 8)).ToList();

    static readonly Tutorial[] Tutorials = Enumerable.Range(1, 5).Select(i => new Tutorial(i, new[] { "The Basics", "Using Towers", "Bow/Xbow + Tree Stands Usage", "Waterfowling + Retriever Dogs", "Pheasants + Pointer Dogs" }[i - 1],
        new[] { "Join the warden on your very first hunting expedition and learn the basics of the game.", "Make good use of hunting towers. Use a scent spray to bring an animal right up to the tower for a prime shot.",
            "Bows, crossbows and tree stands, find out all about them here.", "Pick up the basics of waterfowling with some geese.", "Having trouble with your pointer or just wondering whether it is the right puppy for you? Find out right here." }[i - 1],
        new[] { 2, 4, 1, 12, 2 }[i - 1])).ToArray();

    // the catalogue's names, by id
    static readonly string[] Names = ["Whitehart Island", "Logger's Point", "Settler Creeks", "Redfeather Falls", "Hirschfelden", "Hemmeldal", "Rougarou Bayou", "Val-des-Bois", "Bushrangers Run", "Whiterime Ridge", "Timbergold Trails", "Piccabeen Bay"];

    public Task<IReadOnlyList<Reserve>> ReservesAsync() =>
        Task.FromResult<IReadOnlyList<Reserve>>(Names.Select((n, i) => new Reserve(i + 1, n)).ToList());

    /// <summary>The mock's two lodges: ids of the catalogue's lodges, so that the launcher's texts for them show (<c>Term.lodge.&lt;id&gt;</c>; the description here is only what an id without a text shows). Reserve 2's have ranges, the others' have none.</summary>
    static MapMarker[] Lodges(int reserve) => reserve == 2
        ?
        [
            new(100, MarkerKind.Lodge, "Field Lodge", 60, 62, Description: "The mock's first lodge.<br/><br/><b>Common Prey</b><br/>Mule Deer, Pheasant<br/><br/><b>Ranges</b><br/>Rifle."),
            new(101, MarkerKind.Lodge, "Border Lodge", 26, 30, Description: "The mock's second lodge.<br/><br/><b>Common Prey</b><br/>Mule Deer, Coyote<br/><br/><b>Ranges</b><br/>Bow."),
        ]
        :
        [
            new(200, MarkerKind.Lodge, "Highland Lodge", 60, 62, Description: "The mock's first lodge.<br/><br/><b>Common Prey</b><br/>Whitetail, Turkey"),
            new(201, MarkerKind.Lodge, "Homestead Lodge", 26, 30, Description: "The mock's second lodge.<br/><br/><b>Common Prey</b><br/>Feral Hog, Bobcat"),
        ];

    /// <summary>Two lodges (<see cref="Lodges"/>), a tent-capable campsite, towers, feeders, one of each placed kind (stand, blinds, tripod, tower, rope, caller), a spread of four decoys and one decoy apart, and points of interest at fixed spots; with mock "tents" two tents of the player.</summary>
    public Task<IReadOnlyList<MapMarker>> MarkersAsync(int reserve) =>
        Task.FromResult<IReadOnlyList<MapMarker>>(
        [
            .. Lodges(reserve),
            new(3, MarkerKind.Tower, "Tower", 44, 20), new(4, MarkerKind.Tower, "Tower", 70, 34), new(5, MarkerKind.Tower, "Tower", 36, 55), new(6, MarkerKind.Tower, "Tower", 78, 72),
            new(7, MarkerKind.Campsite, "Campsite", 52, 44), new(8, MarkerKind.Interest, "Point of interest", 18, 66), new(9, MarkerKind.Bait, "Bait barrel", 66, 82),
            new(10, MarkerKind.Interest, "Point of interest", 84, 24),
            new(12, MarkerKind.Feeder, "Feeder", 40, 74), new(13, MarkerKind.Feeder, "Feeder", 74, 52), new(14, MarkerKind.TreeStand, "Tree stand", 30, 46), new(15, MarkerKind.GroundBlind, "Ground blind", 58, 28),
            new(17, MarkerKind.Tripod, "Tripod stand", 22, 38), new(18, MarkerKind.DeployableTower, "Deployable hunting tower", 62, 48), new(19, MarkerKind.Climbing, "Climbing rope", 34, 70),
            new(20, MarkerKind.Caller, "Electronic caller", 56, 60), new(21, MarkerKind.WaterfowlBlind, "Waterfowl blind", 46, 34),
            new(22, MarkerKind.Decoy, "Canada Goose Decoy", 60, 40, Variant: "goose"), new(23, MarkerKind.Decoy, "Canada Goose Decoy", 60.08, 40.05, Variant: "goose"), new(24, MarkerKind.Decoy, "Canada Goose Decoy", 59.93, 40.06, Variant: "goose"), new(25, MarkerKind.Decoy, "Canada Goose Decoy", 60.02, 39.92, Variant: "goose"),
            new(26, MarkerKind.Decoy, "Mallard Decoy", 68, 63, Variant: "duck"),
            .. mock == "tents" ? (MapMarker[])[new(11, MarkerKind.Tent, "Tent One", 48, 66), new(16, MarkerKind.Tent, "Tent Two", 80, 44)] : [],
        ]);

    /// <summary>The mock's map of a game: its markers without the player's own tents, a tent of the host (a start) and a stand of it (shown only); no map, with the reason's message, for a game the player cannot join, or a protected one without <see cref="Secret"/>.</summary>
    public async Task<JoinMap> JoinMarkersAsync(long server, int reserve, string? password) =>
        Servers.FirstOrDefault(s => s.Id == server) is not { } game ? new(null, "Launch.Failed")
        : game.Why is "friends" or "hunterscore" ? new(null, "Join.NotAllowed")
        : game.Why is "banned" ? new(null, "Join.Banned")
        : game.Why is "starting" or "punch" ? new(null, "Join.HostNotReady")
        : game.Refused ? new(null, "Launch.Failed")
        : game.Password && password != Secret ? new(null, "Join.WrongPassword")
        : new([.. (await MarkersAsync(reserve)).Where(m => m.Kind != MarkerKind.Tent), new(-21, MarkerKind.Tent, "Host's tent", 40, 36), new(-22, MarkerKind.TreeStand, "Host's stand", 36, 30, true)]);

    public Task<IReadOnlyList<GameServer>> ServersAsync() => Task.FromResult<IReadOnlyList<GameServer>>(mock switch { "servers:none" => [], "servers:nodots" => [.. Servers.Select(s => s with { Distance = null })], _ => Servers });
    public Task<IReadOnlyList<Tutorial>> TutorialsAsync() => Task.FromResult<IReadOnlyList<Tutorial>>(Tutorials);

    public Task<IReadOnlyList<Loadout>?> LoadoutsAsync() =>
        Task.FromResult<IReadOnlyList<Loadout>?>([.. Enumerable.Range(1, mock switch { "loadouts" => 3, "loadouts:many" => 30, _ => 0 }).Select(i => new Loadout(i, $"Loadout {i}"))]);

    public Task<Result> StartSingleAsync(int reserve, int marker, int minutes, int loadout) => Launch($"single reserve {reserve} marker {marker} at {minutes} min, loadout {loadout}");
    public Task<Result> CreateAsync(NewGame game, int reserve, int marker, int minutes, int loadout) => Launch($"multiplayer \"{game.Name}\" reserve {reserve} marker {marker} at {minutes} min, max {game.MaxPlayers}, language {game.Language}, loadout {loadout}");

    /// <summary>The password of every protected game of the mock is <see cref="Secret"/>; anything else is turned down like the server does.</summary>
    public const string Secret = "letmein";

    public Task<Result> JoinAsync(long server, int marker, string? password, int loadout) =>
        Servers.FirstOrDefault(s => s.Id == server) is { Password: true } && password != Secret
            ? Task.FromResult(Result.Fail("Join.WrongPassword"))
            : Launch($"join game {server} at marker {marker}, loadout {loadout}");

    public Task<Result> StartTutorialAsync(int id) => Launch($"tutorial {id}");
    public Task<int?> RangeAsync() => Task.FromResult<int?>(mock == "range" ? 1 : null);
    public Task<Result> StartRangeAsync() => Launch("shooting range");

    /// <summary>How long a start takes; a test shortens it.</summary>
    public TimeSpan Delay { get; set; } = TimeSpan.FromMilliseconds(300);

    async Task<Result> Launch(string what)
    {
        log.LogInformation("start {What}", what);
        await Task.Delay(Delay);
        await Task.Run(() => bridge.PrepareStart([])); // as the real start flow: the content packages before the launch
        if (retry is not null && mock == "start:blocked") return await BlockedAsync(retry);
        // as the real start: the question comes while the game still waits to go on
        if (question is not null && mock?.StartsWith("start:part") == true
            && await Task.Run(() => question.Ask(mock.EndsWith(":second"))) == StartQuestion.Answer.StartAgain) return await Launch(what);
        return await Task.Run(() => bridge.StartGame("hunt://mock/" + Uri.EscapeDataString(what))); // off the UI thread: the real bridge may wait for Steam
    }

    /// <summary>A start Windows blocks at every try: the panel with its Cancel in each pause, then the dialog.</summary>
    async Task<Result> BlockedAsync(StartRetry retry)
    {
        for (var tried = 1; tried < StartRetry.Tries; tried++)
            if (!await retry.PauseAsync(Task.Delay(RetryPause)))
            {
                retry.End();
                return Result.Fail(Result.Declined);
            }
        retry.End();
        return Result.Fail("Launch.Failed") with { Exit = new(GameExit.WindowsBlocked, 1, "steam", true, "blocked", Refused: true, TriedAgain: true) };
    }

    /// <summary>The pause between the mock's tries; a test shortens it.</summary>
    public TimeSpan RetryPause { get; set; } = TimeSpan.FromSeconds(3);
}
