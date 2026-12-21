namespace Resurgence.Services.Mocks;

/// <summary>The development website's sign-in pages (no server): the name step by default, suggesting a name; mock "signin:restore" the name step with the old name typed and its error, "signin:taken" the name step after
/// a refused name, "signin:confirm" the step of a launcher that shows a code, "signin:app" the step of an app on this PC, "signin:banned" a banned Steam id, "signin:none" a sign-in that ran out of time.
/// Find knows the old hunter name "OldHunter" (its name is free), and "TakenHunter" (its name is not).</summary>
public sealed class MockSignInService(string? mock = null) : ISignInService
{
    public Task<SignInStep?> PendingAsync() => Task.FromResult<SignInStep?>(mock switch
    {
        "signin:none" => null,
        "signin:confirm" => new("confirm", "mock", Handle: "Hunter01", Code: "AB12-CD34"),
        "signin:app" => new("app", "mock", Handle: "Hunter01"),
        "signin:banned" => new("banned", ""),
        "signin:restore" => new("handle", "mock", Offer: true, Handle: "Hunter01", Old: "NobodyKnown", Error: "unknown"),
        "signin:taken" => new("handle", "mock", Offer: true, Handle: "Hunter01", Error: "taken"),
        _ => new("handle", "mock", Offer: true, Handle: "Big_Hunter"),
    });

    public Task<ArchiveFind> FindAsync(string csrf, string old) => Task.FromResult(old.Trim().ToLowerInvariant() switch
    {
        "oldhunter" => new ArchiveFind("found", new("OldHunter", 1234, 40, 12, 3, true, true, false, true)),
        "takenhunter" => new ArchiveFind("found", new("TakenHunter", 4321, 80, 20, 5, true, true, true, false)),
        _ => new ArchiveFind("notfound"),
    });
}
