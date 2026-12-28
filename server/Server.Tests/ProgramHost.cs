using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>The real entry point (Program.cs) run in the test process, on a folder of its own: an invented install (a connect sample and a few item and species definitions in a made-up archive),
/// an invented settings file and a data folder. A command comes back with its exit code and what it printed; `serve` listens on 127.0.0.1 and a free port. A test that uses it is in
/// `ProcessState`: it swaps the console, the exit and stop hooks of Program.cs and Scoring's config, and puts them back.</summary>
sealed class ProgramHost : IDisposable
{
    public const string Steam = "76561190000000001";

    // what the game keeps of a hunter's start in its install: a connect reply of a test account, item definitions, species
    const string Sample = """
        {"account": {"account_id": 999, "avatar": 5, "avatar_id": 5, "avatar_url": "https://sample.example/a.jpg", "face": 3, "gender": 1, "handle": "sample_person", "hostname": "sample_person",
                     "hunterscore": 6000, "membership": 2, "fullbody_avatar": 888, "user_id": 998},
         "account_info": {"email": "sample@example.test", "steam_id": "steam-sample", "uuid": "u-1", "user_id": 998},
         "network": {"handle": "sample_person", "ip": "203.0.113.9", "host": 998, "user_id": 998},
         "config": {"domains": {"main": "sample.example"}},
         "boost": {"boost": []},
         "user_stats": {"achievement_stats": [], "bust_through_score": 9, "user_stats": {"animal": {"0": {"kills": 5}}, "distance": 12345}},
         "expedition": {"expedition_id": 123, "lodge": 0, "x": -1.0, "y": 2.0, "z": 3.0},
         "inventory": {"items": [], "infos": [], "active_services": {}},
         "wallet": {"em": 4321, "gm": 25},
         "skills": {"spotting": [6, 3], "tracking": [2, 1], "weapon": {"1000": 4}},
         "spawn": [], "competitions": [],
         "ethical": [[], [], [], [], [], [], [], [], [], [], [], [], [], [], [], [], [], [14, 15]], "species": [{"scale_factor": 1.0}, {"scale_factor": 0.8}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}, {"scale_factor": 1.0}]}
        """;

    const string Items = """
        [{"id": 257, "define": "TEST_SHOTGUN", "cat": "WEAPON", "group": "ITEM_GROUP_WEAPON", "type": "WEAPON", "name": "Test Shotgun", "price": 0, "units": -2, "inventory": {"weight": 3500}},
         {"id": 14, "define": "TEST_SHELLS", "cat": "AMMO", "group": "ITEM_GROUP_AMMO", "type": "AMMO", "name": "Test Shells", "price": 4, "silver_price": 68, "units": 30, "unit_name": "shells", "inventory": {"weight": 850}},
         {"id": 15, "define": "TEST_SLUGS", "cat": "AMMO", "group": "ITEM_GROUP_AMMO", "type": "AMMO", "client_type": "SPECIAL", "name": "Test Slugs", "price": 9, "silver_price": 90, "units": 10, "unit_name": "slugs"},
         {"id": 500, "define": "TEST_HAT", "name": "Test Hat", "price": 5, "silver_price": 50, "inventory": {"weight": 10}}]
        """;

    const string Species = """[{"id": 0, "name": "Test Deer", "define": "TEST_DEER", "short": "deer"}, {"id": 17, "name": "Test Rabbit", "define": "TEST_RABBIT", "short": "rabbit"}]""";

    public readonly string Root = Directory.CreateTempSubdirectory("program").FullName;
    public readonly int Port = FreePort();
    public string Install => Path.Combine(Root, "install");
    public string Data => Path.Combine(Root, "data");
    public string SettingsFile => Path.Combine(Root, "settings.json");

    /// <summary>The settings as written: a test changes it before the first run.</summary>
    public JsonObject Config { get; }

