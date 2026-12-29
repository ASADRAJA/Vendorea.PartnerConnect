using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.Application.Services;
using Vendorea.PartnerConnect.Domain.Entities;
using Xunit;

namespace Vendorea.PartnerConnect.UnitTests.Services;

/// <summary>
/// Cancel / unsubscribe lifecycle on a tenant-partner connection (merchant-initiated via the org API).
/// Connections are keyed by (org, ExternalTenantId, PartnerConnect TradingPartnerId).
/// </summary>
public class TenantConnectionLifecycleTests
{
    private const int OrgId = 7;
    private const string ExternalTenantId = "42";
    private const int TradingPartnerId = 1;

    private readonly Mock<IOrganizationRepository> _orgRepo = new();
    private readonly Mock<ITenantPartnerAccountRepository> _connRepo = new();
    private readonly TenantConnectionService _sut;

    public TenantConnectionLifecycleTests()
        => _sut = new TenantConnectionService(_orgRepo.Object, _connRepo.Object, NullLogger<TenantConnectionService>.Instance);

    private void HasConnections(params TenantPartnerAccount[] connections) =>
        _connRepo.Setup(r => r.GetConnectionsAsync(OrgId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(connections.ToList());

    private static TenantPartnerAccount Conn(
        ConnectionApprovalStatus status, bool isActive,
        int id = 100, string accountNumber = "0033822.00", bool isDefault = false) => new()
    {
        Id = id,
        OrganizationId = OrgId,
        TenantId = 9,
        ExternalTenantId = ExternalTenantId,
        TradingPartnerId = TradingPartnerId,
        AccountNumber = accountNumber,
        ApprovalStatus = status,
        IsActive = isActive,
        IsDefault = isDefault
    };

    [Fact]
    public async Task Cancel_PendingConnection_SetsCancelledAndInactive()
    {
        var conn = Conn(ConnectionApprovalStatus.Pending, isActive: false);
        HasConnections(conn);

        var result = await _sut.CancelConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);

        result.Status.Should().Be(ConnectionChangeStatus.Ok);
        conn.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Cancelled);
        conn.IsActive.Should().BeFalse();
        _connRepo.Verify(r => r.UpdateAsync(conn, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Cancel_NoConnection_ReturnsNotFound()
    {
        HasConnections();
        var result = await _sut.CancelConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);
        result.Status.Should().Be(ConnectionChangeStatus.NotFound);
    }

    [Fact]
    public async Task Cancel_ApprovedConnection_ReturnsInvalidState()
    {
        HasConnections(Conn(ConnectionApprovalStatus.Approved, isActive: true));
        var result = await _sut.CancelConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);
        result.Status.Should().Be(ConnectionChangeStatus.InvalidState);
    }

    [Fact]
    public async Task Cancel_AlreadyCancelled_IsIdempotent()
    {
        HasConnections(Conn(ConnectionApprovalStatus.Cancelled, isActive: false));
        var result = await _sut.CancelConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);
        result.Status.Should().Be(ConnectionChangeStatus.Ok);
        _connRepo.Verify(r => r.UpdateAsync(It.IsAny<TenantPartnerAccount>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Unsubscribe_ApprovedConnection_SetsUnsubscribedAndInactive()
    {
        var conn = Conn(ConnectionApprovalStatus.Approved, isActive: true);
        HasConnections(conn);

        var result = await _sut.UnsubscribeConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);

        result.Status.Should().Be(ConnectionChangeStatus.Ok);
        conn.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Unsubscribed);
        conn.IsActive.Should().BeFalse();
        _connRepo.Verify(r => r.UpdateAsync(conn, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Unsubscribe_PendingConnection_ReturnsInvalidState()
    {
        HasConnections(Conn(ConnectionApprovalStatus.Pending, isActive: false));
        var result = await _sut.UnsubscribeConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);
        result.Status.Should().Be(ConnectionChangeStatus.InvalidState);
    }

    [Fact]
    public async Task Unsubscribe_NoConnection_ReturnsNotFound()
    {
        HasConnections();
        var result = await _sut.UnsubscribeConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);
        result.Status.Should().Be(ConnectionChangeStatus.NotFound);
    }

    [Fact]
    public async Task Cancel_DifferentTenantOrPartner_NotMatched_ReturnsNotFound()
    {
        // A connection exists, but for a different tenant id — must not be cancelled.
        var other = Conn(ConnectionApprovalStatus.Pending, isActive: false);
        other.ExternalTenantId = "999";
        HasConnections(other);

        var result = await _sut.CancelConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);

        result.Status.Should().Be(ConnectionChangeStatus.NotFound);
    }

    // ---- Releasing the default slot (UX_TenantPartnerAccounts_OneDefaultPerPartner) ----

    [Fact]
    public async Task Unsubscribing_the_default_releases_the_default_slot()
    {
        // The unique index is filtered on IsDefault AND TenantId IS NOT NULL and ignores approval
        // status, so an unsubscribed row that keeps IsDefault holds the tenant's only default slot
        // and every later nomination fails on a duplicate key. Proven against real PostgreSQL in
        // DefaultPartnerAccountTests.A_row_out_of_service_must_not_hold_the_default_slot.
        var conn = Conn(ConnectionApprovalStatus.Approved, isActive: true, isDefault: true);
        HasConnections(conn);

        await _sut.UnsubscribeConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);

        conn.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Unsubscribed);
        conn.IsDefault.Should().BeFalse("a row out of service must not reserve the default");
    }

    // ---- Naming the account, rather than acting on whichever row came back first ----

    [Fact]
    public async Task Unsubscribe_refuses_to_guess_between_several_approved_accounts()
    {
        HasConnections(
            Conn(ConnectionApprovalStatus.Approved, true, id: 1, accountNumber: "0033822.00", isDefault: true),
            Conn(ConnectionApprovalStatus.Approved, true, id: 2, accountNumber: "0033822.01"));

        var result = await _sut.UnsubscribeConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);

        result.Status.Should().Be(ConnectionChangeStatus.InvalidState);
        result.Error.Should().Contain("0033822.00").And.Contain("0033822.01",
            "the caller needs to know which accounts it must choose between");
    }

    [Fact]
    public async Task Unsubscribe_acts_on_the_named_account_only()
    {
        var keep = Conn(ConnectionApprovalStatus.Approved, true, id: 1, accountNumber: "0033822.00", isDefault: true);
        var drop = Conn(ConnectionApprovalStatus.Approved, true, id: 2, accountNumber: "0033822.01");
        HasConnections(keep, drop);

        var result = await _sut.UnsubscribeConnectionAsync(
            OrgId, ExternalTenantId, TradingPartnerId, accountNumber: "0033822.01");

        result.Status.Should().Be(ConnectionChangeStatus.Ok);
        drop.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Unsubscribed);
        keep.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Approved, "the sibling is untouched");
        keep.IsDefault.Should().BeTrue();
    }

    [Fact]
    public async Task Unsubscribe_still_works_unnamed_when_there_is_only_one_account()
    {
        // The single-account callers that predate multiple accounts keep working.
        var only = Conn(ConnectionApprovalStatus.Approved, isActive: true);
        HasConnections(only);

        var result = await _sut.UnsubscribeConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);

        result.Status.Should().Be(ConnectionChangeStatus.Ok);
        only.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Unsubscribed);
    }

    [Fact]
    public async Task Unsubscribe_reports_not_found_for_an_account_the_tenant_does_not_hold()
    {
        HasConnections(Conn(ConnectionApprovalStatus.Approved, isActive: true));

        var result = await _sut.UnsubscribeConnectionAsync(
            OrgId, ExternalTenantId, TradingPartnerId, accountNumber: "9999999.99");

        result.Status.Should().Be(ConnectionChangeStatus.NotFound);
    }

    [Fact]
    public async Task Cancel_refuses_to_guess_between_several_pending_requests()
    {
        // A dealer submits several accounts in one request, so several rows are pending at once.
        HasConnections(
            Conn(ConnectionApprovalStatus.Pending, false, id: 1, accountNumber: "0033822.00"),
            Conn(ConnectionApprovalStatus.Pending, false, id: 2, accountNumber: "0033822.01"));

        var result = await _sut.CancelConnectionAsync(OrgId, ExternalTenantId, TradingPartnerId);

        result.Status.Should().Be(ConnectionChangeStatus.InvalidState);
        result.Error.Should().Contain("0033822.01");
    }
}
