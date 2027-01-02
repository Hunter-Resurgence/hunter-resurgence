using System.Text.Json;
using System.Text.Json.Serialization;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>The player's choices in %APPDATA%\hunter-resurgence\launcher.json (the staging profile's: <c>hunter-resurgence-staging</c>, <see cref="LauncherProfile"/>). A missing or damaged file means the defaults.</summary>
public sealed class Prefs
{
    static readonly JsonSerializerOptions J = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };

    public static string DefaultPath => LauncherProfile.Current.PrefsPath;

    /// <summary>Language code (en, fr, de, es, pt-BR, ru); empty until the player chooses, then the Windows display language is used.</summary>
    public string Language { get; set; } = "";
    /// <summary>Install folder chosen by hand; wins over detection while the client is found in it.</summary>
    public string? GameFolder { get; set; }
    /// <summary>The Game settings' "Start the game using Steam" box: unchecked, every start goes without Steam (no <c>/steam</c>, Steam is neither started nor waited for).</summary>
    public bool StartWithSteam { get; set; } = true;
    /// <summary>The Game settings' "Minimize the launcher while the game runs" box (#1271): a start that runs minimizes the launcher window and the game's closing brings it back, so the game has the GPU to itself. Unchecked, the window stays as it is.</summary>
    public bool MinimizeWhileRunning { get; set; } = true;
    /// <summary>The Game settings' "Vulkan renderer (DXVK)" box (#1637): off by default until smoothness in motion and other graphics cards are tested; checked, the game runs on DXVK when the PC can (<see cref="Launcher.Dxvk"/>). Turned off by the player, or by the launcher after a start that closed (<see cref="DxvkFallback"/>).
    /// Saved as <c>dxvk_opt_in</c>: 0.62.0 saved <c>dxvk</c> as true for every player who saved a setting, so that old key is ignored.</summary>
    [JsonPropertyName("dxvk_opt_in")]
    public bool Dxvk { get; set; }
    /// <summary>Why the launcher turned <see cref="Dxvk"/> off by itself: the exit of the start that closed while DXVK was on. Cleared when the player checks the box again; null: the player's own choice.</summary>
    public string? DxvkFallback { get; set; }
    /// <summary>A game's graphics card was lost on <see cref="Dxvk"/> (<see cref="Launcher.Dxvk.CardLost"/>): <c>closed</c> when the launcher closed the frozen game, <c>froze</c> when it ended otherwise. The next start offers to turn the renderer off, and the answer clears this.</summary>
    public string? CardLost { get; set; }
    /// <summary>The files the launcher wrote into the game folder for DXVK, by SHA-256 (<see cref="Launcher.Dxvk"/>): only a file that still matches is removed. Null: none written.</summary>
    public DxvkWritten? DxvkWritten { get; set; }
    /// <summary>The extra files of the game folder the player chose "Don't ask again" for at Play (#1342): <see cref="GameFolderMods.Key"/>; the same names with other sizes ask again. Null: none.</summary>
    public string? ModsIgnored { get; set; }
    /// <summary>The player's last answer to the "Extra files" dialog, a line for the problem report: when, what and which files. Null: never asked.</summary>
    public string? ModsAnswer { get; set; }
    /// <summary>The public name the server announced last for direct starts (<c>direct_host</c> of <c>GET /stats/game</c>); null: direct starts are off, or were never announced (the game then does not start). Used when the server does not answer.</summary>
    public string? DirectHost { get; set; }
    /// <summary>The server's remote switch of a direct start's decompression patch (applied by hr_core, docs/hr-core.md) as it was last read: false when <c>GET /stats/game</c> answered <c>"compression": false</c>, true when the field was missing. Used when the server does not answer.</summary>
    public bool Compression { get; set; } = true;
    /// <summary>The Game settings were saved once: the first game start no longer asks for them.</summary>
    public bool GameSettingsSaved { get; set; }
    /// <summary>The game's language (a code of <see cref="GameLanguages"/>, sent as the launch's <c>lang</c>); null until the player chooses or switches the launcher's language to one the game has (<see cref="LauncherLanguageSwitcher"/>), then the launcher's language when the game has it (<see cref="GameSettingsService.LanguageAsync"/>).</summary>
    public string? GameLanguage { get; set; }
    /// <summary>The language the player chose last for the games it hosts, a launcher language code (<c>fr</c>, <c>pt-BR</c>; <see cref="Resurgence.Ui.Languages"/>); null until it has chosen one (the host form then preselects the launcher's language).</summary>
    public string? HostLanguage { get; set; }
    int pageSize = 100;
    /// <summary>The Game settings' size of the in-game pages in percent (#1972): one of <see cref="Resurgence.Services.GameOptions.PageSizes"/>, any other stored value reads as 100.</summary>
    public int PageSize { get => Resurgence.Services.GameOptions.PageSizeOr100(pageSize); set => pageSize = value; }
    /// <summary>The reserve, start and start time of the last hunt started (#1658), shared by the single-player and the multiplayer launch map; null until one was started.</summary>
    public LastStart? LastStart { get; set; }
    /// <summary>The Game settings' display mode as stored (<c>borderless</c>, <c>fullscreen</c>, <c>windowed</c>): text, so a value this launcher does not know reads as no choice instead of damaging the whole file.</summary>
    [JsonPropertyName("display_mode")] public string? DisplayModeText { get; set; }
    /// <summary>The Game settings' display mode; null until chosen or until the first start (<see cref="GameSettingsService.Mode"/>). The game's own file only knows fullscreen on or off.</summary>
    [JsonIgnore]
    public DisplayMode? DisplayMode
    {
        get => Enum.TryParse<DisplayMode>(DisplayModeText, true, out var m) && Enum.IsDefined(m) ? m : null;
        set => DisplayModeText = value?.ToString().ToLowerInvariant();
    }
    /// <summary>The launch option line the launcher wrote into Steam, and what was there before (null: nothing). The uninstall puts it back only while the line is still there.</summary>
    public string? SteamOptionSet { get; set; }
    public string? SteamOptionBefore { get; set; }
    /// <summary>The localconfig.vdf that was written: the uninstall restores in that file, whoever is signed in to Steam then.</summary>
    public string? SteamOptionFile { get; set; }
    /// <summary>When the Steam dialog last opened by itself (at most once a day) and whether the player said "don't ask again".</summary>
    public DateTimeOffset? SteamOptionAsked { get; set; }
    public bool SteamOptionNever { get; set; }
    /// <summary>Problem reports: "unset" (never asked), "auto" (sent by itself after a failed start) or "ask" (only offered).</summary>
    public string ReportConsent { get; set; } = "unset";
    /// <summary>The version of the consent texts the player answered (<see cref="ReportTextVersion"/>); 0: the text before it named the dump of a hung game.</summary>
    public int ReportText { get; set; }
    /// <summary>The player keeps automatic reports, without the dump of a hung game. Ticking automatic reports again keeps it: no control brings the dump back; only a raised <see cref="ReportTextVersion"/> asks a player with automatic reports again.</summary>
    public bool ReportWithoutDump { get; set; }
    /// <summary>The consent texts as they are now: raise it when what an automatic report takes grows, and the players who agreed to less are asked again.</summary>
    internal const int ReportTextVersion = 1;
    /// <summary>Where the launcher window was when it last closed (its normal size, and whether it was maximized); null: centred at the default size.</summary>
    public WindowPlace? Window { get; set; }
    /// <summary>The launcher's browser starts without hardware acceleration (<see cref="WebViewStart.NoGpuArgument"/>): set when the player accepts the restart that is offered after a start that failed or a page that did not load (<see cref="WebViewStart"/>). Nothing clears it but the player editing launcher.json.</summary>
    public bool DisableGpu { get; set; }
    /// <summary>#1710: per display, its own gamma ramp and the one the launcher installed, kept while the launcher has the game's ramp applied (<see cref="Gamma"/>); put back at the next launcher start when the launcher ended without doing it. Null: nothing applied.</summary>
    public List<GammaSaved?>? GammaOriginals { get; set; }
    /// <summary>The removal of the old connection setup (<see cref="LegacyCleanup"/>): whether it has run, what was removed and what stayed; null: never run.</summary>
    public OldSetupCleanup? OldSetupCleanup { get; set; }
    /// <summary>The closed part's file that failed last (<see cref="ClosedPart"/>): after a crash or a hang that launcher version does not load it again, after another failure not before the next day.</summary>
    public ClosedFailure? ClosedFailed { get; set; }
    /// <summary>The launcher version and UTC day <see cref="ClosedPart"/> last tried to fetch its file again: once a day.</summary>
    public string? ClosedFetched { get; set; }
    /// <summary>The launcher version and UTC day of the last report of how the closed part did that the server counted: one a day.</summary>
    public string? ClosedReported { get; set; }
    /// <summary>A support tool (docs/launcher.md#skip_patches): start-up patches of the game that the next starts leave out, by name (<see cref="PatchSkips"/>). Only the player edits it: the launcher reads it at each game start and a save keeps what the file holds (<see cref="Save"/>).</summary>
    [JsonConverter(typeof(NameList))]
    public string[] SkipPatches { get; set; } = [];

    /// <summary>This object with <see cref="SkipPatches"/> as <paramref name="saved"/> (the file, read now) has it: the player may have edited it while the launcher runs.</summary>
    public Prefs WithSkipPatchesOf(Prefs saved)
    {
        SkipPatches = saved.SkipPatches;
        return this;
    }

    /// <summary>A list of names typed by hand: anything that is no list of texts reads as what it holds of them, so a slip in it does not turn the whole file into the defaults.</summary>
    sealed class NameList : JsonConverter<string[]>
    {
        public override bool HandleNull => true;

        public override string[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var value = JsonDocument.ParseValue(ref reader);
            var root = value.RootElement;
            // a value that is no name stays as its JSON text, so that the start logs it as unknown
            static string Name(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText();
            return root.ValueKind switch
            {
                JsonValueKind.Null => [],
                JsonValueKind.Array => [.. root.EnumerateArray().Select(Name)],
                _ => [Name(root)],
            };
        }

        public override void Write(Utf8JsonWriter writer, string[] value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var name in value) writer.WriteStringValue(name);
            writer.WriteEndArray();
        }
    }

    public static Prefs Load(string path)
    {
        try { return Read(path) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    /// <summary>The file as it is: null when there is none; throws when it cannot be read or is not a settings object (<see cref="Load"/> turns that into the defaults). The problem report uses it to tell "no launcher.json" from "unreadable".</summary>
    public static Prefs? Read(string path)
    {
        try { return JsonSerializer.Deserialize<Prefs>(FileSwap.ReadAll(path), J) ?? throw new JsonException("no settings object"); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    static readonly object SaveLock = new();

    /// <summary>One save at a time (serializing and replacing): saves come from the page, the game's watch and the gamma keeper, and <see cref="FileSwap.Replace"/> writes every save through the same <c>.part</c> file.</summary>
    public void Save(string path)
    {
        lock (SaveLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // the launcher never changes the list: an edit the player made while it runs stays
            try { if (Read(path) is { } saved) SkipPatches = saved.SkipPatches; }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { } // a damaged file is replaced, as before
            FileSwap.Replace(path, JsonSerializer.SerializeToUtf8Bytes(this, J));
        }
    }
}

/// <summary>A closed part's file (by its SHA-256) that failed for a launcher version, how and on which UTC day; no day in a file an older launcher wrote. <paramref name="Crashed"/> is when it last crashed or hung the game, or was last tried after that; <paramref name="Again"/> that it did so a second time.</summary>
public sealed record ClosedFailure(string Version, string Sha256, string Why, string? Day = null, DateTimeOffset? Crashed = null, bool Again = false);

/// <summary>The launcher window's normal bounds in WPF units, and whether it was maximized.</summary>
public sealed record WindowPlace(double Left, double Top, double Width, double Height, bool Maximized)
{
    /// <summary>A real size, and at least 100 x 50 units of the window's top (its title bar) on the screen: a damaged value or a monitor that is gone never hides the launcher or stops it from starting.</summary>
    public bool OnScreen(System.Windows.Rect screen) =>
        double.IsFinite(Left + Top + Width + Height) && Width > 0 && Height > 0
        && Math.Min(Left + Width, screen.Right) - Math.Max(Left, screen.Left) >= 100 && Math.Min(Top + 50, screen.Bottom) - Math.Max(Top, screen.Top) >= 50;
}
