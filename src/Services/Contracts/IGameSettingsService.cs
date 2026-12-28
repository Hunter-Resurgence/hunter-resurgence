namespace Resurgence.Services;

public sealed record Resolution(int Width, int Height, int Hz);

/// <summary>How the game shows: Borderless (windowed over the whole monitor, without title bar or border; the default), Fullscreen (the game's exclusive full screen) or Windowed.</summary>
public enum DisplayMode { Borderless, Fullscreen, Windowed }

/// <summary>Quality values are the list positions of the dialog: Scene and Shadow 0 Low to 3 Very High, Texture 0 to 2, Msaa 0 Off to 3 8x, Aniso 0 Off to 4 16x. A null switch is not offered by the game's files and is not shown.
/// In Borderless the resolution is the monitor's size. StartWithSteam is the launcher's box "Start the game using Steam",
/// MinimizeLauncher its box "Minimize the launcher while the game runs" (on by default), Dxvk its box "Vulkan renderer (DXVK)" (off by default; #1637). While the game runs on DXVK Msaa is at most <see cref="MaxMsaaWithDxvk"/> (4x; #1679): the dialog does not offer 8x then.
/// PageSize is the launcher's size of the game's in-game pages in percent, one of <see cref="PageSizes"/> (#1972).
/// Every value is given (no defaults): a dialog that saves the options starts from the ones it read (<c>with</c>), so what it does not show keeps its value.</summary>
public sealed record GameOptions(DisplayMode Display, bool Vsync, Resolution Resolution, int Scene, int Texture, int Shadow, int Msaa, int Aniso, bool? ContextualHelp, bool? ExtendedAudio, bool StartWithSteam, bool MinimizeLauncher, bool Dxvk, int PageSize)
{
    /// <summary>The sizes the in-game pages can be drawn at, in percent; 100, the first, is the game's own.</summary>
    public static readonly IReadOnlyList<int> PageSizes = [100, 125, 150];

    /// <summary><paramref name="percent"/> when it is one of <see cref="PageSizes"/>, else 100.</summary>
    public static int PageSizeOr100(int percent) => PageSizes.Contains(percent) ? percent : PageSizes[0];

    /// <summary>The highest Msaa while the game runs on DXVK: 2, 4x. At 8x aiming without a scope over foliage costs about 1.3 ms a frame there (#1679). Measured only for that, on one NVIDIA card: not a general speed-up.</summary>
    public const int MaxMsaaWithDxvk = 2;
}

/// <param name="Resolutions">What the display offers.</param>
/// <param name="VideoMemoryMb">0 when unknown.</param>
/// <param name="Error">Localisation key when the settings cannot be read; the other values are then unusable.</param>
public sealed record GameSettings(GameOptions Options, IReadOnlyList<Resolution> Resolutions, int VideoMemoryMb, string? Error = null);

/// <summary>The Vulkan check's answer when it is no: <paramref name="Why"/> its text (the devices found, with their API versions), <paramref name="DriverTooOld"/> whether the PC has Vulkan but below 1.4, which a graphics driver update may fix.</summary>
public sealed record RendererProblem(string Why, bool DriverTooOld);

/// <summary>The 22 languages the game ships (its localization file), by the code the launcher sends as <c>lang</c> (the server writes the game's own spelling of three of them into the launch URL) and the language's own name; the server accepts the same codes (<c>GameTokens.GameLanguages</c>). None of the game's settings files holds the chosen language: the game takes it from the launch URL and reads it once, at its start.</summary>
public static class GameLanguages
{
    public const string Default = "en_US";

    public static readonly IReadOnlyList<(string Code, string Name)> All =
    [
        ("en_US", "English"), ("de_DE", "Deutsch"), ("es_ES", "Español"), ("et_EE", "Eesti"), ("fr_FR", "Français"), ("hr_HR", "Hrvatski"), ("hu_HU", "Magyar"), ("nl_NL", "Nederlands"),
        ("pl_PL", "Polski"), ("pt_BR", "Português (Brasil)"), ("pt_PT", "Português (Portugal)"), ("ru_RU", "Русский"), ("sv_SE", "Svenska"), ("da_DK", "Dansk"), ("cs_CZ", "Čeština"),
        ("nb_NO", "Norsk (bokmål)"), ("it_IT", "Italiano"), ("fi_FI", "Suomi"), ("tr_TR", "Türkçe"), ("sl_SI", "Slovenščina"), ("ka_KA", "ქართული"), ("ro_RO", "Română"),
    ];

    public static bool Has(string? code) => All.Any(l => l.Code == code);

    /// <summary>The game's language for a language tag of the launcher or the PC ("fr", "pt-BR", "de-AT"): the code of that tag, else the first code of its language ("pt" is Brazilian, "no" and "nn" Norwegian bokmål), else null (the game lacks it).</summary>
    public static string? Match(string? tag)
    {
        var code = (tag ?? "").Replace('-', '_');
        var language = code.Split('_')[0] is "no" or "nn" ? "nb" : code.Split('_')[0];
        return All.Select(l => l.Code).FirstOrDefault(c => c.Equals(code, StringComparison.OrdinalIgnoreCase))
            ?? All.Select(l => l.Code).FirstOrDefault(c => c.StartsWith(language + "_", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary><see cref="Match"/>, else English.</summary>
    public static string For(string? tag) => Match(tag) ?? Default;
}

public interface IGameSettingsService
{
    Task<GameSettings> ReadAsync();
    /// <summary>
    /// Asks the PC whether the Performance renderer can run (#1663): why not, or null when it can (or no check is made). Slow the first time (a child process, 2 s, 10 s on a driver that hangs) and off the caller's thread; the Game settings dialog asks it
    /// only while the renderer's box is ticked, and never reads settings through it.
    /// </summary>
    Task<RendererProblem?> RendererAsync() => Task.FromResult<RendererProblem?>(null);
    /// <summary>Fails while the game runs: it rewrites its files itself.</summary>
    Task<Result> SaveAsync(GameOptions options);
    /// <summary>True until the settings were saved once: the first game start then asks for them.</summary>
    Task<bool> FirstStartAsync();
    /// <summary>The language the game starts in, a code of <see cref="GameLanguages"/>: the player's choice, before one the launcher's language when the game has it, else English.</summary>
    Task<string> LanguageAsync();
    Task SetLanguageAsync(string code);
    /// <summary>The language the host chose last for its games, a code of the launcher's interface languages; null until the host has chosen one (the host form then preselects the launcher's language).</summary>
    Task<string?> HostLanguageAsync();
    Task SetHostLanguageAsync(string code);
    /// <summary>The reserve, start and start time of the last hunt started on this PC (#1658); null until one was started. The launch map opens on them.</summary>
    Task<LastStart?> LastStartAsync();
    Task SetLastStartAsync(LastStart start);
}

/// <summary>The launch map's choices when a hunt started: the reserve's id, the start's id (a lodge or a tent) and the hour the player picked (0 to 23; the list offers 5 to 18). Not checked here: the page ignores what it no longer offers.</summary>
public sealed record LastStart(int Reserve, int Start, int Hour);
