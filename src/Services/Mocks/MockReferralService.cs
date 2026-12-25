namespace Resurgence.Services.Mocks;

/// <summary>
/// A fictional referral page kept per circuit (the website) or per run (the launcher). Development states: <c>referral:none</c> (no recruit yet), <c>referral:entered</c> (a code was entered already), <c>referral:closed</c> (the window to enter a code is over), <c>referral:capped</c> (the weekly cap counts only one of the qualified recruits),
/// <c>referral:rewards</c> (every reward is set: gm$, em$ and items; the next level has six items), <c>referral:rewards:first</c> (the same, before any recruit qualified: the next level has one item). Without a state the rewards are not set ("to be announced"), the recruits are at various progress and a code can be entered.
/// The codes of <see cref="EnterAsync"/>: <c>ZZZZZZZZ</c> is unknown, <c>OLDOLD22</c> expired, <c>BANBAN22</c> banned, <c>WAITWAIT</c> is answered with too many tries, one's own code is refused; in the state <c>referral:rewards</c> <c>FRESH222</c> is accepted by a player who owns none of the reward's items (the reward as it is), any other code by one who already owns the rifle scope, which is paid in gm$ instead (its price is in the gm$); without that state any code is accepted.
/// </summary>
public sealed class MockReferralService(string? mock = null) : IReferralService
{
    const string Own = "K7M2QX9P";
    static readonly ReferralQualification Qualification = new(2, 10);
    // items of the mock store (MockStoreService: 1227 downwards), so the pictures are the store's
    static readonly ReferralItem Tent = new(1227, "Heated Tent A", 1);
    static readonly ReferralItem Rifle = new(1226, "Rifle A", 1);
    static ReferralItem Ammo(int count) => new(1225, "Rifle Ammo A", count);
    static readonly ReferralItem Scope = new(1224, "Rifle Scope A", 1);
    static readonly ReferralItem Handgun = new(1223, "Handgun Scope A", 1);
    static readonly ReferralItem Dog = new(1222, "Dog A", 1);
    static readonly ReferralItem Lure = new(1221, "Lure A", 1);
    static readonly ReferralItem Jacket = new(1220, "Jacket A", 1);
    static readonly ReferralItem Upgrade = new(1219, "Upgrade A", 1);
    static readonly ReferralItem Pose = new(1217, "Pose A", 1);
    static readonly ReferralItem Binoculars = new(1216, "Binoculars A", 1);
    static readonly ReferralItem Blind = new(1215, "Blind A", 1);

    // nine items: the welcome reward wraps
    static readonly ReferralReward Welcome = new(0, 250, [Tent, Rifle, Ammo(2), Scope, Handgun, Dog, Lure, Jacket, Upgrade]);
    const long Day = 86400;

    string? entered = mock == "referral:entered" ? "BEAR4TWC" : null;
    string? recruiter = mock == "referral:entered" ? "Moss_Walker" : null;

    static ReferralTier[] Tiers(bool set, int reached) => [.. new (int Recruits, ReferralReward? Reward)[]
    {
        // one, six, three, two and two items: the levels' rows and the news block's strip show every case
        (1, new(2500, 0, [Lure])), (3, new(0, 100, [Rifle, Ammo(4), Scope, Jacket, Binoculars, Blind])), (5, new(0, 0, [Tent, Dog, Pose])), (10, new(10000, 250, [Handgun, Upgrade])), (20, new(25000, 500, [Rifle, Ammo(4)])),
    }.Select(t => new ReferralTier(t.Recruits, set ? t.Reward : null, t.Recruits <= reached))];

    public Task<Referral?> GetAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var none = mock == "referral:none";
        var set = mock is "referral:rewards" or "referral:rewards:first";
        var qualifies = mock != "referral:rewards:first";
        ReferralRecruit[] recruits = none ? [] :
        [
            new("Ranger_Test", 1.75, 8, false, null, false, false),
            new("Elk_Hunter", 1.25, 4, false, null, true, false),
            new("Duck_Caller", 0.5, 9, false, null, false, false),
            new("Fresh_Boots", 0.1, 0, false, null, false, false),
            new("Moss_Walker", 3.5, 25, qualifies, qualifies ? now - 2 * Day : null, true, qualifies && mock != "referral:capped"),
            new("Old_Bear", 2.25, 12, qualifies, qualifies ? now - 5 * Day : null, false, qualifies),
        ];
        var qualified = recruits.Count(r => r.Qualified);
        var counted = recruits.Count(r => r.Paid);
        var canEnter = entered is null && mock != "referral:closed";
        var discord = recruits.Count(r => r.Paid && r.DiscordLinked);  // like the server: linked and counted
        return Task.FromResult<Referral?>(new(Own, $"https://example.com/join/{Own}", canEnter, canEnter ? now + 2 * Day : null, entered, recruiter, Qualification, recruits, qualified, counted, Tiers(set, counted),
            new(discord, [new(1, set ? new(1000, 100, null) : null, discord >= 1), new(3, set ? new(0, 250, [Blind]) : null, discord >= 3)], new(set ? new(0, 150, null) : null, 0)), set ? Welcome : null, new(set ? new(1500, 0, null) : null, 0)));
    }

    public Task<Result<ReferralEntered>> EnterAsync(string code)
    {
        var c = string.Concat(code.Where(char.IsLetterOrDigit)).ToUpperInvariant();
        if (entered is not null) return Task.FromResult(Result<ReferralEntered>.Fail("Referral.Error.already"));
        var error = c switch { Own => "own", "OLDOLD22" => "expired", "BANBAN22" => "banned", "ZZZZZZZZ" or "" => "unknown", "WAITWAIT" => "rate_limited", _ => null };
        if (error is not null) return Task.FromResult(Result<ReferralEntered>.Fail("Referral.Error." + error));
        (entered, recruiter) = (c, "Moss_Walker");
        return Task.FromResult(Result<ReferralEntered>.Success(new("Moss_Walker", mock is not ("referral:rewards" or "referral:rewards:first") ? null : c == "FRESH222" ? Welcome : Welcome with { Gm = 340, Items = [.. Welcome.Items!.Where(i => i != Scope)], Instead = [new(Scope.Id, Scope.Name, 1, 340)] })));
    }
}
