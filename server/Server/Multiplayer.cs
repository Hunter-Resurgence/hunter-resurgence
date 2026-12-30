// Multiplayer: a host's session and the players who joined it. The game plays peer to peer around the host; the server only
// holds who is in which session (in memory: a session ends with its host), tells each player in the connect reply who the
// host is and how to reach it, learns the host's port and network id from heartbeat event 29, and lists the open sessions.
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed class Games
{
    /// <summary>Seconds a launched player may take to send the first heartbeat (the game starts first), and a silent host's session is kept (<see cref="Silent"/>); after the first heartbeat, State.HEARTBEAT_TIMEOUT of silence ends a joiner.</summary>
    public const int Grace = 600;

    /// <summary>Whether the account may only play solo now (the server's <see cref="State.Solo"/>): it joins no game and none can be joined while it hosts.</summary>
    // It does not stop him hosting and does not end a running game.
    public Func<long, bool> Solo { get; set; } = _ => false;

    public sealed class Member(long account, string session, double now)
    {
        public readonly long Account = account;
        public readonly string Session = session;  // the SHA-256 of the session token (<see cref="Store"/>'s own form), so the file of <see cref="Keep"/> never holds a token
        public string? Ip;  // as the server saw the player's connect, or the punch-through server's IPv4 address of it once the connect came over IPv6 (<see cref="Games.SettleNetworkId"/>)
        public bool Natted;  // that replacement happened (logged once per player; not kept by <see cref="Games.Keep"/>, so a restart forgets it)
        public int Port;  // event 29
        public string Guid = "", Color = "";  // event 29: the network id as decimal text, the colour as rrggbb
        public double X, Y, Z, Joined = now;
        public bool Positioned;  // the host's heartbeat has given X, Y and Z
        public double? Seen;  // the last heartbeat
        public long? HostTent;  // a joiner who starts at a tent of the host: its guid (in the host's items)
        public bool ContentDeclared;  // a joiner whose launcher declared at join (`species_content` 1) that its game has the content of the event the host's game got: its connect needs the report (<see cref="State.RefuseUnreportedJoin"/>); kept with the session (<see cref="Games.Keep"/>)
        public bool LodgeJoin;  // a joiner whose launcher reported, after starting his game, that all its lodge patches are applied (`POST /auth/lodge_join`, #1311), so the door page offers him other players' lodges
        public Member Copy() => (Member)MemberwiseClone();
    }

    public sealed class Game
    {
        public long Id, Host, Reserve;
        public string Name = "", Description = "", Password = "", Time = "";
        public string Language = "";  // one of <see cref="HostLanguages"/>, "" for none
        public bool Public = true, Free = true;
        public long? HsMin, HsMax;
        public int Max = 8;
        public double Start;
        public List<Member> Members = [];  // the host first
        public bool Content;  // whether the host's game got the content of a running event, decided once by the host's first connect (<see cref="Games.PinContent"/>): a joiner whose game has not got it is refused (<see cref="State.JoinGame"/>); kept with the session, so a restart does not forget it
        public bool ContentPinned;  // <see cref="Content"/> was decided: no later connect of the host changes it
        public string[] Addons = [];  // the add-ons of the host's hunt, pinned with <see cref="Content"/>: a guest's hunt records them (Addons.cs)
        public int NeededVersion;  // the content version a game needs to load them and the hunt's event animals (not its coats), 0 for none: a joiner with older content is refused
        public int HostVersion;  // the content version the host's game counted as at that connect: a guest is sent nothing newer
        public bool JoinsFail;  // the host has had <see cref="Games.JoinFailures"/> failed joins of different players and no successful one (set by <see cref="Games.Open"/> on its copy)
        public bool Ready => Members[0].Port > 0 && Members[0].Guid != "";  // the host's event 29 came
        public Game Copy() => new()
        {
            Id = Id, Host = Host, Reserve = Reserve, Name = Name, Description = Description, Password = Password, Time = Time, Language = Language, Public = Public, Free = Free,
            HsMin = HsMin, HsMax = HsMax, Max = Max, Start = Start, Content = Content, ContentPinned = ContentPinned, Addons = Addons, NeededVersion = NeededVersion, HostVersion = HostVersion, Members = [.. Members.Select(m => m.Copy())]
        };
    }

    /// <summary>The language codes of the launcher (its 19 interface languages): the mission texts' languages (<see cref="MissionTexts"/>).</summary>
    public static readonly string[] Languages =
    [
        "en", "fr", "de", "es", "pt-BR", "ru", "it", "nl", "pl", "pt-PT", "sv", "da", "nb", "fi", "cs", "hu", "ro", "sl", "tr",
    ];

    /// <summary>The language codes a host can name for its game: the launcher's (<see cref="Languages"/>) and spoken-only ones (the launcher's `Languages.Host`).</summary>
    public static readonly string[] HostLanguages =
    [
        .. Languages, "es-419", "en-GB", "uk", "zh", "ja", "ko", "el", "bg", "hr", "sk", "lt", "lv", "et", "sr", "ar",
    ];

    /// <summary>The code of <see cref="Languages"/> that `code` names, whatever its case; "" for none or an unknown one.</summary>
    public static string LanguageOf(string code) => Languages.FirstOrDefault(l => l.Equals(code, StringComparison.OrdinalIgnoreCase)) ?? "";

    /// <summary>The code of <see cref="HostLanguages"/> that `code` names, whatever its case; "" for none or an unknown one.</summary>
    public static string HostLanguageOf(string code) => HostLanguages.FirstOrDefault(l => l.Equals(code, StringComparison.OrdinalIgnoreCase)) ?? "";

    readonly object gate = new();
    readonly Dictionary<long, Game> games = [];

    /// <summary>The punch-through server's clients (the `natpt_clients_file` setting); null: an IPv6 address stays as it is.</summary>
    public NatClients? Nat { get; set; }

    /// <summary>Which of the accounts are banned or locked (<see cref="Store.HiddenAmong"/>); null: none is. <see cref="Retire"/> takes such a member out of its session and ends the session of such a host, so every count, list, join, connect and credit
    /// below sees only the players another player may see.</summary>
    public Func<IEnumerable<long>, HashSet<long>>? Hidden { get; set; }

    static bool IsIpv6(string? ip) => IPAddress.TryParse(ip, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6;

    /// <summary>Seconds a network id stays its first reporter's after the punch-through server stopped listing it (a game's id is made at its start, so a later game has another).</summary>
    public const double BindingGrace = 3600;

    /// <summary>Seconds between the sweeps of the bindings, and the live ids one account may hold (a player sending a new one with every heartbeat loses his oldest).</summary>
    const double SweepSeconds = 60;
    const int BindingsPerAccount = 8;

    readonly Dictionary<string, (long Account, double Seen)> owners = [];
    double swept;

    /// <summary>The account that first reported the network id (event 29) owns it while the punch-through server lists it and for <see cref="BindingGrace"/> after it stopped, whether or not that account is in a session now: ids are public
    /// (the games list) and a player's game stays on the punch-through server after he left the session, so another account's claim must never get the owner's address. Once a minute (not per request) every listed binding is renewed and
    /// an unlisted one older than the grace is dropped; while the list is not to be believed (a stopped, missing or stale file) nothing is dropped, and neither after a gap in the sweeps (nobody was watching), so the grace counts from when
    /// the list was last seen at work (without a list nothing is ever dropped, and a listed binding is renewed at every sweep). An account that reports an id another account owns (the same game played under another account, say) gets none: <see cref="SettleNetworkId"/> drops it, so its game is not joinable until the binding ends. True when `me` owns `me.Guid` (now, or because it was free). Inside the lock.</summary>
    bool Owns(Member me, double now)
    {
        if (now - swept >= SweepSeconds)
        {
            var watching = swept != 0 && now - swept < 2 * SweepSeconds && Nat?.IsCurrent() == true;
            swept = now;
            foreach (var (guid, (account, seen)) in owners.ToList())
                if (!watching || Nat!.Ipv4Of(guid) is not null) owners[guid] = (account, now);
                else if (now - seen >= BindingGrace) owners.Remove(guid);
        }
        if (owners.TryGetValue(me.Guid, out var owner))
        {
            if (owner.Account == me.Account) owners[me.Guid] = (owner.Account, now);
            return owner.Account == me.Account;
        }
        var mine = owners.Where(o => o.Value.Account == me.Account).ToList();
        if (mine.Count >= BindingsPerAccount) owners.Remove(mine.MinBy(o => o.Value.Seen).Key);
        owners[me.Guid] = (me.Account, now);
        return true;
    }

    /// <summary>A player's network id is his only when he owns it (<see cref="Owns"/>): the id of another account's game is dropped (the member keeps none, so a host stays `starting`, not joinable, and its joiners are never punched through to the other game). A player who owns
    /// his id, whose address is IPv6 and whose network id the punch-through server lists with an IPv4 address gets that address. Inside the lock; called whenever the address or the network id may have changed. The one line it logs, once per player,
    /// says whether he hosts and names neither the player nor an address.</summary>
    void SettleNetworkId(Game g, Member me, double now)
    {
        if (me.Guid == "") return;
        if (!Owns(me, now)) me.Guid = "";
        else if (Nat is not null && IsIpv6(me.Ip) && Nat.Ipv4Of(me.Guid) is { } ipv4)
        {
            me.Ip = ipv4;
            if (!me.Natted) Console.WriteLine($"multiplayer: a {(me == g.Members[0] ? "host" : "joiner")}'s IPv6 address was replaced by the punch-through server's IPv4 address");
            me.Natted = true;
        }
    }

    /// <summary>The punch-through server's list is current, has clients and lacks the host's network id (<see cref="NatClients.Lacks"/>): the host's game never registered there. Read again at every call (a stat of the file), never stored with the game.</summary>
    public bool Unpunched(Game g) => Nat is not null && g.Members[0].Guid != "" && Nat.Lacks(g.Members[0].Guid);
    /// <summary>Failed joins that mark a host's games (<see cref="Game.JoinsFail"/>): this many different players, within <see cref="JoinFailureSeconds"/> of now, and no join that worked since. One player trying again and again counts once
    /// (his own network may be the cause); a host whose own network is the cause fails for everyone.</summary>
    public const int JoinFailures = 3;
    public const double JoinFailureSeconds = 86400;

    /// <summary>The host and, of each player whose join of his games failed since a join last worked, when it failed. A join worked when its player's first heartbeat came (the game is in the hunt); it failed when the player was dropped, left or
    /// joined elsewhere before that, or sent event 30 (could not connect to the host). A host's session ending decides nothing. In memory (a restart forgets); a host whose failures are all over a day old is dropped. Inside the lock.</summary>
    readonly Dictionary<long, Dictionary<long, double>> failedJoins = [];

    /// <summary>One line per join result, without anyone's name, id, address or port: whether it worked, and whether the punch-through server sees the host's game from another port than the one it announced (event 29), and whether this player's join of this host's games already failed (<see cref="failedJoins"/>).</summary>
    void LogJoin(Game g, long player, double now, bool worked)
    {
        var retry = failedJoins.TryGetValue(g.Host, out var players) && players.TryGetValue(player, out var at) && now - at < JoinFailureSeconds;
        var host = g.Members[0];
        var differs = Nat?.PortDiffers(host.Guid, host.Port) switch { true => "yes", false => "no", null => "unknown" };
        Console.WriteLine($"multiplayer: join {(worked ? "worked" : "failed")}, host port differs: {differs}, retry: {(retry ? "yes" : "no")}");
    }

    /// <summary>A failed join is no news while the punch-through server's list is not to be believed or empty (<see cref="NatClients.IsPopulated"/>: it is down, just restarted or unreachable, and every join fails then, whatever the host); without the setting every failure counts.
    /// The hosts whose failures all passed the window are dropped, so the table holds only the recent ones.</summary>
    void JoinFailed(Game g, long player, double now)
    {
        LogJoin(g, player, now, false);
        if (Nat is { } nat && !nat.IsPopulated()) return;
        var host = g.Host;
        foreach (var old in failedJoins.Where(h => h.Value.Values.All(at => now - at >= JoinFailureSeconds)).Select(h => h.Key).ToList()) failedJoins.Remove(old);
        if (!failedJoins.TryGetValue(host, out var players)) failedJoins[host] = players = [];
        foreach (var old in players.Where(p => now - p.Value >= JoinFailureSeconds).Select(p => p.Key).ToList()) players.Remove(old);
        players[player] = now;
    }

    bool JoinsFail(long host, double now) => failedJoins.TryGetValue(host, out var players) && players.Count(p => now - p.Value < JoinFailureSeconds) >= JoinFailures;

    static bool Gone(Member m, double now, bool host = false) => now - (m.Seen ?? m.Joined) >= (m.Seen is null || host ? Grace : State.HEARTBEAT_TIMEOUT);

    /// <summary>The host has been silent for <see cref="State.HEARTBEAT_TIMEOUT"/>: its session is not listed and cannot be joined, but it is kept (with its port and network id, which the game sends once) until <see cref="Grace"/>
    /// of silence, so that a host whose connection dropped for a while and came back is listed again by its next heartbeat. Inside the lock.</summary>
    static bool Silent(Game g, double now) => g.Members[0].Seen is not null && Gone(g.Members[0], now);

    /// <summary>Silent players go; a host silent for <see cref="Grace"/> takes its session along. Inside the lock.</summary>
    void Prune(double now)
    {
        var changed = false;
        foreach (var g in games.Values.ToList())
            if (Gone(g.Members[0], now, host: true)) changed |= games.Remove(g.Id);
            else
            {
                foreach (var m in g.Members.Where(m => m != g.Members[0] && m.Seen is null && Gone(m, now))) JoinFailed(g, m.Account, now);
                changed |= g.Members.RemoveAll(m => m != g.Members[0] && Gone(m, now)) > 0;
            }
        if (Retire() | changed) Save();
    }

    /// <summary>A banned or locked account is in no session: its own ends with it (the games of a host hidden since are gone for everyone, a guest accepted before the lock is no longer told who hosts) and a hidden guest leaves the others'
    /// (it counts toward no capacity or list). Read from the database at every use, so a lock or ban by the command line takes hold at the next request. True when something changed (the caller saves). Inside the lock.</summary>
    bool Retire()
    {
        if (Hidden is not { } hiddenAmong || games.Count == 0) return false;
        var hidden = hiddenAmong(games.Values.SelectMany(g => g.Members.Select(m => m.Account)));
        if (hidden.Count == 0) return false;
        var changed = false;
        foreach (var g in games.Values.ToList())
            if (hidden.Contains(g.Host)) changed |= games.Remove(g.Id);
            else changed |= g.Members.RemoveAll(m => hidden.Contains(m.Account)) > 0;
        return changed;
    }

    string? file;
    string saved = "";

    /// <summary>A session as <see cref="Keep"/> stores it: the form's settings (with the password, if any) and every member (the host first) with the account, the SHA-256 of its session token (never the token), when it joined, its address,
    /// port, network id, colour, start tent, lodge flag and content (of the game, and declared by the joiner). Not the positions or the time of the last heartbeat.
    /// The file holds session passwords in clear and players' addresses: keep it out of anything public.</summary>
    static JsonObject Dump(Game g) => new()
    {
        ["id"] = g.Id, ["host"] = g.Host, ["reserve"] = g.Reserve, ["name"] = g.Name, ["description"] = g.Description, ["password"] = g.Password, ["time"] = g.Time, ["language"] = g.Language,
        ["public"] = g.Public, ["free"] = g.Free, ["hs_min"] = g.HsMin, ["hs_max"] = g.HsMax, ["max"] = g.Max, ["start"] = g.Start, ["content"] = g.Content, ["content_pinned"] = g.ContentPinned,
        ["addons"] = new JsonArray([.. g.Addons.Select(a => (JsonNode?)a)]), ["addon_version"] = g.NeededVersion, ["host_version"] = g.HostVersion,
        ["members"] = new JsonArray([.. g.Members.Select(m => (JsonNode?)new JsonObject
        {
            ["account"] = m.Account, ["session"] = m.Session, ["joined"] = m.Joined, ["ip"] = m.Ip, ["port"] = m.Port, ["guid"] = m.Guid, ["color"] = m.Color, ["host_tent"] = m.HostTent, ["lodge_join"] = m.LodgeJoin, ["declared"] = m.ContentDeclared,
        })]),
    };

    /// <summary>A session as <see cref="Dump"/> wrote it, every member heard from at `now` (so the silence rules count from the start).</summary>
    static Game Read(JsonNode j, double now)
    {
        var (content, needed, host) = ((bool?)j["content"] ?? false, (int?)j["addon_version"] ?? 0, (int?)j["host_version"]);
        if (host is null && needed == 0 && content)  // saved by a server without event content numbers: the host's game counts as an unreported one does
            needed = State.UnreportedContentVersion;
        return new()
        {
            Id = (long)j["id"]!, Host = (long)j["host"]!, Reserve = (long)j["reserve"]!, Name = (string)j["name"]!, Description = (string)j["description"]!, Password = (string)j["password"]!,
            Time = (string)j["time"]!, Language = (string)j["language"]!, Public = (bool)j["public"]!, Free = (bool)j["free"]!, HsMin = (long?)j["hs_min"], HsMax = (long?)j["hs_max"],
            Max = (int)j["max"]!, Start = (double)j["start"]!, Content = content, ContentPinned = (bool?)j["content_pinned"] ?? false,
            Addons = [.. (j["addons"] as JsonArray ?? []).Select(a => (string)a!)], NeededVersion = needed, HostVersion = host ?? needed,
            Members = [.. j["members"]!.AsArray().Select(m => new Member((long)m!["account"]!, (string)m["session"]!, (double)m["joined"]!)
            { Seen = now, Ip = (string?)m["ip"], Port = (int)m["port"]!, Guid = (string)m["guid"]!, Color = (string)m["color"]!, HostTent = (long?)m["host_tent"], LodgeJoin = (bool?)m["lodge_join"] ?? false, ContentDeclared = (bool?)m["declared"] ?? false })],
        };
    }

    /// <summary>Keep the sessions in `path` from now on (rewritten, atomically, whenever a session starts or ends, a player joins, leaves or is kicked, or a member's address, port, network id or lodge flag changes) and take back those a restart left in it. A missing or unreadable
    /// file gives no sessions (logged, never a failed start). Returns the number taken back.</summary>
    public int Keep(string path, double now)
    {
        lock (gate)
        {
            file = path;
            try
            {
                if (File.Exists(path))
                    foreach (var g in JsonNode.Parse(File.ReadAllText(path))!.AsArray().Select(j => Read(j!, now)).ToList())
                    {
                        games[g.Id] = g;
                        foreach (var m in g.Members.Where(m => m.Guid != ""))
                            owners[m.Guid] = (m.Account, now);  // nobody else claims a restored member's network id before its next heartbeat
                    }
            }
            catch (Exception ex)  // a damaged file of any shape: the sessions are lost, the server starts
            {
                Console.WriteLine($"multiplayer: the sessions kept in {Path.GetFileName(path)} could not be read, none taken back: {ex.Message}");
            }
            return games.Count;
        }
    }

    /// <summary>Write the sessions to the file of <see cref="Keep"/> when they differ from what it holds. Inside the lock.</summary>
    void Save()
    {
        if (file is null) return;
        var text = new JsonArray([.. games.Values.OrderBy(g => g.Id).Select(g => (JsonNode?)Dump(g))]).ToJsonString();  // ponytail: the whole file's text is rebuilt under the lock on every member heartbeat; fine at a few sessions, track a dirty flag if sessions reach the hundreds
        if (text == saved) return;
        saved = text;  // ponytail: a failed write is tried again only when a session changes, not at every heartbeat
        try
        {
            File.WriteAllText(file + ".tmp", text);
            File.Move(file + ".tmp", file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"multiplayer: the sessions could not be kept in {Path.GetFileName(file)}: {ex.Message}");
        }
    }

    Game? Of(long account) => games.Values.FirstOrDefault(g => g.Members.Any(m => m.Account == account));

    /// <summary>A copy of the session the account is in (its players with when they joined), or null when it is in none.</summary>
    public Game? SnapshotOf(long account)
    {
        lock (gate)
        {
            if (Retire()) Save();
            return Of(account)?.Copy();
        }
    }

    /// <summary>Whether the account hosts a session at `now`: the silent members and sessions are dropped first (<see cref="Prune"/>).</summary>
    public bool Hosts(double now, long account)
    {
        lock (gate)
        {
            Prune(now);
            return Of(account) is { } g && g.Members[0].Account == account;
        }
    }

    /// <summary>Whether both accounts are members of one session at `now`: the silent members and sessions are dropped first (<see cref="Prune"/>), so a session that expired without a disconnect gives nobody a right before another request prunes it.</summary>
    public bool Together(double now, long a, long b)
    {
        lock (gate)
        {
            Prune(now);
            return Of(a) is { } g && g.Members.Any(m => m.Account == b);
        }
    }

    /// <summary>Whether the account is a joiner of a session at `now` whose launcher reported that his game loads a lodge the host allows (<see cref="SetLodgeJoin"/>, #1311): silent members and sessions are dropped first.</summary>
    public bool LodgeJoinOf(double now, long account)
    {
        lock (gate)
        {
            Prune(now);
            return Of(account)?.Members.Find(m => m.Account == account)?.LodgeJoin == true;
        }
    }

    /// <summary>The launcher of a joiner reports what the game it started for ONE join has (`session` is the join's session token from the launch URL, `ok` whether every lodge patch is applied): the flag of the account's current membership is set to `ok` only when that membership was made by this join, so a late report of an earlier join (or of a process that was replaced) changes nothing. True when the report was taken: the account is a joiner of a session at `now`, not its host, and the session is its current one.</summary>
    public bool SetLodgeJoin(double now, long account, string session, bool ok)
    {
        lock (gate)
        {
            Prune(now);
            if (Of(account) is not { } g || g.Members[0].Account == account || g.Members.Find(m => m.Account == account) is not { } m || m.Session != Store.Hash(session)) return false;  // the host is the first member and needs no report
            m.LodgeJoin = ok;
            Save();
            return true;
        }
    }

    void LeaveLocked(double now, long account)
    {
        if (Of(account) is not { } g) return;
        if (g.Host == account) games.Remove(g.Id);
        else
        {
            if (g.Members.Find(m => m.Account == account)?.Seen is null) JoinFailed(g, account, now);  // it left before its game was in the hunt
            g.Members.RemoveAll(m => m.Account == account);
        }
        Save();
    }

    /// <summary>Takes back the join that made `session` (its launch was refused or threw): that membership only, so a later join stays, and no failed join of the host.</summary>
    public void Unjoin(long account, string session)
    {
        lock (gate)
        {
            var token = Store.Hash(session);
            if (Of(account)?.Members.RemoveAll(m => m.Account == account && m.Session == token) > 0) Save();
        }
    }

    /// <summary>The account is in no session any more; its own ends with it.</summary>
    public void Leave(double now, long account)
    {
        lock (gate) LeaveLocked(now, account);
    }

    /// <summary>The host's ban: `banned` leaves the session of `host`, if it is in it (it stops counting toward the players and its session token no longer connects).</summary>
    public void Kick(long host, long banned)
    {
        lock (gate)
            if (Of(banned) is { } g && g.Host == host && banned != host)
            {
                g.Members.RemoveAll(m => m.Account == banned);
                Save();
            }
    }

    /// <summary>A new session with its host (`g.Host`) as the only member; the network id is made here.</summary>
    public void Create(double now, Game g, string session)
    {
        lock (gate)
        {
            LeaveLocked(now, g.Host);
            do g.Id = 7_000_000_000L + RandomNumberGenerator.GetInt32(1_000_000_000); while (games.ContainsKey(g.Id));
            g.Start = now;
            g.Members = [new(g.Host, Store.Hash(session), now)];
            games[g.Id] = g;
            Save();
        }
    }

    /// <summary>Why the player cannot join `g` now, the first of: `own` (the player hosts it), `banned` (the host banned the player from its games, `bannedBy` says so of a host), `friends` (a friends-only session of a stranger), `hunterscore` (a score out of its range), `starting` (the host's port and
    /// network id are not known yet, or its network id is another account's, <see cref="Owns"/>), `punch` (the punch-through server's list is current, has clients and the host's network id is not in it: its game never registered there, so a joiner would wait for a punch that cannot come, <see cref="NatClients.Lacks"/>), `network` (the host's connect came over IPv6, which the game cannot use, and the punch-through server has no IPv4 address for its network id, <see cref="SettleNetworkId"/>; the connect's address is already IPv4 for an IPv4-mapped peer), `password` (the session has one and `password` is not it; null asks for none), `full`; null when the player may. The one rule of <see cref="Join"/> and of the games list's `why`.</summary>
    public static string? Why(Game g, long account, long score, Func<long, bool> friendOf, Func<long, bool> bannedBy, string? password = null, bool unpunched = false, Func<long, bool>? solo = null)
    {
        if (g.Host == account) return "own";
        if (bannedBy(g.Host)) return "banned";
        if (!g.Public && !friendOf(g.Host)) return "friends";
        if (score < g.HsMin || score > g.HsMax) return "hunterscore";
        if (!g.Ready) return "starting";
        if (unpunched) return "punch";
        // Cloudflare's "Pseudo IPv4" stays off: with "Overwrite headers" an IPv6 host would look like IPv4 and pass here
        if (IsIpv6(g.Members[0].Ip)) return "network";
        if (g.Password != "" && (password is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(g.Password)))) return "password";
        if (g.Members.Count(m => m.Account != account) >= g.Max) return "full";
        // the solo-only limit is said last, and like a host who is not ready: a game one could not join anyway keeps its own reason
        return solo is not null && (solo(account) || solo(g.Host)) ? "punch" : null;
    }

    /// <summary>Add the player to session `id`, or say why not: `gone` (no such session), `own_game`, `banned`, `not_allowed` (`friends` or `hunterscore` of <see cref="Why"/>), `host_not_ready` (`starting` or `punch`), `host_network` (`network`), `password`, `full`, `bad_start`
    /// (`startOk` is false: the start tent is not the host's, checked by the caller before the lock and only reported here, once the rule lets the player in). `hostTent` is the host's tent the player starts at, kept with the player for its connect (the lodge flag starts false: <see cref="SetLodgeJoin"/>).
    /// `session` makes the player's session token once it is let in; null (the credential it is made under ended, <see cref="State.SignedOut"/>): the player is not added. It is a database write, so it runs with the lock free
    /// (a heartbeat holding the write lock asks for this lock: a join waiting for the write lock under it stalled both until its command timed out, #1785); the rule is checked again after it, and the token of a join refused then goes to `drop`.
    /// `content_missing`: a game whose host's game got an event's content and a player who has not `declared` it, or one whose add-ons or event content need a newer version than his `contentVersion` (<see cref="Game.NeededVersion"/>).</summary>
    public (Game? Game, string? Error, string? Session) Join(double now, long id, long account, string password, long score, Func<long, bool> friendOf, Func<long, bool> bannedBy, Func<string?> session,
                                                             Action<string> drop, long? hostTent = null, bool startOk = true, bool declared = false, int contentVersion = 0)
    {
        string? Refused(out Game g)
        {
            Prune(now);
            if (!games.TryGetValue(id, out g!) || Silent(g, now)) return "gone";
            if (Why(g, account, score, friendOf, bannedBy, password, Unpunched(g), Solo) is { } why)
                return why switch { "own" => "own_game", "friends" or "hunterscore" => "not_allowed", "starting" or "punch" => "host_not_ready", "network" => "host_network", _ => why };
            if (!startOk) return "bad_start";  // the start first: its reason keeps its priority over the content's
            return g.Content && !declared || g.NeededVersion > contentVersion ? "content_missing" : null;  // a joiner without the content of a host that has it
        }
        string? error;
        lock (gate) error = Refused(out _);
        if (error is not null) return (null, error, null);
        if (session() is not { } token) return (null, State.SignedOut, null);
        lock (gate)
            if ((error = Refused(out var g)) is null)
            {
                g.Members.RemoveAll(m => m.Account == account);  // a second join of this session replaces the first: no failed join of the host, even when the first never connected
                LeaveLocked(now, account);
                g.Members.Add(new(account, Store.Hash(token), now) { HostTent = hostTent, ContentDeclared = g.Content && declared });
                Save();
                return (g.Copy(), null, token);
            }
        drop(token);
        return (null, error, null);
    }

    /// <summary>A member of exactly this account and session token who is not the game's host: whether he declared at join that his game has the host's event content (<see cref="Member.ContentDeclared"/>) and the content version the
    /// game needs (<see cref="Game.NeededVersion"/>); null for any other.</summary>
    public (bool Declared, int NeededVersion)? Joiner(double now, long account, string session)
    {
        lock (gate)
        {
            Prune(now);
            var hash = Store.Hash(session);
            foreach (var g in games.Values)
                if (g.Members.Find(m => m.Session == hash && m.Account == account && m.Account != g.Host) is { } me)
                    return (me.ContentDeclared, g.NeededVersion);
            return null;
        }
    }

    /// <summary>Whether the session token belongs to a member of a game whose host's game got the event's content (<see cref="Game.Content"/>).</summary>
    public bool HasContent(double now, string session)
    {
        lock (gate)
        {
            Prune(now);
            var hash = Store.Hash(session);
            return games.Values.Any(g => g.Content && g.Members.Any(m => m.Session == hash));
        }
    }

    /// <summary>The joiner (<see cref="Joiner"/>) of exactly this account and session token leaves its game; false (nothing removed) when there is none, as when the player has joined another game since.</summary>
    public bool DropJoiner(double now, long account, string session)
    {
        lock (gate)
        {
            Prune(now);
            var hash = Store.Hash(session);
            foreach (var g in games.Values)
                if (g.Members.Find(m => m.Session == hash && m.Account == account && m.Account != g.Host) is { } me)
                {
                    g.Members.Remove(me);
                    Save();
                    return true;
                }
            return false;
        }
    }

    /// <summary>The first connect of the host with this session token decides whether its game has the content of a running event (<paramref name="content"/>) and which add-ons it has, with the content version a guest needs for them and the event animals and the one the host's game counts as, and the game keeps
    /// that for good (<see cref="Game.Content"/>, <see cref="Game.Addons"/>): its joiners need the content too, and a later connect of the host (after a report came or went, or the event ended) is served the same, so no guest admitted
    /// under one mode meets the other. The pinned mode and add-ons; the ones given for a session that is no game's host.</summary>
    public (bool Content, string[] Addons) Pin(long host, string session, bool content, string[] addons, int neededVersion, int hostVersion)
    {
        lock (gate)
        {
            var hash = Store.Hash(session);
            if (games.Values.FirstOrDefault(g => g.Host == host && g.Members[0].Session == hash) is not { } g) return (content, addons);
            if (!g.ContentPinned)
            {
                (g.Content, g.Addons, g.NeededVersion, g.HostVersion, g.ContentPinned) = (content, addons, neededVersion, hostVersion, true);
                Save();
            }
            return (g.Content, g.Addons);
        }
    }

    /// <summary>The player of this session token connects from `ip`: the session and the player (copies), or null when the token belongs to none.</summary>
    public (Game Game, Member Me)? Connect(double now, string session, string? ip)
    {
        lock (gate)
        {
            Prune(now);
            var hash = Store.Hash(session);
            foreach (var g in games.Values)
                if (g.Members.Find(m => m.Session == hash) is { } me)
                {
                    me.Ip = ip;
                    SettleNetworkId(g, me, now);
                    Save();
                    return (g.Copy(), me.Copy());
                }
            return null;
        }
    }

    /// <summary>Change the account's session and player (the real ones, inside the lock); nothing when it is in none.</summary>
    public void Update(double now, long account, Action<Game, Member> change)
    {
        lock (gate)
        {
            Prune(now);
            if (Of(account) is { } g && g.Members.Find(m => m.Account == account) is { } me)
            {
                var first = me != g.Members[0] && me.Seen is null;
                change(g, me);
                if (first && me.Seen is not null)  // a joiner's first heartbeat: its game is in the hunt, unless it came to say it could not connect (it is out of the session then)
                    if (g.Members.Contains(me))
                    {
                        LogJoin(g, account, now, true);
                        failedJoins.Remove(g.Host);
                        if (g.Members[0].Natted) Console.WriteLine("multiplayer: a joiner is in the hunt of a host whose IPv6 address was replaced");
                    }
                    else JoinFailed(g, account, now);
                SettleNetworkId(g, me, now);
                Save();  // ponytail: see Save, the whole text is rebuilt on every member heartbeat
            }
        }
    }

    public List<Game> Open(double now)
    {
        lock (gate)
        {
            Prune(now);
            return [.. games.Values.Where(g => !Silent(g, now)).OrderBy(g => g.Start).Select(g => { var open = g.Copy(); open.JoinsFail = JoinsFail(g.Host, now); return open; })];
        }
    }

    public Game? Find(double now, long id) => Open(now).Find(g => g.Id == id);
}

