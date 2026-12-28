namespace Resurgence.Services;

public sealed record Reserve(int Id, string Name);
public enum MarkerKind { Lodge, Tent, Campsite, Tower, Interest, Bait, Feeder, TreeStand, GroundBlind, Caller, Tripod, DeployableTower, Climbing, WaterfowlBlind, Decoy, TripodRest, Target, ShootingMat, Flag, PowerLine, WindTurbine }
/// <summary>A place on a reserve map; X and Y are percent of the map pane (the reserve's map picture). A start's Id is the location number (the catalogue's, or the facts file's for a power line or a wind turbine); a placed item (tent, caller, blind, stand, tripod, tower, climbing rope, decoy, rifle rest, target, shooting mat, flag)
/// has the negated guid of the item, so no two markers of a map share an Id. <c>Only</c>: the marker is shown, never picked as a start (a host's stand or caller on a join map). <c>Description</c>: a lodge's text, with
/// <c>&lt;br/&gt;</c>, <c>&lt;b&gt;</c> and <c>&lt;/b&gt;</c> as its only markup; null for the rest, and for a server that sends none.
/// <c>Variant</c>: which of its kind's <see cref="Variants"/> it is, for its picture; null for a plain one, and for a server that sends none.
/// <c>Until</c>: when the <c>Variant</c> ends (a tower being built or taken down), null for one that does not.</summary>
public sealed record MapMarker(int Id, MarkerKind Kind, string Name, double X, double Y, bool Only = false, string? Description = null, string? Variant = null, DateTimeOffset? Until = null)
{
    /// <summary>The kinds with more than one picture and what tells them apart, <c>marker-&lt;kind&gt;-&lt;variant&gt;</c>; a spread of decoys with as many of two takes the first.</summary>
    public static readonly IReadOnlyDictionary<MarkerKind, string[]> Variants = new Dictionary<MarkerKind, string[]>
    {
        [MarkerKind.Interest] = ["archaeology"],
        [MarkerKind.Tent] = ["heated"],
        [MarkerKind.Feeder] = ["mineral"],
        [MarkerKind.TreeStand] = ["dual"],
        [MarkerKind.Tripod] = ["dual"],
        [MarkerKind.DeployableTower] = ["building", "removing"],
        [MarkerKind.Decoy] = ["duck", "goose", "turkey", "motion-1", "motion-2"],
        [MarkerKind.Flag] = ["red", "blue", "black", "orange", "yellow", "white"],
    };

    /// <summary>The picture slot of a marker of this kind and variant.</summary>
    public static string Slot(MarkerKind kind, string? variant = null) => "marker-" + kind.ToString().ToLowerInvariant() + (variant is null ? "" : "-" + variant);

    /// <summary>The marker as it is at <paramref name="now"/>: after <see cref="Until"/> a tower that was being built is a plain tower, and one that was being taken down is gone (null).</summary>
    public MapMarker? At(DateTimeOffset now) => Until is not { } end || now < end ? this : Variant == "removing" ? null : this with { Variant = null, Until = null };
}
/// <summary>The answer of <see cref="IServersService.JoinMarkersAsync"/>: the markers, or none with the message key of the reason (<c>Join.WrongPassword</c> for a password the game has and none or a wrong one was given, <c>Join.Full</c>, <c>Join.NotAllowed</c>, <c>Join.HostNotReady</c>, <c>Join.HostNetwork</c>, <c>Join.Banned</c>; <c>Launch.SignedOut</c> for an ended sign-in; <c>Signin.LinkFailed</c> for no answer; <c>Launch.Failed</c> for a broken reply, a game that is gone or any other).</summary>
public sealed record JoinMap(IReadOnlyList<MapMarker>? Markers, string? Error = null);
/// <summary>A hunter in a game; X and Y are percent of the reserve map from the left and the top, where the join map and the server list's preview draw the hunter (not drawn without them).</summary>
public sealed record GamePlayer(string Handle, int HunterScore, double? X = 50, double? Y = 50, string Avatar = Avatars.Default);
/// <summary>A saved equipment set of the player. The choice "last used equipment" (id 0) is not listed. An <c>Empty</c> one holds no item and is not offered for a start (a start with it puts all equipment into the lodge).</summary>
public sealed record Loadout(int Id, string Name, bool Empty = false);
public enum Distance { Short, Medium, Long }
/// <param name="Why">The server's reason this player cannot join: <c>own</c>, <c>friends</c>, <c>hunterscore</c>, <c>starting</c>, <c>password</c>, <c>full</c>; null when nothing stops the player.</param>
/// <param name="Distance">How far the host is from the player; null when the server does not say (a community server without an IP database, and an older one, do not: no dots, no legend).</param>
/// <param name="Language">The language its host chose for the game, a code of the launcher's interface languages (<c>fr</c>, <c>pt-BR</c>); empty for none (a game hosted without one).</param>
/// <param name="Event">The id of the seasonal event the game runs (the host's setting decides it for every player in the game); null for none, and from a server that does not say.</param>
/// <param name="EventDiffers">The game's event state differs from what the player's own hunt on that reserve gets now; false from a server that does not say.</param>
/// <param name="JoinsFail">Players' joins of the host's games failed lately and none worked (a note, never a refusal: the game can still be joined); false from a server that does not say.</param>
public sealed record GameServer(long Id, string Name, string Description, int Reserve, int Players, int Max, string Host, bool Password, Distance? Distance,
    int Seconds, int MinScore, int MaxScore, IReadOnlyList<GamePlayer> Roster, string? Why = null, string Language = "", string? Event = null, bool EventDiffers = false, bool JoinsFail = false)
{
    /// <summary>The host limited the hunter score: the game shows its limits (0 and 99999 mean none).</summary>
    public bool Limited => MinScore > 0 || MaxScore < 99999;
    /// <summary>The player may join right away: no reason against it and no password to enter. Its preview shows the map.</summary>
    public bool Joinable => Why is null && !Password;
    /// <summary>The player cannot join and a password would not help: the Join button is off and the filter "games I'm allowed to join" hides the game (not the player's own).</summary>
    public bool Refused => Why is not (null or "password");
}
/// <param name="Language">The language the host chose for the game, a code of the launcher's interface languages; empty for none.</param>
public sealed record NewGame(string Name, string Description, bool FriendsOnly, string? Password, int MaxPlayers, int? MinScore, int? MaxScore, string Language = "");
public sealed record Tutorial(int Id, string Title, string Description, int Reserve);

