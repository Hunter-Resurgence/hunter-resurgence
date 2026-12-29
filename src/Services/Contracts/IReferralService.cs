namespace Resurgence.Services;

/// <summary>An item of a referral reward, named by the server from its catalogue.</summary>
public sealed record ReferralItem(int Id, string Name, int Count);

/// <summary>An item the player may not own more of, paid as its store price in gm$ instead (the gm$ are in <see cref="ReferralReward.Gm"/>).</summary>
public sealed record ReferralInstead(int Id, string Name, int Count, int Gm);

/// <summary>What a referral reward gives: gm$, em$ and items; what a payment paid also says the items paid in gm$ instead (<see cref="Instead"/>). The server sends none (null) for a reward the operator has not set yet: "to be announced".</summary>
public sealed record ReferralReward(int Gm, int Em, ReferralItem[]? Items, ReferralInstead[]? Instead = null)
{
    public bool Any => Gm > 0 || Em > 0 || Items is { Length: > 0 };
}

/// <summary>What a recruit has to do for the recruiter to be rewarded: <see cref="Hours"/> played and <see cref="Score"/> HunterScore gained, both counted from the moment the code was entered.</summary>
public sealed record ReferralQualification(double Hours, int Score);

/// <param name="Hours">Played since the code was entered.</param>
/// <param name="Score">HunterScore gained since the code was entered.</param>
/// <param name="QualifiedAt">Unix seconds; null until <see cref="Qualified"/>.</param>
/// <param name="Paid">Qualified and counted for the reward levels (see <see cref="Referral.CountedCount"/>).</param>
public sealed record ReferralRecruit(string Handle, double Hours, int Score, bool Qualified, long? QualifiedAt, bool DiscordLinked, bool Paid);

/// <summary>A milestone: reaching <see cref="Recruits"/> pays <see cref="Reward"/> once (null: to be announced).</summary>
public sealed record ReferralTier(int Recruits, ReferralReward? Reward, bool Reached);

/// <summary>What every further recruit past the last step of a list pays (<see cref="Reward"/>, null: none is set) and how many times the count has gone past it.</summary>
public sealed record ReferralExtra(ReferralReward? Reward, int Reached);

public sealed record ReferralDiscord(int LinkedCount, ReferralTier[] Milestones, ReferralExtra? Extra = null);

/// <summary>The signed-in player's referral page (<see cref="ServerAccountApi.Referral"/>).</summary>
/// <param name="Link">The invitation link, <c>/join/&lt;code&gt;</c> on the website's host.</param>
/// <param name="CanEnter">A code can still be entered; <see cref="EnterUntil"/> (unix seconds) ends the window, null when it cannot.</param>
/// <param name="EnteredCode">The code the player entered and the handle of the recruiter it belongs to; null before.</param>
/// <param name="Recruits">The server's order: not qualified first, closest to qualifying first, then the qualified, newest first.</param>
/// <param name="QualifiedCount">Recruits that qualified.</param>
/// <param name="CountedCount">Qualified recruits counted for the reward levels, which the levels and their bars follow; it can be below <paramref name="QualifiedCount"/>. The server counts at most its weekly cap of them in any 7 days, never one who shared a device with the recruiter when he qualified, and a recruit is not counted at a check while a hold applies to him; one already counted stays counted.</param>
/// <param name="RecruitReward">What a player gets for entering a code (null: to be announced).</param>
/// <param name="ExtraRecruit">The reward of every counted recruit past the last tier (<see cref="Discord"/>'s <c>Extra</c> is the same for the Discord milestones); null from a server that has none.</param>
/// <param name="Stopped">The player's code can no longer be used and recruiting pays him nothing.</param>
public sealed record Referral(string Code, string Link, bool CanEnter, long? EnterUntil, string? EnteredCode, string? Recruiter, ReferralQualification Qualification,
    ReferralRecruit[] Recruits, int QualifiedCount, int CountedCount, ReferralTier[] Tiers, ReferralDiscord Discord, ReferralReward? RecruitReward, ReferralExtra? ExtraRecruit = null, bool Stopped = false);

/// <param name="Recruiter">The handle of the code's owner.</param>
/// <param name="Reward">What the player got at once; null: to be announced.</param>
public sealed record ReferralEntered(string Recruiter, ReferralReward? Reward);

/// <summary>The referral code, the progress of the recruits and entering another player's code (#929).</summary>
public interface IReferralService
{
    /// <summary>The signed-in player's referral page; null signed out or when the server does not answer. Never throws.</summary>
    Task<Referral?> GetAsync();

    /// <summary>Enters <paramref name="code"/> (case, spaces and dashes do not matter). The error is a text key: <c>Referral.Error.</c> and the server's reason <c>unknown</c>, <c>own</c>, <c>already</c>,
    /// <c>expired</c>, <c>banned</c> or <c>closed</c> (the code takes nobody any more); <c>Referral.Error.rate_limited</c> when the server says to wait (429);
    /// <c>Referral.Error.failed</c> for an answer that does not come.</summary>
    Task<Result<ReferralEntered>> EnterAsync(string code);
}