public sealed partial class State
{
    internal readonly Games games = new();

    static long? Num(string s) => Py.IsDigit(s) && long.TryParse(s, out var n) ? n : null;

    static string Cut(string s, int n) => s.Length > n ? s[..n] : s;

    /// <summary>A hunterscore limit of the form: whole, at most 99999 (the website's slider ends at 3000).</summary>
    static long? Hs(string s) => Num(s) is { } n ? Math.Min(n, 99999) : null;

    /// <summary>A world coordinate as the game sends it: whole numbers without a fraction.</summary>
    static JsonNode Coord(double d) => d == Math.Floor(d) ? (JsonNode)(long)d : d;

    /// <summary>Launch/start_mp: the account opens a session as its host and a hunt at the form's start (as <see cref="NoteLaunch(long, byte[], Req)"/>); `session` is the token the game
    /// will connect with. The form: `reserve`, `start` and `loctype` (or `lodge_id`), `time`, `loadout_id`, and the session's `name` (up to 25 characters, else "&lt;handle&gt;'s game"),
    /// `description` (255), `language` (one of <see cref="Games.HostLanguages"/>, else none), `public_game` (0: friends only), `free_players`, `hs_min`, `hs_max`, `password` (20) and `max_players` (2 to 8, else 8).</summary>
    public void HostGame(long account, string session, byte[] formBody, Req? from = null, Store.Credential? under = null)
    {
        var form = Py.ParseQs(Encoding.UTF8.GetString(formBody));
        games.Create(Clock(), new Games.Game
        {
            Host = account, Reserve = Num(Form1(form, "reserve")) ?? 0, Time = Form1(form, "time"),
            Name = Form1(form, "name") is { Length: > 0 } name ? Cut(name, 25) : $"{Store.HandleOf(account)}'s game",
            Description = Cut(Form1(form, "description"), 255), Public = Form1(form, "public_game") != "0", Free = Form1(form, "free_players") != "0",
            Language = Games.HostLanguageOf(Form1(form, "language")), HsMin = Hs(Form1(form, "hs_min")), HsMax = Hs(Form1(form, "hs_max")), Password = Cut(Form1(form, "password"), 20),
            Max = (int)Math.Clamp(Num(Form1(form, "max_players")) ?? 8, 2, 8),
        }, session);
        NoteLaunch(account, form, from: from, under: under);
    }

