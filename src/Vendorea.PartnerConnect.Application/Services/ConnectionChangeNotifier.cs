using Microsoft.Extensions.Logging;
using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.Contracts.Interfaces;
using Vendorea.PartnerConnect.Domain.Entities;

namespace Vendorea.PartnerConnect.Application.Services;

/// <inheritdoc />
public class ConnectionChangeNotifier : IConnectionChangeNotifier
{
    private readonly ITradingPartnerRepository _partners;
    private readonly ITenantPartnerAccountRepository _accounts;
    private readonly IOutboxService _outbox;
    private readonly ILogger<ConnectionChangeNotifier> _logger;

    public ConnectionChangeNotifier(
        ITradingPartnerRepository partners,
        ITenantPartnerAccountRepository accounts,
        IOutboxService outbox,
        ILogger<ConnectionChangeNotifier> logger)
    {
        _partners = partners;
        _accounts = accounts;
        _outbox = outbox;
        _logger = logger;
    }

    public async Task NotifyAsync(
        TenantPartnerAccount account,
        ConnectionApprovalStatus previousStatus,
        string? changedBy,
        CancellationToken cancellationToken = default)
    {
        // The merchant is identified by ExternalTenantId - Merchant360's own id for the dealer,
        // carried on the account itself. Read from there rather than from the tenant because a
        // denied connection never got a tenant, and that is precisely a case worth notifying.
        if (!int.TryParse(account.ExternalTenantId, out var merchantId))
        {
            _logger.LogWarning(
                "Connection {ConnectionId} has no numeric ExternalTenantId; Merchant360 not notified",
                account.Id);
            return;
        }

        try
        {
            var partner = await _partners.GetByIdAsync(account.TradingPartnerId, cancellationToken);
            var accounts = await BuildAccountSetAsync(account, cancellationToken);

            await _outbox.EnqueueAsync(
                Merchant360OutboxMessageTypes.SubscriptionStatus,
                new Merchant360SubscriptionStatusOutboxPayload
                {
                    Request = new SubscriptionStatusChangedDto
                    {
                        TenantId = merchantId,
                        TradingPartnerId = account.TradingPartnerId,
                        TradingPartnerCode = partner?.Code ?? string.Empty,
                        AccountNumber = account.AccountNumber,
                        PreviousStatus = previousStatus.ToString(),
                        NewStatus = account.ApprovalStatus.ToString(),
                        ChangedAt = DateTime.UtcNow,
                        ChangedBy = string.IsNullOrWhiteSpace(changedBy) ? "admin" : changedBy,
                        Accounts = accounts
                    }
                },
                correlationId: account.Id.ToString(),
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            // Swallowed deliberately. An operator's decision is already recorded; failing it
            // because a notification could not be queued would make them repeat it for no reason.
            // Merchant360 reconciles from GET /org/connections if this never lands.
            _logger.LogError(ex,
                "Could not queue the Merchant360 notification for connection {ConnectionId}", account.Id);
        }
    }

    /// <summary>
    /// Every account the merchant holds with this partner, not just the one that changed.
    /// </summary>
    /// <remarks>
    /// Merchant360 reads this set declaratively - it is how they learn which account is the
    /// default. Sending only the changed row would tell them a newly approved sub-account is
    /// "not default" while naming no account that is, and a declarative reader would conclude
    /// the sibling it does not mention has gone away.
    ///
    /// Siblings are matched on ExternalTenantId rather than TenantId because a denied request
    /// never received a tenant, and a denial is precisely a case worth notifying.
    /// </remarks>
    private async Task<List<SubscriptionAccountDto>> BuildAccountSetAsync(
        TenantPartnerAccount account, CancellationToken cancellationToken)
    {
        // The changed row goes in from the caller's instance: its new status is already applied
        // there, which a freshly read copy is not guaranteed to show.
        var set = new List<TenantPartnerAccount> { account };

        if (account.OrganizationId is int organizationId)
        {
            var all = await _accounts.GetConnectionsAsync(organizationId, null, cancellationToken);
            set.AddRange(all.Where(c =>
                c.Id != account.Id
                && c.TradingPartnerId == account.TradingPartnerId
                && string.Equals(c.ExternalTenantId, account.ExternalTenantId, StringComparison.OrdinalIgnoreCase)));
        }

        return set
            .OrderByDescending(c => c.IsDefault)
            .ThenBy(c => c.AccountNumber, StringComparer.OrdinalIgnoreCase)
            .Select(c => new SubscriptionAccountDto
            {
                PartnerConnectionId = c.Id,
                AccountNumber = c.AccountNumber,
                DisplayName = c.DisplayName,
                IsDefault = c.IsDefault,
                IsActive = c.IsActive,
                ApprovalStatus = c.ApprovalStatus.ToString()
            })
            .ToList();
    }
}
