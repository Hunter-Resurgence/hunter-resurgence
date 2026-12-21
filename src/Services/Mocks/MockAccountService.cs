namespace Resurgence.Services.Mocks;

public sealed class MockAccountService : IAccountService
{
    string avatar = "avatar-05";
    public event Action? Changed;

    public Task<Account> AccountAsync() => Task.FromResult(new Account(avatar));

    // 54 pictures, a picture taken in game (the notice sender's picture stands in for it: the one link the mock can draw) and one locked one
    public Task<IReadOnlyList<AvatarChoice>> AvatarsAsync() =>
        Task.FromResult<IReadOnlyList<AvatarChoice>>([.. Enumerable.Range(1, 54).Select(i => new AvatarChoice($"avatar-{i:00}", $"Avatar {i}", false)),
            new("/images/avatars/256/10000000.png", "", false, FromGame: true, Taken: new DateTime(2026, 12, 13, 18, 30, 0, DateTimeKind.Utc)), new("avatar-locked", "Locked Avatar", true, 224)]);

    // what an account that played a while has unlocked; the choice is the visitor's own, as the avatar is
    string? header;
    static readonly HeaderPicture[] headers =
    [
        .. Enumerable.Range(1, 3).Select(i => new HeaderPicture($"species_{i}.png", "Animals")),
        .. Enumerable.Range(1, 2).Select(i => new HeaderPicture($"weapons_{i}.png", "Weapons")),
        .. Enumerable.Range(1, 4).Select(i => new HeaderPicture($"exploration_{i}.png", "Exploration")),
    ];

    public Task<HeaderChoices> HeaderPicturesAsync() => Task.FromResult(new HeaderChoices(header, headers));

    public Task<Result> SetHeaderPictureAsync(string file)
    {
        if (file.Length > 0 && !headers.Any(h => h.File == file)) return Task.FromResult(Result.Fail("Store.Oops"));
        header = file.Length > 0 ? file : null;
        return Task.FromResult(Result.Success);
    }

    public Task<Result> SetAvatarAsync(string id) { avatar = id; Changed?.Invoke(); return Task.FromResult(Result.Success); }

    // the mock session (MockSessionService) is metric: only the call and the change event are the real ones
    public Task<Result> SetImperialAsync(bool imperial) { Changed?.Invoke(); return Task.FromResult(Result.Success); }
    public Task<Result> SetTimeZoneAsync(string zone) { Changed?.Invoke(); return Task.FromResult(Result.Success); }
    public Task<Result> SetDateFormatAsync(string format) { Changed?.Invoke(); return Task.FromResult(Result.Success); }
    public Task<Result> SetTimeFormatAsync(string format) { Changed?.Invoke(); return Task.FromResult(Result.Success); }

    // the visitor's own card, as the avatar is
    HarvestCardSettings card = HarvestCardSettings.Default;
    public Task<HarvestCardSettings> HarvestCardAsync() => Task.FromResult(card);
    public Task<Result> SetHarvestCardAsync(HarvestCardSettings? value) { card = value ?? HarvestCardSettings.Default; return Task.FromResult(Result.Success); }
    bool trophyFeed = true;
    public Task<bool?> TrophyFeedAsync() => Task.FromResult<bool?>(trophyFeed);
    public Task<Result> SetTrophyFeedAsync(bool post) { trophyFeed = post; return Task.FromResult(Result.Success); }

    // the rename control: a name starting with "taken" is in use, anything not 3 to 30 letters, digits, - or _ is invalid; the first rename is free, the next waits 30 days
    string name = "Hunter01";
    string? formerly;
    DateTimeOffset? renamed;

    DateTimeOffset? NextAt => renamed?.AddDays(30);

    public Task<NameChange?> NameChangeAsync() => Task.FromResult<NameChange?>(new(name, 30, NextAt, null, formerly));