    /// <summary>Launch/join: the account joins session `network_id` (form as at <see cref="HostGame"/>: `start` and `loctype` or `lodge_id`, `loadout_id`, `password`) and a hunt opens in the
    /// session's reserve, at its time unless the form has one. Error: see <see cref="Games.Join"/>, or <see cref="SignedOut"/> when <paramref name="under"/> (the credential of the request, <see cref="Store.AddTokenUnder"/>) ended meanwhile; else the session token the game will connect with.
    /// <paramref name="opening"/> (the session token) runs once the join is accepted, before the hunt opens; false: the launch is refused, <see cref="SignedOut"/>, no hunt opens. Refused, or anything from there on thrown, the join is taken back (<see cref="Games.Unjoin"/>).</summary>
    public (string? Error, string? Session) JoinGame(long account, byte[] formBody, Req? from = null, Store.Credential? under = null, Func<string, bool>? opening = null)
    {
        var form = Py.ParseQs(Encoding.UTF8.GetString(formBody));
        if (Num(Form1(form, "network_id")) is not { } id) return ("gone", null);
        var score = HunterScore(account);
        var friends = Store.FriendsOf(account, LocalAccount).Friends;  // read before the lock: every heartbeat waits on it
        var bannedBy = Store.BannedBy(account);
        // `host_tent` 1: the start is a tent of the game's host (`start`, a guid of the host's items) rather than one of the joiner's own.
        // The join map doesn't offer the joiner's own tents: its tent markers are the host's, and a tent of each can have the same guid, so the flag says whose is meant
        var wantsHostTent = Form1(form, "host_tent") == "1";
        long? hostTent = wantsHostTent && TentDefine.IsMatch(Form1(form, "loctype")) ? Num(Form1(form, "start")) : null;
        // the host's database is read here, before the games lock; a refused player still sees the refusal of `Games.Why` first, `Games.Join` reports `bad_start` only after it
        var startOk = !wantsHostTent;
        if (hostTent is { } guid && games.Find(Clock(), id) is { } peek)
        {
            using var con = Con(peek.Host);
            startOk = TentAt(con, guid, peek.Reserve);
        }
        // the joiner's content version: what his launcher declares before his game runs (`content_version`), else what the launch of the request reported (a join from a running game)
        var version = Num(Form1(form, "content_version")) is { } declaredVersion ? (int)Math.Clamp(declaredVersion, 0, int.MaxValue)
            : Form1(form, "species_content") == "1" ? UnreportedContentVersion : ContentVersionOf(account, Store.LaunchOf(under));
        var (joined, error, session) = games.Join(Clock(), id, account, Form1(form, "password"), score,
            friends.Contains, bannedBy.Contains, () => Store.CreateTokenUnder(under, account, Lifetimes.Session), Store.DeleteToken, hostTent, startOk, Form1(form, "species_content") == "1", version);  // a joiner whose launcher does not declare the content (`species_content` 1) is refused by a host whose game has it
        if (joined is null) return (error, null);
        form["reserve"] = [joined.Reserve.ToString()];
        if (Form1(form, "time") == "") form["time"] = [joined.Time];
        var opened = false;
        try
        {
            if (opening?.Invoke(session!) != false)
            {
                NoteLaunch(account, form, hostTent is not null, from, under);
                opened = true;
            }
        }
        finally { if (!opened) games.Unjoin(account, session!); }
        return opened ? (null, session) : (SignedOut, null);
    }