    public ProgramHost(bool offline = false)
    {
        Directory.CreateDirectory(Path.Combine(Install, "game", "archives"));
        File.WriteAllText(Path.Combine(Install, "game", Resurgence.Server.Install.ConnectSample), Sample);
        byte[] items = Encoding.UTF8.GetBytes(Items), species = Encoding.UTF8.GetBytes(Species);
        File.WriteAllBytes(Path.Combine(Install, "game", "archives", "pc0.arc"), [.. items, .. species]);
        using (var w = new BinaryWriter(File.Create(Path.Combine(Install, "game", "archives", "pc0.tab"))))
        {
            w.Write(0x800u);
            w.Write(ArcList.NameHash("item.json")); w.Write(0u); w.Write((uint)items.Length); w.Write(0u);
            w.Write(ArcList.NameHash("species.json")); w.Write((uint)items.Length); w.Write((uint)species.Length); w.Write(0u);
        }
        Config = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))))
        {
            ["install_dir"] = Install, ["data_dir"] = Data, ["mirror_dir"] = Path.Combine(Root, "mirror"),
            ["page_texts_dir"] = Path.Combine(Root, "page-texts"), ["offline_mode"] = offline, ["upload_min_free_bytes"] = 0,
            ["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = Port, ["admin"] = true }),
        };
    }

    public void Dispose() => Fixtures.DeleteDir(Root);

    /// <summary>The player state of this data folder, opened beside whatever runs (a command or a server): what a test uses to make an account the way the sign-in does, or to read what a command stored.</summary>
    public State Open(Facts? facts = null)
    {
        File.WriteAllText(SettingsFile, Config.ToJsonString());
        var loaded = Resurgence.Server.Settings.Load(SettingsFile);
        Directory.CreateDirectory(loaded.DataDir);
        State? state = null;
        Fixtures.ConsoleText(() => state = Replay.LoadState(loaded.Cfg, loaded.DataDir, upkeep: false, facts: facts), mayBeEmpty: true);  // its start-up lines are not the test's output
        return state!;
    }

    public string SampleFile => Path.Combine(Install, "game", Resurgence.Server.Install.ConnectSample);

    /// <summary>An account the way the first sign-in makes it (the Steam step is Steam's): its id, its website cookie and a game token, made on the data folder beside a running server.</summary>
    public (long Id, string Cookie, string Token) SignedIn(string handle, string steam)
    {
        var state = Open();
        var id = state.Store.NextServerId();
        state.CreateAccount(id, handle, steam);
        return (id, state.Store.CreateWebSession(id, TimeSpan.FromDays(1)), state.Store.CreateToken(id, TimeSpan.FromHours(1)));
    }

    /// <summary>The events of one hunted rabbit (species 17, the invented shotgun), shot with this ammunition: the shipped facts permit 14 and 86 on it, not 10. A weight of 1200 scores 1200.</summary>
    public static string[] RabbitKill(int individual, int ammo = 14) =>
    [
        $$"""{"event": 7, "individual": {{individual}}, "species": 17, "gender": 0, "weight_grams": 1200, "texture": 0, "feature": 1200000}""",
        $$"""{"event": 1, "individual": {{individual}}, "distance_cms": 9614, "organ1": 17, "organ2": 8388610, "weapon_id": 257, "ammunition_id": {{ammo}}, "scope_id": 2, "pose": 2, "animal_state": 3, "player_x": -9593, "player_z": 8198}""",
        $$"""{"event": 3, "individual": {{individual}}, "extended_species": 17, "antlers_seed": 4665{{individual}}, "base_texture": "b.dds", "fur_texture": "", "scale": 0.9, "antlers_score_percentage": 0.25, "trophy_integrity": 96731, "harvest_value": 89795, "wound_time": 6123}""",
    ];

    /// <summary>A heartbeat's body.</summary>
    public static byte[] Events(params string[] events) => Encoding.UTF8.GetBytes("{\"events\": [" + string.Join(",", events) + "]}");

    /// <summary>The operator's `catalogue.json` in the data folder with these invented missions, one objective each, titled as the mission is: a community server then has missions, as it has with a real catalogue file.</summary>
    public void WriteMissions(params string[] titles)
    {
        var missions = new JsonArray(titles.Select((t, i) => (JsonNode?)new JsonObject
        {
            ["id"] = i + 1, ["title"] = t, ["dependencies"] = new JsonArray(), ["rewards"] = new JsonArray(new JsonObject { ["text"] = "10 gm$" }),
            ["objectives"] = new JsonArray(new JsonObject { ["id"] = 0, ["title"] = t }),
        }).ToArray());
        var catalogue = Resurgence.Server.Install.Application(Install, Facts.Default, Resurgence.Server.Install.ItemDefinitions(Install));  // what a server without a catalogue file serves
        catalogue["missions"] = missions;
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "catalogue.json"), catalogue.ToJsonString());
    }

    static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>A line sink the server's threads write to while the test reads it.</summary>
    public sealed class Lines : TextWriter
    {
        readonly StringBuilder text = new();
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) { lock (text) text.Append(value); }
        public override void Write(string? value) { lock (text) text.Append(value); }
        public override string ToString() { lock (text) return text.ToString(); }
    }

    sealed class Exit(int code) : Exception { public int Code { get; } = code; }

    /// <summary>The words of the command line plus our settings file; they run through the real entry point, which exits (here: throws) like the process does.</summary>
    static int Invoke(string[] words)
    {
        try { return (int)typeof(Resurgence.Server.Settings).Assembly.EntryPoint!.Invoke(null, [words])!; }
        catch (TargetInvocationException e) when (e.InnerException is Exit exit) { return exit.Code; }
    }

    /// <summary>Console, exits and Scoring's config as they were, whatever the run did to them.</summary>
    static async Task<T> Swapped<T>(Lines stdout, Lines stderr, Func<Task<T>> act, CancellationToken stop = default, string? input = null)
    {
        var (oldOut, oldErr, oldIn, oldExit, oldStop) = (Console.Out, Console.Error, Console.In, CliHooks.Exit, CliHooks.Stop);
        Console.SetOut(stdout);
        Console.SetError(stderr);
        if (input is not null) Console.SetIn(new StringReader(input));
        CliHooks.Exit = code => throw new Exit(code);
        CliHooks.Stop = stop;
        try { return await act(); }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
            Console.SetIn(oldIn);
            (CliHooks.Exit, CliHooks.Stop) = (oldExit, oldStop);
            Fixtures.PinScoring();
        }
    }

    /// <summary>One command: its exit code, what it printed and what it wrote to the error output. `input`: what a prompt reads.</summary>
    public (int Code, string Out, string Err) Run(string[] words, string? input = null)
    {
        File.WriteAllText(SettingsFile, Config.ToJsonString());
        Lines stdout = new(), stderr = new();
        var code = Swapped(stdout, stderr, () => Task.FromResult(Invoke(["--settings", SettingsFile, .. words])), input: input).GetAwaiter().GetResult();
        return (code, stdout.ToString(), stderr.ToString());
    }

    /// <summary>The settings file's own `--settings` word is added; a command that needs none of it (mission-texts) goes through here without.</summary>
    public (int Code, string Out, string Err) RunBare(params string[] words)
    {
        Lines stdout = new(), stderr = new();
        var code = Swapped(stdout, stderr, () => Task.FromResult(Invoke(words))).GetAwaiter().GetResult();
        return (code, stdout.ToString(), stderr.ToString());
    }

    /// <summary>A server started by `serve`, until it is stopped.</summary>
    public sealed class Serving(ProgramHost host, CancellationTokenSource stop, Task<int> run, Lines stdout, HttpClient http) : IAsyncDisposable
    {
        public string Out => stdout.ToString();

        /// <summary>A request to the host the game, the launcher or the website names (the listener is 127.0.0.1 whatever the name).</summary>
        public async Task<(int Status, string Body, HttpResponseMessage Response)> SendAsync(string method, string vhost, string path, IEnumerable<(string, string)>? headers = null, byte[]? body = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), $"http://127.0.0.1:{host.Port}{path}") { Content = new ByteArrayContent(body ?? []) };
            request.Headers.Host = vhost;
            foreach (var (name, value) in headers ?? [])
                if (!request.Headers.TryAddWithoutValidation(name, value))
                    request.Content.Headers.TryAddWithoutValidation(name, value);
            var response = await http.SendAsync(request);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(), response);
        }

        /// <summary>Shut the server down as the operator does and wait for `serve` to return: its exit code.</summary>
        public async Task<int> StopAsync()
        {
            // the start passes run on a task nobody waits for: let them finish (their last line), or they write into the next test's console and hold the database
            for (var waited = 0; waited < 60_000 && !stdout.ToString().Contains("start passes: missions checked", StringComparison.Ordinal) && !stdout.ToString().Contains("start passes: nothing they read changed", StringComparison.Ordinal) && !stdout.ToString().Contains("start passes: stopped", StringComparison.Ordinal); waited += 20)
                await Task.Delay(20);
            await stop.CancelAsync();
            return await run;
        }

        public async ValueTask DisposeAsync()
        {
            if (!run.IsCompleted) await StopAsync();
            http.Dispose();
            stop.Dispose();
        }
    }

    async Task<bool> Listens()
    {
        try { using var probe = new TcpClient(); await probe.ConnectAsync(IPAddress.Loopback, Port); return true; }
        catch (SocketException) { return false; }
    }

    /// <summary>`serve`: started on the listener of the settings; returns once its port accepts connections.</summary>
    public async Task<Serving> ServeAsync()
    {
        File.WriteAllText(SettingsFile, Config.ToJsonString());
        Lines stdout = new(), stderr = new();
        var stop = new CancellationTokenSource();
        var run = Task.Run(() => Swapped(stdout, stderr, () => Task.FromResult(Invoke(["--settings", SettingsFile])), stop.Token));
        for (var waited = 0; !await Listens(); waited += 50)
        {
            if (run.IsCompleted || waited > 60_000) { await stop.CancelAsync(); await run; throw new InvalidOperationException($"serve did not start: {stdout}{stderr}"); }
            await Task.Delay(50);
        }
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        return new Serving(this, stop, run, stdout, http);
    }
}