    public Task<RenameOutcome> RenameAsync(string handle, bool check)
    {
        handle = handle.Trim();
        var status = !System.Text.RegularExpressions.Regex.IsMatch(handle, @"\A[A-Za-z0-9][A-Za-z0-9_-]{2,29}\z") ? "invalid"
            : handle == name ? "same"
            : handle.StartsWith("taken", StringComparison.OrdinalIgnoreCase) ? "taken"
            : NextAt is { } next && next > DateTimeOffset.UtcNow ? "cooldown" : "ok";
        if (status != "ok") return Task.FromResult(new RenameOutcome(status, status == "cooldown" ? NextAt : null));
        if (check) return Task.FromResult(new RenameOutcome("ok"));
        (formerly, name, renamed) = (name, handle, DateTimeOffset.UtcNow);
        Changed?.Invoke();
        return Task.FromResult(new RenameOutcome("ok", Applied: true, NextAt: NextAt));
    }

    // two bans to lift; the list is the visitor's own, as the avatar is
    readonly List<GameBan> bans = [new("Hunter04", new(2026, 11, 20, 9, 30, 0, DateTimeKind.Utc), "avatar-12"), new("Hunter02", new(2026, 11, 3, 14, 5, 0, DateTimeKind.Utc), "avatar-31")];

    public Task<IReadOnlyList<GameBan>> GameBansAsync() => Task.FromResult<IReadOnlyList<GameBan>>([.. bans]);

    public Task<Result> UnbanAsync(string handle) => Task.FromResult(bans.RemoveAll(b => b.Handle == handle) > 0 ? Result.Success : Result.Fail("Store.Oops"));

    // three sign-ins to end: this browser, the launcher and an older sign-in; the list is the visitor's own, as the bans are
    readonly List<SignedInDevice> devices =
    [
        new("0a1b2c3d4e5f6071", "web", "Firefox 133 \u00b7 Windows", "en", new(2026, 12, 1, 18, 20, 0, DateTimeKind.Utc), new(2026, 12, 12, 21, 5, 0, DateTimeKind.Utc), true),
        new("1b2c3d4e5f607182", "app", "0.61.0", null, new(2026, 11, 20, 9, 30, 0, DateTimeKind.Utc), new(2026, 12, 12, 20, 40, 0, DateTimeKind.Utc), false, Launcher: true),
        new("2c3d4e5f60718293", "", null, null, new(2026, 11, 3, 14, 5, 0, DateTimeKind.Utc), new(2026, 11, 3, 14, 5, 0, DateTimeKind.Utc), false),
    ];

    public Task<IReadOnlyList<SignedInDevice>?> DevicesAsync() => Task.FromResult<IReadOnlyList<SignedInDevice>?>([.. devices]);

    public Task<Result> RevokeDeviceAsync(string id) => Task.FromResult(devices.RemoveAll(d => d.Id == id) > 0 ? Result.Success : Result.Fail("Store.Oops"));

    public Task<Result> SignOutEverywhereAsync()
    {
        devices.Clear();
        return Task.FromResult(Result.Success);
    }

    static RewardItem I(string text, int id) => new(text, id);
    static RewardItem Em(int n) => new($"{n} Em$", null);

    // no recruits yet
    public Task<Recruiting> RecruitingAsync() => Task.FromResult(new Recruiting("https://example.com/signup?ref=Hunter01",
    [
        new("500 Em$", [Em(50)], [I("Scent Spray - 10 Uses", 161)]),
        new("1000 Em$", [Em(100), I("Camp Supplies - 10 Pack", 75)], [I("Scent Spray - 10 Uses", 161)]),
        new("2000 Em$", [Em(200), I("Camp Supplies - 15 Pack", 76)], [I("Scent Spray - 10 Uses", 161), I("Carved Call", 77)]),
        new("3000 Em$", [Em(300), I("Camp Supplies - 50 Pack", 78)], [I("Scent Spray - 10 Uses", 161), I("Deer Caller", 79), I("Tree Stand - Forest Camo", 80)]),
        new("5000 Em$", [Em(500), I("Camp Supplies - 50 Pack x 2", 78)], [I("Scent Spray - 10 Uses", 161), I("Deer Rattle", 81), I("Tree Stand - Forest Camo", 80), I("Rifle - Engraved", 82), I("Hunting Tower - Woodland", 83)]),
    ], []));
}