    /// <summary>The error of <see cref="JoinGame"/> when the credential of the join ended meanwhile (Sign out everywhere).</summary>
    public const string SignedOut = "signed_out";

    /// <summary>The connect reply's `network` for a player of a session: the host's own, or a joiner's with the host as its one client (its address as the server saw its connect, its port and network id from event 29).</summary>
    static JsonObject Network(Games.Game g, Games.Member me, string? handle, string? hostHandle)
    {
        var host = g.Members[0];
        return new JsonObject
        {
            ["singleplayer"] = false, ["host"] = g.Host, ["user_id"] = me.Account, ["handle"] = handle, ["ip"] = me.Ip, ["max_players"] = g.Max,
            ["clients"] = me.Account == g.Host ? null : new JsonArray(new JsonObject
            {
                ["user_id"] = g.Host, ["handle"] = hostHandle, ["ip"] = host.Ip ?? "", ["port"] = host.Port, ["guid"] = host.Guid,
            }),
        };
    }

    /// <summary>What the event adds on the game's reserve number <paramref name="reserve"/> (<see cref="Facts.Event"/>): null when the event does not cover that reserve or the facts have nothing for it.</summary>
    (long[] Ammo, JsonObject[] Populations)? ContentOf(SeasonalEvent e, int reserve) => e.Covers(reserve) ? facts.Event(e.Name, reserve) : null;

