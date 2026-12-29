using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.Application.Services;
using Vendorea.PartnerConnect.Contracts.Interfaces;
using Vendorea.PartnerConnect.Domain.Entities;
using Xunit;

namespace Vendorea.PartnerConnect.UnitTests.Services;

/// <summary>
/// Telling Merchant360 about connection changes PartnerConnect makes.
/// </summary>
/// <remarks>
/// Only for changes an operator makes in the admin portal. Merchant360 cannot see those, and
/// without being told it would keep sending orders on an account PartnerConnect now refuses, or
/// wait indefinitely on a decision already taken.
/// </remarks>
public class ConnectionChangeNotifierTests
{
    private readonly Mock<ITradingPartnerRepository> _partners = new();
    private readonly Mock<ITenantPartnerAccountRepository> _accounts = new();
    private readonly Mock<IOutboxService> _outbox = new();
    private readonly ConnectionChangeNotifier _notifier;

    private Merchant360SubscriptionStatusOutboxPayload? _sent;

    public ConnectionChangeNotifierTests()
    {
        _partners.Setup(p => p.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TradingPartner { Id = 1, Code = "SPR", Name = "S.P. Richards" });

        _outbox.Setup(o => o.EnqueueAsync(
                It.IsAny<string>(),
                It.IsAny<Merchant360SubscriptionStatusOutboxPayload>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string _, Merchant360SubscriptionStatusOutboxPayload p, string? _, string? _, int _, CancellationToken _) => _sent = p)
            .ReturnsAsync(Guid.NewGuid());

        // No siblings unless a test says otherwise.
        _accounts.Setup(a => a.GetConnectionsAsync(
                It.IsAny<int?>(), It.IsAny<ConnectionApprovalStatus?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TenantPartnerAccount>());

        _notifier = new ConnectionChangeNotifier(
            _partners.Object, _accounts.Object, _outbox.Object,
            NullLogger<ConnectionChangeNotifier>.Instance);
    }

    private void Siblings(params TenantPartnerAccount[] rows) =>
        _accounts.Setup(a => a.GetConnectionsAsync(
                It.IsAny<int?>(), It.IsAny<ConnectionApprovalStatus?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(rows);

    private static TenantPartnerAccount Account(
        int id = 44, string number = "0033822.02",
        ConnectionApprovalStatus status = ConnectionApprovalStatus.Approved,
        bool isActive = true, int? tenantId = 7, string externalTenantId = "4",
        bool isDefault = false) => new()
    {
        Id = id,
        TenantId = tenantId,
        OrganizationId = 1,
        ExternalTenantId = externalTenantId,
        TradingPartnerId = 1,
        AccountNumber = number,
        DisplayName = "Discount account",
        ApprovalStatus = status,
        IsActive = isActive,
        IsDefault = isDefault
    };

    [Fact]
    public async Task An_approval_carries_the_id_Merchant360_sends_on_orders()
    {
        await _notifier.NotifyAsync(Account(), ConnectionApprovalStatus.Pending, "admin@vendorea.com");

        _sent.Should().NotBeNull();
        // No siblings here, so the set is the one account.
        var account = _sent!.Request.Accounts.Should().ContainSingle().Subject;
        account.PartnerConnectionId.Should().Be(44, "this is what Merchant360 puts on an order");
        account.AccountNumber.Should().Be("0033822.02");
        _sent.Request.PreviousStatus.Should().Be("Pending");
        _sent.Request.NewStatus.Should().Be("Approved");
    }

    [Fact]
    public async Task A_denial_is_notified_even_though_no_tenant_was_created()
    {
        // A denied request never gets a tenant, so the merchant is identified from the account's
        // ExternalTenantId. Reading it from the tenant instead would silently skip exactly the
        // case a dealer is waiting on.
        await _notifier.NotifyAsync(
            Account(status: ConnectionApprovalStatus.Denied, isActive: false, tenantId: null),
            ConnectionApprovalStatus.Pending, "admin@vendorea.com");

        _sent.Should().NotBeNull();
        _sent!.Request.TenantId.Should().Be(4);
        _sent.Request.NewStatus.Should().Be("Denied");
    }

    [Fact]
    public async Task A_deactivation_reports_the_account_as_inactive()
    {
        await _notifier.NotifyAsync(
            Account(isActive: false), ConnectionApprovalStatus.Approved, "admin@vendorea.com");

        _sent!.Request.Accounts.Single().IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task The_whole_account_set_is_carried_not_only_the_changed_one()
    {
        // This asserted the opposite until a live approval on test disproved it. Approving the
        // sub-account 0033822.01 sent Merchant360 a single entry reading isDefault:false, naming
        // no account that WAS default and not mentioning the sibling 0033822.00 at all. Merchant360
        // reads this set declaratively, so that payload says "one account, no default" - wrong on
        // both counts, and it invites them to drop the account the dealer actually prices from.
        var existing = Account(id: 40, number: "0033822.00", isDefault: true);
        Siblings(existing);

        await _notifier.NotifyAsync(Account(), ConnectionApprovalStatus.Pending, null);

        _sent!.Request.Accounts.Should().HaveCount(2);
        _sent.Request.Accounts.Should().ContainSingle(a => a.IsDefault)
            .Which.AccountNumber.Should().Be("0033822.00", "the default must be nameable");
        _sent.Request.AccountNumber.Should().Be("0033822.02", "the changed row is still identified");
    }

    [Fact]
    public async Task Accounts_of_other_partners_and_other_merchants_are_excluded()
    {
        Siblings(
            Account(id: 40, number: "0033822.00", isDefault: true),
            new TenantPartnerAccount
            {
                Id = 41, OrganizationId = 1, ExternalTenantId = "4",
                TradingPartnerId = 2, AccountNumber = "ARLI-1"
            },
            Account(id: 42, number: "9999999.00", externalTenantId: "5"));

        await _notifier.NotifyAsync(Account(), ConnectionApprovalStatus.Pending, null);

        _sent!.Request.Accounts.Select(a => a.AccountNumber)
            .Should().BeEquivalentTo(new[] { "0033822.00", "0033822.02" });
    }

    [Fact]
    public async Task The_changed_rows_new_status_wins_over_a_stale_read()
    {
        // The repository may hand back a copy still carrying the pre-decision status. The
        // caller's instance is the one the operator just changed.
        Siblings(Account(id: 44, number: "0033822.02", status: ConnectionApprovalStatus.Pending));

        await _notifier.NotifyAsync(Account(), ConnectionApprovalStatus.Pending, null);

        _sent!.Request.Accounts.Should().ContainSingle()
            .Which.ApprovalStatus.Should().Be("Approved");
    }

    [Fact]
    public async Task A_denial_still_reports_the_set_even_with_no_tenant()
    {
        // The sibling lookup keys on ExternalTenantId, so it works for a row that never got a
        // tenant. Merchant360 learns the denial without losing sight of the live account.
        Siblings(Account(id: 40, number: "0033822.00", isDefault: true));

        await _notifier.NotifyAsync(
            Account(status: ConnectionApprovalStatus.Denied, isActive: false, tenantId: null),
            ConnectionApprovalStatus.Pending, null);

        _sent!.Request.Accounts.Should().HaveCount(2);
        _sent.Request.Accounts.Should().ContainSingle(a => a.ApprovalStatus == "Denied");
    }

    [Fact]
    public async Task A_non_numeric_merchant_id_is_skipped_rather_than_sent()
    {
        await _notifier.NotifyAsync(
            Account(externalTenantId: "not-a-number"), ConnectionApprovalStatus.Pending, null);

        _sent.Should().BeNull();
    }

    [Fact]
    public async Task A_failure_to_queue_never_fails_the_operator_decision()
    {
        // The decision is already recorded. Throwing here would make an operator repeat an
        // approval that already happened.
        _outbox.Setup(o => o.EnqueueAsync(
                It.IsAny<string>(), It.IsAny<Merchant360SubscriptionStatusOutboxPayload>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("outbox down"));

        var act = async () => await _notifier.NotifyAsync(Account(), ConnectionApprovalStatus.Pending, null);

        await act.Should().NotThrowAsync();
    }
}
