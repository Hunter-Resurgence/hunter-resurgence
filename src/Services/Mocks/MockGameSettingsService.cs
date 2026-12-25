using Microsoft.Extensions.Logging;

namespace Resurgence.Services.Mocks;

/// <param name="mock">"settings:first" makes the first game start ask for the settings; "settings:vulkan13" shows the Performance renderer's reason of a PC whose graphics driver has Vulkan 1.3 only.</param>
public sealed class MockGameSettingsService(ILogger<MockGameSettingsService> log, string? mock = null) : IGameSettingsService
{
    static readonly Resolution[] Modes = [new(640, 480, 60), new(800, 600, 60), new(1024, 768, 60), new(1280, 720, 60), new(1366, 768, 60), new(1600, 900, 60), new(1920, 1080, 60), new(1920, 1080, 144), new(2560, 1440, 60)];

    GameOptions options = new(DisplayMode.Borderless, false, new(1920, 1080, 60), 2, 0, 0, 0, 0, false, false, true, true, true, 100);
    bool first = mock == "settings:first";

    public Task<GameSettings> ReadAsync() => Task.FromResult(new GameSettings(options, Modes, 8192));

    public Task<RendererProblem?> RendererAsync() => Task.FromResult<RendererProblem?>(mock == "settings:vulkan13" ? new("no Vulkan 1.4 GPU (found: Example Graphics 630 1.3.215; Example GTX 1050 1.1.126)", true) : null);

    public Task<Result> SaveAsync(GameOptions o)
    {
        log.LogInformation("save game settings {Options}", o);
        (options, first) = (o, false);
        return Task.FromResult(Result.Success);
    }

    public Task<bool> FirstStartAsync() => Task.FromResult(first);

    string language = GameLanguages.Default;

    public Task<string> LanguageAsync() => Task.FromResult(language);

    public Task SetLanguageAsync(string code) { language = code; return Task.CompletedTask; }

    string? hostLanguage;

    public Task<string?> HostLanguageAsync() => Task.FromResult(hostLanguage);

    public Task SetHostLanguageAsync(string code) { hostLanguage = code; return Task.CompletedTask; }

    LastStart? lastStart;

    public Task<LastStart?> LastStartAsync() => Task.FromResult(lastStart);

    public Task SetLastStartAsync(LastStart start) { lastStart = start; return Task.CompletedTask; }
}
