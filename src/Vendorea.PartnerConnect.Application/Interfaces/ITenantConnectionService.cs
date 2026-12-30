using Vendorea.PartnerConnect.Domain.Entities;

namespace Vendorea.PartnerConnect.Application.Interfaces;

/// <summary>
/// Input for requesting a new tenant-partner connection. Shared by the admin portal flow
/// (PC staff create on a tenant's behalf) and the org-facing API flow (tenant initiates).
/// </summary>
public record RequestConnectionInput(
    int TradingPartnerId,
    string ExternalTenantId,
    string AccountNumber,
    string? ContactFirstName = null,
    string? ContactLastName = null,
    string? SpecialIdentifyingCode = null,
    string? Notes = null,
    Dictionary<string, string>? ConfirmationFields = null,
    /// <summary>The dealer's business name - not the contact's. Optional, so older callers still work.</summary>
    string? BusinessName = null,
    /// <summary>How to reach the contact. Optional, for the same reason.</summary>
    string? ContactEmail = null,

    /// <summary>
    /// The dealer's accounts with this partner, exactly one of them the default.
    /// </summary>
    /// <remarks>
    /// Empty means the caller is on the single-account contract: <see cref="AccountNumber"/> is
    /// used instead and becomes the default. Kept so the two systems can deploy independently.
    /// </remarks>
    IReadOnlyList<RequestConnectionAccountInput>? Accounts = null);

/// <summary>One account on a connection request.</summary>
/// <param name="AccountNumber">The dealer's account number with the partner.</param>
/// <param name="SpecialIdentifyingCode">
/// Partner-specific. For SPR this is also the web-service group code; falls back to the account
/// number when not supplied, so a connection is never born unable to order.
/// </param>
/// <param name="DisplayName">The dealer's own label. "0033822.01" tells an operator nothing.</param>
/// <param name="IsDefault">
/// Whether the partner publishes the price file against this account. Exactly one per request.
/// </param>
public record RequestConnectionAccountInput(
    string AccountNumber,
    string? SpecialIdentifyingCode = null,
    string? DisplayName = null,
    bool IsDefault = false);

/// <summary>Outcome of a connection request.</summary>
public record RequestConnectionResult(
    bool Success,
    string? Error,
    TenantPartnerAccount? Connection,
    /// <summary>Every account created by the request. The default is first.</summary>
    IReadOnlyList<TenantPartnerAccount>? Accounts = null,
    /// <summary>A machine-readable reason, so callers can map to a specific 422.</summary>
    string? ErrorCode = null)
{
    public static RequestConnectionResult Failed(string error, string? errorCode = null)
        => new(false, error, null, null, errorCode);

    public static RequestConnectionResult Succeeded(TenantPartnerAccount connection)
        => new(true, null, connection, new[] { connection });

    public static RequestConnectionResult Succeeded(IReadOnlyList<TenantPartnerAccount> accounts)
        => new(true, null, accounts.FirstOrDefault(a => a.IsDefault) ?? accounts[0], accounts);
}

/// <summary>
/// What reconciling a dealer's account list actually did, itemised so the caller never has to
/// infer it.
/// </summary>
public record RefreshAccountsResult(
    bool Success,
    string? Error,
    string? ErrorCode,
    IReadOnlyList<TenantPartnerAccount> Unchanged,
    IReadOnlyList<TenantPartnerAccount> Disabled,
    IReadOnlyList<TenantPartnerAccount> AddedPending,
    IReadOnlyList<TenantPartnerAccount> Reactivated)
{
    private static readonly TenantPartnerAccount[] None = Array.Empty<TenantPartnerAccount>();

    public static RefreshAccountsResult Failed(string error, string? errorCode = null)
        => new(false, error, errorCode, None, None, None, None);

    public static RefreshAccountsResult Succeeded(
        IReadOnlyList<TenantPartnerAccount> unchanged,
        IReadOnlyList<TenantPartnerAccount> disabled,
        IReadOnlyList<TenantPartnerAccount> addedPending,
        IReadOnlyList<TenantPartnerAccount> reactivated)
        => new(true, null, null, unchanged, disabled, addedPending, reactivated);
}