    /// <summary>A hunt's event decision, made once by its first connect (`expeditions.event` and `event_sent`): <paramref name="Event"/> is the event's name when that connect sent the event's content ('' for none: the event does not run,
    /// the player does not play it or the reserve has no content), <paramref name="Sent"/> the event's name when it sent the event itself (`ingame_event`, with the content where the reserve has it), '' for none. Every later connect
    /// of the hunt sends what this says, whatever the setting, the window or the session are then. <paramref name="Block"/>: the `event` of settings.json it was made under (<see cref="EventOf"/>), null when this run does not know it.</summary>
    public readonly record struct EventDecision(string Event, string Sent, SeasonalEvent? Block = null)
    {
        /// <summary>The decision a row of `SELECT event, event_sent FROM expeditions` holds; null while undecided. A hunt decided before `event_sent` existed sent the event itself exactly when it sent content.</summary>
        public static EventDecision? Of(object?[]? row, SeasonalEvent? block = null) => row is { } r && r[0] is string e ? new(e, r[1] as string ?? e, block) : null;
    }

    /// <summary>The `event` block each hunt of this run decided under, by account and expedition (#1974): its later connects, and a guest's hunt that took its decision, send that block after an edit of settings.json.
    /// In memory: after a restart a hunt gets the block in force of the same name, as before.</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<(long Account, long Expedition), SeasonalEvent> huntBlocks = new();

