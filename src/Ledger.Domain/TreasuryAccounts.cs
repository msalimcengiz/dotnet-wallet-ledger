namespace Ledger.Domain;

/// <summary>
/// One system account per currency. Deposits are transfers out of it, so its (negative) balance
/// is the total money ever put into the system and the whole ledger always sums to zero.
/// </summary>
public static class TreasuryAccounts
{
    public const string OwnerId = "system";

    public static readonly IReadOnlyDictionary<string, Guid> ByCurrency = new Dictionary<string, Guid>
    {
        ["TRY"] = Guid.Parse("00000000-0000-7000-8000-000000000949"),
        ["USD"] = Guid.Parse("00000000-0000-7000-8000-000000000840"),
        ["EUR"] = Guid.Parse("00000000-0000-7000-8000-000000000978"),
    };
}
