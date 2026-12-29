namespace Resurgence.Services;

/// <summary>The status bar's balances; a days count of null is unknown and its pill is not shown.
/// <paramref name="Score"/> comes with the same read; null is a source that has no score of its own.</summary>
public sealed record Balances(int Ems, int Gms, int? AmmoDays, int? FuelDays, OwnScore? Score = null);

/// <summary>The HunterScore and whose it is (the account's number, which a rename keeps): a kept one is never shown for another account.</summary>
public sealed record OwnScore(long UserId, int HunterScore);

/// <summary>The wallet header: balances and totals spent, shown with two decimals.</summary>
public sealed record WalletSummary(decimal Ems, decimal Gms, decimal EmsSpent, decimal GmsSpent);

/// <summary>A purchase with real money; a gift has a code or the time it was redeemed.</summary>
public sealed record BankPayment(DateTime When, string Type, string Status, string Item, decimal Amount, string Provider, DateTime? Redeemed, string? GiftCode);

/// <summary>A purchase or reward in em$ or gm$ with the balance around it; <see cref="Item"/> may be empty.</summary>
public sealed record WalletEntry(DateTime When, int Amount, int Before, int After, string Item, string Summary);

/// <summary>The membership of the account; <see cref="Expires"/> is null when it never ends.</summary>
public sealed record AccountMembership(string Type, DateTime? Expires);

public interface IWalletService
{
    /// <summary>Rows a list call returns at most; a full list may have more.</summary>
    const int PageSize = 50;

    /// <summary>The balances, or null when they could not be read: an unread wallet is not an empty one.</summary>
    Task<Balances?> BalancesAsync();
    Task<AccountMembership> MembershipAsync();
    /// <summary>The wallet header, or null when the balances could not be read.</summary>
    Task<WalletSummary?> SummaryAsync();
    Task<IReadOnlyList<BankPayment>> BankAsync(int offset);
    Task<IReadOnlyList<WalletEntry>> EntriesAsync(bool gms, int offset);
}
