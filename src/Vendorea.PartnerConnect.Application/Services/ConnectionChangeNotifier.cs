using Microsoft.Extensions.Logging;
using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.Contracts.Interfaces;
using Vendorea.PartnerConnect.Domain.Entities;

namespace Vendorea.PartnerConnect.Application.Services;

/// <inheritdoc />
public class ConnectionChangeNotifier : IConnectionChangeNotifier
{
    private readonly ITradingPartnerRepository _partners;
    private readonly IOutboxService _outbox;
    private readonly ILogger<ConnectionChangeNotifier> _logger;

    public ConnectionChangeNotifier(
        ITradingPartnerRepository partners,
        IOutboxService outbox,
        ILogger<ConnectionChangeNotifier> logger)
    {
        _partners = partners;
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
                        Accounts =
                        {
                            new SubscriptionAccountDto
                            {
                                PartnerConnectionId = account.Id,
                                AccountNumber = account.AccountNumber,
                                DisplayName = account.DisplayName,
                                IsDefault = account.IsDefault,
                                IsActive = account.IsActive,
                                ApprovalStatus = account.ApprovalStatus.ToString()
                            }
                        }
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
}
