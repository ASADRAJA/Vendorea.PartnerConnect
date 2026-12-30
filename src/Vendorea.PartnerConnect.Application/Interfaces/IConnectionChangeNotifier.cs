using Vendorea.PartnerConnect.Domain.Entities;

namespace Vendorea.PartnerConnect.Application.Interfaces;

/// <summary>
/// Tells Merchant360 that a connection PartnerConnect holds has changed.
/// </summary>
/// <remarks>
/// Only for changes <b>PartnerConnect initiates</b> — an operator approving, denying or
/// deactivating an account in the admin portal. Merchant360 has no way to learn about those
/// otherwise, short of polling the connection feed.
///
/// Changes Merchant360 itself initiates through the org API — requesting a connection, refreshing
/// the account set, suspending one — are answered synchronously in the response to that call and
/// are deliberately not notified. Sending a callback for them would deliver the same change twice.
/// </remarks>
public interface IConnectionChangeNotifier
{
    /// <summary>
    /// Queues a notification for one account whose state changed.
    /// </summary>
    /// <remarks>
    /// Never throws. The decision an operator just made must stand whether or not Merchant360 can
    /// be told about it; the message is staged on the outbox and retried from there.
    /// </remarks>
    Task NotifyAsync(
        TenantPartnerAccount account,
        ConnectionApprovalStatus previousStatus,
        string? changedBy,
        CancellationToken cancellationToken = default);
}