/// <summary>Why a connection request was refused, for mapping to a specific HTTP error.</summary>
public static class ConnectionRequestErrors
{
    public const string EmptyAccountList = "EMPTY_ACCOUNT_LIST";
    public const string NoDefaultAccount = "NO_DEFAULT_ACCOUNT";
    public const string MultipleDefaultAccounts = "MULTIPLE_DEFAULT_ACCOUNTS";
    public const string DuplicateAccountNumber = "DUPLICATE_ACCOUNT_NUMBER";

    /// <summary>
    /// The submission drops the account the price file is published against without naming a
    /// replacement. Refused rather than silently promoting another, which would change what a
    /// storefront sells at with nobody aware.
    /// </summary>
    public const string DefaultAccountRemoved = "DEFAULT_ACCOUNT_REMOVED";

    /// <summary>No accounts exist for this tenant and partner, so there is nothing to refresh.</summary>
    public const string ConnectionNotFound = "CONNECTION_NOT_FOUND";
}

/// <summary>Result of a cancel/unsubscribe state change, mapping to HTTP outcomes.</summary>
public enum ConnectionChangeStatus
{
    /// <summary>The change was applied (or was already in the requested state — idempotent).</summary>
    Ok,
    /// <summary>No connection exists for the supplied (organization, tenant, partner).</summary>
    NotFound,
    /// <summary>A connection exists but its current state doesn't allow the requested change.</summary>
    InvalidState
}

/// <summary>Outcome of a cancel/unsubscribe operation.</summary>
public record ConnectionChangeResult(ConnectionChangeStatus Status, string? Error, TenantPartnerAccount? Connection)
{
    public static ConnectionChangeResult Ok(TenantPartnerAccount connection) => new(ConnectionChangeStatus.Ok, null, connection);
    public static ConnectionChangeResult NotFound(string error) => new(ConnectionChangeStatus.NotFound, error, null);
    public static ConnectionChangeResult Invalid(string error) => new(ConnectionChangeStatus.InvalidState, error, null);
}

/// <summary>
/// Encapsulates the rules for the tenant-partner connection lifecycle so the admin and org-facing
/// entry points enforce the same validation (org active, partner whitelisted, no duplicate).
/// </summary>
public interface ITenantConnectionService
{
    Task<RequestConnectionResult> RequestConnectionAsync(
        int organizationId, RequestConnectionInput input, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reconciles a dealer's accounts with one partner against the full desired set.
    /// </summary>
    /// <remarks>
    /// Declarative, not incremental: whatever is omitted is disabled. The caller sends the whole
    /// set every time, so a missed message cannot leave the two systems disagreeing, and sending
    /// the same set twice does nothing.
    ///
    /// Removals apply immediately - a dealer disclaiming access they already have is safe.
    /// Additions queue as Pending, because adding an account is a claim to hold it, which is what
    /// connection approval exists to check.
    ///
    /// Accounts are disabled, never deleted: they carry orders and price history, and the schema
    /// refuses to delete them anyway. Re-adding one reactivates the original row so historic
    /// orders still point at it - its id is what the caller sends when placing an order.
    /// </remarks>
    Task<RefreshAccountsResult> RefreshAccountsAsync(
        int organizationId,
        string externalTenantId,
        int tradingPartnerId,
        IReadOnlyList<RequestConnectionAccountInput> accounts,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels a still-<c>Pending</c> connection request on the merchant's behalf. The connection is
    /// identified by the org (from the API key), the merchant's tenant id (stored as ExternalTenantId)
    /// and PartnerConnect's trading-partner id. Idempotent if already cancelled.
    /// </summary>
    Task<ConnectionChangeResult> CancelConnectionAsync(
        int organizationId, string externalTenantId, int tradingPartnerId,
        CancellationToken cancellationToken = default, string? accountNumber = null);

    /// <summary>
    /// Unsubscribes (disables) an <c>Approved</c> connection on the merchant's behalf — orders and
    /// live web services are gated off immediately. Idempotent if already unsubscribed.
    /// </summary>
    Task<ConnectionChangeResult> UnsubscribeConnectionAsync(
        int organizationId, string externalTenantId, int tradingPartnerId,
        CancellationToken cancellationToken = default, string? accountNumber = null);
}