    /// <summary>The decision a first connect of a hunt of a player who <paramref name="plays"/> seasonal events (his setting) on the game's reserve number <paramref name="reserve"/> makes at <paramref name="now"/> (the setting, the event's window and the reserve),
    /// from the caller's one reading of the event in force, <paramref name="configured"/>. A game without the event's content (<paramref name="hasContent"/>, <see cref="HasSpeciesContent"/>) gets no event on the event's own reserves (<see cref="SeasonalEvent.Covers"/>) when the event has content (<see cref="Facts.NeedsContent"/>): its own built-in
    /// Christmas settings would draw the event's creatures without the event's changes (red-nosed reindeer).</summary>
    EventDecision Decide(SeasonalEvent? configured, bool plays, bool hasContent, int reserve, double now) =>
        plays && configured is { } e && e.Running(now) && (hasContent || !(facts.NeedsContent(e.Name) && e.Covers(reserve))) ? new(ContentOf(e, reserve) is null ? "" : e.Name, e.Name, e) : new("", "");

    /// <summary>The event a decision sent, as settings.json had it when the decision was made (an edit since reaches new hunts only, #1974); one the run does not know is the event in force of that name; null when it sent none.</summary>
    SeasonalEvent? EventOf(EventDecision d) =>
        d.Sent == "" ? null : d.Block ?? (Seasonal is { } e && e.Name == d.Sent ? e : null);

    /// <summary>The event a decision shows for a game on the game's reserve number <paramref name="reserve"/> (the games list's `event`): the event the game sends (`Sent`, with or without content there) when the event lists that reserve, or when one of its
    /// client-side species is drawn there (<see cref="EventReserve"/>) and the game has the event's content (<paramref name="hasContent"/>: without it none is drawn) of the version it needs (<paramref name="version"/>); else '' (none).</summary>
    string ListedEvent(EventDecision d, int reserve, bool hasContent, int version) => EventOf(d) is { } e && (e.Covers(reserve) || hasContent && EventReserve(e, reserve, version)) ? d.Sent : "";

    /// <summary>The decision of a multiplayer game (#996): the one its host's open hunt recorded at its first connect, and while the host has not connected, the one the server would make for him
    /// (<see cref="Decide"/> at <paramref name="now"/>). A game has one decision whoever joins it: the host's.</summary>
    EventDecision HostDecision(long host, int reserve, double now)
    {
        var configured = Seasonal;
        return HostRecorded(host) ?? Decide(configured, PlaysEvent(configured, host), AccountHasSpeciesContent(host), reserve, now);
    }

    /// <summary>The decision the host's open hunt recorded; null while he has none.</summary>
    EventDecision? HostRecorded(long host)
    {
        using var con = Con(host);
        return con.Rows("SELECT event, event_sent, id FROM expeditions WHERE account_id = $a AND end_ts IS NULL ORDER BY id DESC LIMIT 1").FirstOrDefault() is { } row
            ? EventDecision.Of(row, huntBlocks.GetValueOrDefault((host, (long)row[2]!))) : null;
    }

    /// <summary>What a heartbeat tells of the session: event 29 `{port, guid, color}` stores the player's port, network id and colour; event 30 `{guid}` (the connection to the host failed)
    /// drops a joiner when the guid is the host's; the host's `player_positions` give where each player is. Every heartbeat keeps its player alive.</summary>
    void NoteNetwork(long account, JsonArray events, JsonNode? positions)
    {
        var now = Clock();
        games.Update(now, account, (g, me) =>
        {
            me.Seen = now;
            foreach (var e in events.OfType<JsonObject>())
                if (Is(e["event"], 29) && Py.IsInt(e["port"]) && Py.L(e["port"]) is > 0 and < 65536 && ulong.TryParse(Py.Str(e["guid"]), out var guid))
                    (me.Port, me.Guid, me.Color) = ((int)Py.L(e["port"]), guid.ToString(), Py.Str(e["color"]) is { Length: 6 } c && c.All(Uri.IsHexDigit) ? c.ToLowerInvariant() : "");
                else if (Is(e["event"], 30) && me != g.Members[0] && ulong.TryParse(Py.Str(e["guid"]), out var failed) && failed.ToString() == g.Members[0].Guid)
                    g.Members.Remove(me);
            if (me == g.Members[0] && positions is JsonArray rows)
                foreach (var row in rows.OfType<JsonObject>())
                    if (Py.IsNum(row["user_id"]) && g.Members.Find(m => m.Account == Py.L(row["user_id"])) is { } at && Py.IsNum(row["x"]) && Py.IsNum(row["y"]) && Py.IsNum(row["z"]))
                        (at.X, at.Y, at.Z, at.Positioned) = (Py.D(row["x"]), Py.D(row["y"]), Py.D(row["z"]), true);
        });
    }

    /// <summary>The offline IP database's places, from the `geoip_file` setting; null without one: every `distance` of the website's list is null.</summary>
    public Places? Places { get; set; }

    /// <summary>The punch-through server's list of connected clients, from the `natpt_clients_file` setting; null without one: an IPv6 host stays `network`.</summary>
    public NatClients? Nat { set => games.Nat = value; }

    /// <summary>Keep the open sessions in `file` (the server's `games.json` in `data_dir`) and take back those the last run left in it: their hosts count as heard from now, so a host that does not send a heartbeat within
    /// <see cref="Games.Grace"/> loses its session (docs/server/multiplayer.md). Logs the number taken back.</summary>
    public void KeepGames(string file) => Console.WriteLine($"multiplayer: {games.Keep(file, Clock())} sessions taken back from {Path.GetFileName(file)}");

    // The real score on purpose, also for the limits of games and the player lists, not the score others see.
    long HunterScore(long account) => Store.AccountJson(account)["hunterscore"] is { } h && Py.IsNum(h) ? Py.L(h) : 0;