/// <summary>The hunt screens: lobby, create game, server list, join map, tutorials. Starting a game hands the launch address to <see cref="ILauncherBridge"/>.</summary>
/// <remarks>The start methods take the id of a <see cref="Loadout"/>; 0 starts with the last used equipment.</remarks>
public interface IServersService
{
    Task<IReadOnlyList<Reserve>> ReservesAsync();
    Task<IReadOnlyList<MapMarker>> MarkersAsync(int reserve);
    /// <summary>The lodges and tents (the starts a hunt can pick) of every reserve by its id, each at its percent of its own reserve's map picture: what the launch map's world view draws. The player's own tents are in it. The default asks <see cref="MarkersAsync"/> for each reserve.</summary>
    async Task<IReadOnlyDictionary<int, IReadOnlyList<MapMarker>>> WorldStartsAsync()
    {
        Dictionary<int, IReadOnlyList<MapMarker>> all = [];
        foreach (var r in await ReservesAsync()) all[r.Id] = [.. (await MarkersAsync(r.Id)).Where(m => m.Kind is MarkerKind.Lodge or MarkerKind.Tent)];
        return all;
    }
    /// <summary>The join map of a game: the starts of its reserve and the host's placed items there (its tents can be picked as a start, the rest is shown only, <see cref="MapMarker.Only"/>). No markers when the server does not
    /// show the map, with the message key of why (<see cref="JoinMap"/>).</summary>
    Task<JoinMap> JoinMarkersAsync(long server, int reserve, string? password);
    Task<IReadOnlyList<GameServer>> ServersAsync();
    Task<IReadOnlyList<Tutorial>> TutorialsAsync();
    /// <summary>The player's saved loadouts, none when signed out; null when the server gave no answer.</summary>
    Task<IReadOnlyList<Loadout>?> LoadoutsAsync();
    Task<Result> StartSingleAsync(int reserve, int marker, int minutes, int loadout);
    Task<Result> CreateAsync(NewGame game, int reserve, int marker, int minutes, int loadout);
    /// <summary>Joins at a start of the game's reserve, or at a tent of the host (a join map's tent marker). A refusal (wrong password, full, not allowed, host not ready) fails with its message key.</summary>
    Task<Result> JoinAsync(long server, int marker, string? password, int loadout);
    Task<Result> StartTutorialAsync(int id);
    /// <summary>The reserve of the shooting range while the server offers a range session (docs/server.md#range-session); null otherwise.</summary>
    Task<int?> RangeAsync() => Task.FromResult<int?>(null);
    /// <summary>Starts the range session: the store's weapons, sights and ammunition lent at a shooting range, nothing kept. Fails with <c>Launch.HuntRunning</c> while a hunt or a hosted game of the player runs and with <c>Launch.NoRange</c> when the server does not offer it.</summary>
    Task<Result> StartRangeAsync() => Task.FromResult(Result.Fail("Launch.NoRange"));
}
