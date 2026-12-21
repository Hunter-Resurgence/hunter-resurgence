namespace Resurgence.Services;

/// <summary>The sign-in in progress in this browser, as the community server keeps it (<see cref="ServerSessionApi.Pending"/>): the website draws the pages of its steps, the server does the sign-in.</summary>
/// <param name="Step">handle (the first sign-in picks a name), confirm (a launcher shows <paramref name="Code"/>), app (an app on this PC asked) or banned (the Steam id is banned; the ban's reason is the operator's and never sent).</param>
/// <param name="Csrf">The token the step's form posts back; the server refuses a post without it.</param>
/// <param name="Offer">handle: asking for an old profile is offered.</param>
/// <param name="Handle">handle: the name typed last, or the Steam persona the server suggests when it is a free name; at the other steps the account's own name.</param>
/// <param name="Old">handle: the old hunter name typed last.</param>
/// <param name="Error">handle: why the last form was refused (invalid, taken, unknown, limit, old-taken); null without one.</param>
/// <param name="Find">handle: the old profile the last refused form carried, shown again without a new lookup.</param>
public sealed record SignInStep(string Step, string Csrf, bool Offer = false, string Handle = "", string Old = "", string? Error = null, string? Code = null, ArchiveFindJson? Find = null);

public interface ISignInService
{
    /// <summary>The step of this browser's sign-in, or null when it ran out of time, never started or the server does not answer.</summary>
    Task<SignInStep?> PendingAsync();

    /// <summary>The name page's Find: the old profile named <paramref name="old"/> (<see cref="ServerSessionApi.FindOld"/>, with the step's <paramref name="csrf"/> token); status <c>limit</c> after too many tries of the day, <c>unavailable</c> when the sign-in ran out or the server does not answer.</summary>
    Task<ArchiveFind> FindAsync(string csrf, string old);
}