    /// <summary>Network/list: the open sessions, oldest first, as the original lists them (no country or continent). With a `caller` (the website's list) each session also has `language` (its host's, null for none), `joinable` and `why`, the refusal
    /// <see cref="Games.Why"/> gives that player (null and true when it may join; a password session is never joinable, its `why` is `password`), and each client `mapX` and `mapY`: its position as percent of the
    /// reserve's map picture, with the box and <see cref="Percent"/> of <see cref="LaunchCatalogue"/> (world x to the right, z down) kept within 0 to 100, null before the host's heartbeat gave one. The friends-only or password
    /// session of a caller who may not join (`why` is not null: friends only, hunterscore, password, full ...) and is not in it shows no position at all: `mapX`, `mapY`, `x`, `y` and `z` are null. Without a `caller` (the game's own list, which cannot name the player: it takes no token and no cookie) the
    /// friends-only and password sessions send `x`, `y` and `z` as 0, the value of a player with no position yet. With <paramref name="website"/> (`GET /catalog/games`, for the website and the launcher; the game's own list never has it) every session also has `event`
    /// (the id of the seasonal event it runs, null for none: its host's decision, <see cref="HostDecision"/>) and `event_differs` (the event state differs from what the caller's own single-player hunt on that reserve would get now: <see cref="Decide"/>; false without a caller), and `distance` (<see cref="HostDistance.Bucket"/> of the places of the
    /// `viewerIp` and the host's connect address: `short`, `medium` or `long`; null when either place is unknown, for the caller's own game and without a caller; the places themselves never leave).</summary>
    public byte[] NetworkListReply(long? caller = null, bool website = false, string? viewerIp = null)
    {
        var viewerPlace = new Lazy<(double Lat, double Lon)?>(() => Places?.Locate(viewerIp));  // once for the list, and not at all without a database
        var score = caller is { } me ? HunterScore(me) : 0;
        var friends = caller is { } you ? Store.FriendsOf(you, LocalAccount).Friends : [];
        var listed = Seasonal;
        var callerPlays = website && caller is { } viewer && PlaysEvent(listed, viewer);  // read once for the list, not once per game
        var callerContent = website && caller is { } reader && AccountHasSpeciesContent(reader);  // the same
        var callerVersion = website && caller is { } versioned ? NewestContentVersion(versioned) : 0;  // the same
        var bannedBy = caller is { } me2 ? Store.BannedBy(me2) : [];
        var starts = new Lazy<Dictionary<long, List<JsonObject>>>(StartLocations);
        // a game whose host is banned or locked since is gone for everyone, and such a member is left out (<see cref="Games.Retire"/>)
        return Py.DumpBytes(new JsonArray([.. games.Open(Clock()).Select(g =>
        {
            var members = g.Members;
            var reserve = Arr(G(application, "reserves", null)).OfType<JsonObject>().FirstOrDefault(r => TryKey(r["id"], out var k) && k == g.Reserve);
            var why = caller is { } who ? Games.Why(g, who, score, friends.Contains, bannedBy.Contains, unpunched: games.Unpunched(g), solo: games.Solo) : null;
            var addons = !website ? [] : g.ContentPinned ? g.Addons : HostAddons(g.Host, (int)g.Reserve - 1, Clock());  // of the host's game
            var shown = caller is null ? g is { Public: true, Password: "" } : why is null || g.Members.Any(m => m.Account == caller);  // the website's list shows positions to those who may join it or are in it
            var box = caller is not null && shown && g.Members.Any(m => m.Positioned) ? MapBox(g.Reserve, starts.Value.GetValueOrDefault(g.Reserve) ?? []) : default;
            var list = new JsonObject
            {
                ["id"] = g.Id, ["name"] = g.Name, ["handle"] = Store.HandleOf(g.Host), ["host"] = g.Host, ["description"] = g.Description == "" ? null : g.Description,
                ["password"] = g.Password != "", ["public"] = g.Public, ["singleplayer"] = false, ["freeplayers"] = g.Free, ["hs_min"] = g.HsMin, ["hs_max"] = g.HsMax,
                ["max_players"] = g.Max, ["start_ts"] = (long)g.Start, ["clients_len"] = members.Count,
                ["clients"] = new JsonArray([.. members.Select(m =>
                {
                    var client = new JsonObject
                    {
                        ["user_id"] = m.Account, ["handle"] = Store.HandleOf(m.Account), ["guid"] = m.Guid, ["color"] = m.Color, ["avatar"] = website && AvatarSite is { } site ? AvatarUrl(m.Account, site) : Avatar(m.Account),
                        ["x"] = shown ? Coord(m.X) : 0, ["y"] = shown ? Coord(m.Y) : 0, ["z"] = shown ? Coord(m.Z) : 0, ["hunterscore"] = HunterScore(m.Account),
                    };
                    if (caller is null) return (JsonNode?)client;
                    var at = shown && m.Positioned;
                    client["mapX"] = at ? (double?)Math.Clamp(Percent(m.X, box.Left, box.Right), 0, 100) : null;
                    client["mapY"] = at ? (double?)Math.Clamp(Percent(m.Z, box.Top, box.Bottom), 0, 100) : null;
                    if (!shown) client["x"] = client["y"] = client["z"] = null;
                    return (JsonNode?)client;
                })]),
                ["reserve"] = new JsonObject
                {
                    ["id"] = g.Reserve, ["define"] = C(reserve?["define"]) ?? "", ["name"] = C(reserve?["name"]) ?? "", ["species"] = new JsonArray(), ["border"] = new JsonArray(),
                },
            };
            if (website)
            {
                var gameReserve = (int)g.Reserve - 1;  // the game's own reserve number, as the lodge's / 100
                var gameEvent = ListedEvent(HostDecision(g.Host, gameReserve, Clock()), gameReserve, g.ContentPinned ? g.Content : AccountHasSpeciesContent(g.Host), g.ContentPinned ? g.NeededVersion : NewestContentVersion(g.Host));  // the host's game as its first connect pinned it
                list["event"] = gameEvent == "" ? null : gameEvent;
                list["event_differs"] = caller is not null && ListedEvent(Decide(listed, callerPlays, callerContent, gameReserve, Clock()), gameReserve, callerContent, callerVersion) != gameEvent;
                list["joins_fail"] = g.JoinsFail;
                if (addons.Length > 0) list["addons"] = new JsonArray([.. addons.Select(a => (JsonNode?)a)]);
                list["distance"] = caller is null || g.Host == caller || Places is null ? null : HostDistance.Bucket(viewerPlace.Value, Places.Locate(g.Members[0].Ip));
            }
            if (caller is not null)
            {
                list["language"] = g.Language == "" ? null : g.Language;
                list["joinable"] = why is null;
                list["why"] = why;
            }
            return (JsonNode?)list;
        })]));
    }

    /// <summary>`GET /catalog/games/&lt;id&gt;/placed`: the host's placed items on the session's reserve (<see cref="PlacedItems"/>) for a player the session would let in, by the rule of <see cref="Games.Why"/> with `password` (null: none given);
    /// else the reason, `gone` (no such session) or the join's own refusal, and no items.</summary>
    public (string? Why, JsonObject? Items) GamePlaced(long caller, long id, string? password)
    {
        if (games.Find(Clock(), id) is not { } g) return ("gone", null);
        var why = Games.Why(g, caller, HunterScore(caller), Store.FriendsOf(caller, LocalAccount).Friends.Contains, Store.BannedBy(caller).Contains, password, games.Unpunched(g), games.Solo);
        return why is null ? (null, PlacedItems(g.Host, g.Reserve)) : (why, null);
    }

    /// <summary>Map/locations: the catalogue's locations of the reserve of session `network_id` (else of `reserve`), `[]` for neither.</summary>
    public byte[] MapLocationsReply(byte[] formBody)
    {
        var form = Py.ParseQs(Encoding.UTF8.GetString(formBody));
        var reserve = Num(Form1(form, "network_id")) is { } id ? games.Find(Clock(), id)?.Reserve : Num(Form1(form, "reserve"));
        return Py.DumpBytes(new JsonArray([.. Arr(G(application, "locations", null)).OfType<JsonObject>()
            .Where(l => reserve is not null && TryKey(l["reserve"], out var r) && r == reserve)
            .Select(l => (JsonNode?)new JsonObject
            {
                ["id"] = C(l["id"]), ["define"] = C(l["define"]) ?? "", ["name"] = PlaceName(l) ?? "", ["description"] = "", ["reserve"] = C(l["reserve"]),
                ["type"] = C(l["type"]), ["pos"] = C(l["pos"]), ["metadata"] = new JsonObject(),
            })]));
    }

    /// <summary>Held while a heartbeat with a harvest is stored and credited, see <see cref="HeartbeatReply"/>.</summary>
    readonly object harvestGate = new();

    /// <summary>Whose a harvest (event 3, `eventId` its stored row in `con`'s account, the harvester's) is: null, the harvester's, which is every harvest outside a multiplayer game, one of an animal
    /// nobody hit and one whose last hit is the harvester's own; (shooter, false), the harvest of the member who shot the animal last (another member's newest event 1 on the same `individual`, of the
    /// same species (a hit names the catalogue number plus one) when it names one, after that member joined, however long before this event, as the original did); (_, true), a second harvest of an animal
    /// a member already harvested since its last hit, which counts for nobody. When the spawn records (event 7) of that earlier harvest and of this one both exist and differ (<see cref="SameSpawn"/>), the earlier
    /// one was of another animal that had the same `individual` number: the hits before it were on that animal, so nobody in the session hit this one and it is the harvester's.</summary>
    (long Account, bool Ignore)? CreditOf(Db con, Games.Game? game, JsonObject e3, long eventId)
    {
        if (con.Account is not { } me || game is null)
            return null;
        var (individual, variant) = (e3["individual"], e3["extended_species"]);
        var members = game.Members.Select(m => (m.Account, Since: m.Joined, Db: m.Account == me ? con : Con(m.Account))).ToList();
        try
        {
            (long Account, long Id)? last = null;
            foreach (var (account, since, db) in members)
                foreach (var r in db.Rows("SELECT id, body FROM events WHERE account_id = $a AND event = 1 AND individual = ? AND ts >= ? AND id < ? ORDER BY id DESC", individual, since, eventId))
                {
                    var species = Parse(r[1])["species"];
                    if (Py.IsNum(species) && Py.IsNum(variant) && Py.L(species) != Py.L(variant) % 100 + 1)
                        continue;
                    if (last is null || (long)r[0] > last.Value.Id)
                        last = (account, (long)r[0]);
                    break;
                }
            JsonObject Spawn(Db db, long before) => db.Rows($"SELECT body FROM events WHERE account_id = $a AND id = {SightingId("?1", "?2")}", individual, before)
                .FirstOrDefault() is { } row ? Parse(row[0]) : new JsonObject();
            foreach (var (_, since, db) in members)
                if (db.Scalar($"SELECT MAX(id) FROM events WHERE account_id = $a AND event = 3 AND individual = ? AND json_extract(body, '$.extended_species') IS ? AND ts >= ? AND id > ? AND id < ? AND {Facts.NotCarcass("body")}",
                              individual, variant, since, last?.Id ?? 0, eventId) is long earlier)
                    return Spawn(db, earlier) is { Count: > 0 } was && Spawn(con, eventId) is { Count: > 0 } mine && !SameSpawn(was, mine) ? null : (0, true);
            return last is { } l && l.Account != me ? (l.Account, false) : null;
        }
        finally
        {
            foreach (var (account, _, db) in members)
                if (account != me)
                    db.Dispose();
        }
    }

