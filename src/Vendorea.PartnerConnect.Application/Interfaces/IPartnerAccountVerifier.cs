namespace Vendorea.PartnerConnect.Application.Interfaces;

/// <summary>What the partner said when asked whether it knows an account number.</summary>
public enum AccountVerificationStatus
{
    /// <summary>The partner recognises the account for this dealer.</summary>
    Verified,

    /// <summary>The partner says it has no such account. The claim is wrong.</summary>
    Rejected,

    /// <summary>
    /// No answer either way — the partner is unreachable, not configured for live checks, or we
    /// have nothing to probe with. Never treated as a pass.
    /// </summary>
    Unavailable
}

/// <param name="Message">
/// The partner's own words where there are any, so an operator reading a held request sees why it
/// was held rather than guessing.
/// </param>
public sealed record AccountVerificationResult(AccountVerificationStatus Status, string? Message)
{
    public static AccountVerificationResult Verified(string? message = null) => new(AccountVerificationStatus.Verified, message);
    public static AccountVerificationResult Rejected(string? message) => new(AccountVerificationStatus.Rejected, message);
    public static AccountVerificationResult Unavailable(string? message = null) => new(AccountVerificationStatus.Unavailable, message);
}

/// <summary>
/// Asks a trading partner whether it recognises an account number a dealer claims to hold.
/// </summary>
/// <remarks>
/// A dealer adding an account number is making a claim, and the account number is what the partner
/// prices and bills against - so getting it wrong means sending the partner orders on an account
/// the dealer does not hold, under Vendorea's integrator agreement rather than the dealer's.
/// An operator cannot check that by eye: the approval screen shows only what the dealer typed.
/// This asks the partner instead.
/// </remarks>
public interface IPartnerAccountVerifier
{
    /// <summary>
    /// Whether the partner recognises <paramref name="accountNumber"/> for this dealer. Returns
    /// <see cref="AccountVerificationStatus.Unavailable"/> rather than throwing when it cannot tell.
    /// </summary>
    Task<AccountVerificationResult> VerifyAsync(
        int organizationId,
        string externalTenantId,
        int tradingPartnerId,
        string accountNumber,
        CancellationToken cancellationToken = default);
}