    /// <summary>The accounts whose latest harvest counts for the member who shot the animal (<see cref="TryCredit"/>), with that member's account id: their confirm-kill screen shows a harvest that is not theirs to taxidermize, and whose it is.
    /// In memory only: a harvest's screen lasts seconds.</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<long, long> creditedAway = new();

    /// <summary>`GET /v1/harvest/screen`: whether the harvest on the account's confirm-kill screen (its latest) is its own to taxidermize: false when it counts for the member who shot the animal (#1042). The in-game page asks
    /// when the screen gets its score and keeps the Taxidermize button disabled until a true answer (<c>TimerFix</c>). Also false when that latest harvest is already taxidermized: the game reopens the same kill's page after
    /// a lost connection and the launcher's confirm kill score patch (#1287) shows its score again, and the game's payload does not say the mount was bought, so the button would offer a second purchase the server refuses.</summary>
    public bool HarvestScreenOwn(long account) => !creditedAway.ContainsKey(account) && !LatestHarvestDone(account);

    /// <summary>`GET /v1/harvest/screen` (#1441): <see cref="HarvestScreenOwn"/> as `taxidermy`; `credited_to`, the shooter's handle, when the harvest counts for him (the page's "Shot by" line); `bonus` `{multiplier, name}` while a harvest gm$ bonus runs
    /// (<see cref="BonusAt"/>; `name` is the setting's in the account's launch language, null when it has none). Each of the two is absent otherwise.</summary>
    public JsonObject HarvestScreen(long account)
    {
        var screen = new JsonObject { ["taxidermy"] = HarvestScreenOwn(account) };
        if (creditedAway.TryGetValue(account, out var shooter) && !Store.Hidden(shooter) && Store.HandleOf(shooter) is { } handle)  // his handle now, after a rename too; none once he is banned or locked
            screen["credited_to"] = handle;
        if (BonusAt(Clock(), LaunchLanguageOf(account)) is { } bonus)
            screen["bonus"] = new JsonObject { ["multiplier"] = bonus.Multiplier, ["name"] = bonus.Name };
        return screen;
    }

    /// <summary>The account's latest harvest, once its heartbeat is committed: `shooter`, the account of the member it counts for (<see cref="TryCredit"/>), null when it is the account's own.</summary>
    void NoteHarvestScreen(long account, long? shooter)
    {
        if (shooter is { } id)
            creditedAway[account] = id;
        else
            creditedAway.TryRemove(account, out _);
    }

    /// <summary>One harvest of a heartbeat, in its transaction (<see cref="Heartbeat"/>'s `credit`): true when it is not the harvester's, so the heartbeat drops it: a second harvest of an animal (counts for nobody), or the shooter's
    /// (<see cref="CreditHarvest"/> wrote it, and the shooter is added to `shooters`: its hunterscore follows after the commit; the harvester's mission objectives follow it, <see cref="HarvesterEvent"/>, their
    /// updates 15 added to `updates`, the heartbeat's reply, once the write is released). Once released, the reply also gets the harvester's update 6 for his confirm-kill screen: the shooter's score (score, its text and type,
    /// trophy shot) on his own `individual`, the `css` the shooter was paid for it (bonus included: the screen shows the amount, the original's way, #1441) and `kill_id` 0 (no harvest of his to taxidermize). Nothing is booked for him: the
    /// amount is only in that reply, and nothing reads an update 6 back (the wallet follows update 15, which only the shooter gets, from <see cref="CreditHarvest"/>). `screen` is told, for every harvest, the account of the shooter it is credited to, null when it is not (<see cref="NoteHarvestScreen"/>, after the commit).
    /// When writing it for the shooter fails, that write is undone (a savepoint) with the harvester's objectives, the failure is logged
    /// and the harvest stays the harvester's (false): it is never lost, and nothing else of the heartbeat, the harvester's queued updates included, is undone; nothing of the undone write reaches the reply.</summary>
    bool TryCredit(Db con, JsonObject e3, long eventId, JsonArray updates, List<long> shooters, Action<long?> screen, Action<Games.Game?> sessionRead)
    {
        screen(null);
        var game = con.Account is { } me ? games.SnapshotOf(me) : null;  // a fresh read for each harvest: a member who left or was banned since an earlier event of the heartbeat is not credited
        sessionRead(game);
        if (CreditOf(con, game, e3, eventId) is not { } credit)
            return false;
        if (credit.Ignore)
            return true;
        if (Store.Hidden(credit.Account))
            return false;  // locked or banned since the session was read: nothing is written to it, and the harvest stays the harvester's
        var ((e7Row, e7), (_, e22)) = KillEventRows(con, e3["individual"], Py.Dumps(e3));
        var mine = new JsonArray();
        con.Exec("SAVEPOINT credit");
        try
        {
            var theirs = con.Sharing(credit.Account);
            var (shot, score) = CreditHarvest(theirs, e3, e7, e22, game, e7Row);
            LinkHarvest(con, theirs, e3, Py.L(score["kill_id"]));  // the shooter's kill, before the harvester's copy of the update loses it
            if (DecisionRefs is { } refs)
                Decisions.Bring(con, refs, null, credit.Account, Py.L(score["kill_id"]), (long)Clock());
            CountedBy(theirs, Py.L(score["kill_id"]), () => HarvesterEvent(con, theirs, e3, e7, shot, eventId, mine), collector: con, key: "counted_harvester");
            con.Exec("RELEASE credit");
            shooters.Add(credit.Account);
            foreach (var u in mine.OfType<JsonObject>().ToList())
                Into(updates)(u.DeepClone().AsObject());
            score["kill_id"] = 0;
            updates.Add(score);
            screen(credit.Account);
            return true;
        }
        catch (Exception ex)
        {
            con.Exec("ROLLBACK TO credit");
            con.Exec("RELEASE credit");
            Console.WriteLine($"a harvest of account {con.Account} could not be written to account {credit.Account} and stays with its harvester: {ex.Message}");
            return false;
        }
    }

    /// <summary>A harvest another member made of an animal this account shot last (<see cref="CreditOf"/>) is stored as this account's own: its events (the harvester's trophy measurement and the harvest) join this
    /// account's, and the kill, page, score, gm$, missions and challenges follow from them as for a harvest of its own hunt, except that the missions' objectives are the harvester's (#2000, <see cref="HarvesterEvent"/>): the harvest is stored `picked` (`events.picked`), and <see cref="MissionEvent"/> and the replays of the missions (<see cref="Replay"/>) skip them (<see cref="Counts"/>). Its gm$ (update 15) come with the account's next heartbeat, but not its update 6: this account's
    /// game never opened a confirm-kill screen for it, and the update's `kill_id` would become its taxidermy target, so a screen of its own harvest open at that moment would buy for this kill. `theirs` is the shooter's
    /// view (<see cref="Db.Sharing"/>) of the harvester's connection, so the harvest and its credit are one transaction. `e7` stands in for the animal's spawn event when the shooter's own events have none.
    /// Returns the harvest's event id in this account and its update 6 (the score), for the harvester.</summary>
    (long Id, JsonObject Score) CreditHarvest(Db theirs, JsonObject e3, JsonObject e7, JsonObject e22, Games.Game? game, long e7Row)
    {
        var now = Clock();
        if (e22.Count > 0)
            theirs.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 22, ?, ?)", Py.Dumps(e22), now);
        var id = theirs.Insert("INSERT INTO events (account_id, event, body, ts, picked, hand) VALUES ($a, 3, ?, ?, 1, 1)", Py.Dumps(e3), now);
        void Pending(JsonNode update) => theirs.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(update));
        var gm = GmDecision(now);
        var score = StoreHarvest(theirs, e3, Trophy, AmmoCheck, HarvestPage, gm.Multiplier, gm.Event, gold => Pending(gold), e7, queue: false, record: (c, e, kill, o) => RecordKill(c, e, kill, o, game, credited: true), settings: gm.Settings, spawnRow: e7Row, check: CheckCredited);
        var updates = new JsonArray();
        CountedBy(theirs, Py.L(score["kill_id"]), () => MissionEvent(theirs, e3, updates));
        ChallengeEvent(theirs, e3);
        foreach (var update in updates)
            Pending(update!);
        return (id, score);
    }
}
