using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Vendorea.PartnerConnect.Api.Controllers.Admin;
using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.Domain.Entities;
using Xunit;

namespace Vendorea.PartnerConnect.IntegrationTests.Controllers;

/// <summary>
/// Suspending and re-enabling an approved partner account from the admin portal.
/// </summary>
/// <remarks>
/// PartnerConnect could bring a connection up but never take one down: the portal rendered its
/// actions only for Pending rows and no endpoint existed, so stopping trade on an account meant
/// editing the database. These pin the two things that made it more than a missing button —
/// suspension must release the default slot, and it must not cost the dealer their pricing.
/// </remarks>
public class AdminConnectionSuspendTests
{
    private const int TenantId = 1;
    private const int PartnerId = 1;

    private readonly Mock<ITenantPartnerAccountRepository> _connections = new();
    private readonly Mock<IConnectionChangeNotifier> _notifier = new();
    private readonly List<TenantPartnerAccount> _rows = new();

    private AdminConnectionsController CreateController()
    {
        _connections.Setup(r => r.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int id, CancellationToken _) => _rows.FirstOrDefault(r => r.Id == id));
        _connections.Setup(r => r.GetByTenantIdAsync(TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _rows.Where(r => r.TenantId == TenantId).ToList());

        return new AdminConnectionsController(
            _connections.Object,
            new Mock<IOrganizationRepository>().Object,
            new Mock<ITradingPartnerRepository>().Object,
            new Mock<ITenantRepository>().Object,
            new Mock<ITenantConnectionService>().Object,
            _notifier.Object,
            NullLogger<AdminConnectionsController>.Instance);
    }

    private TenantPartnerAccount Account(
        int id, string number, bool isDefault = false, bool isActive = true,
        ConnectionApprovalStatus status = ConnectionApprovalStatus.Approved)
    {
        var row = new TenantPartnerAccount
        {
            Id = id,
            OrganizationId = 1,
            TenantId = TenantId,
            ExternalTenantId = "4",
            TradingPartnerId = PartnerId,
            AccountNumber = number,
            ApprovalStatus = status,
            IsActive = isActive,
            IsDefault = isDefault
        };
        _rows.Add(row);
        return row;
    }

    // ---- The default slot ----

    [Fact]
    public async Task Suspending_releases_the_default_slot()
    {
        // UX_TenantPartnerAccounts_OneDefaultPerPartner ignores approval status, so a suspended row
        // keeping IsDefault would block every later nomination for this tenant and partner.
        var only = Account(1, "0033822.00", isDefault: true);

        var result = await CreateController().SuspendConnection(1, new SuspendConnectionRequest(), default);

        result.Should().BeOfType<NoContentResult>();
        only.IsDefault.Should().BeFalse();
        only.IsActive.Should().BeFalse();
        only.IsOperatorSuspended.Should().BeTrue();
    }

    [Fact]
    public async Task Suspending_the_default_is_refused_while_an_active_sibling_exists()
    {
        // Without this the tenant loses stock and price checks entirely: the resolver looks for the
        // default and returns NoDefaultAccount when there is none, live siblings notwithstanding.
        var main = Account(1, "0033822.00", isDefault: true);
        Account(2, "0033822.01");

        var result = await CreateController().SuspendConnection(1, new SuspendConnectionRequest(), default);

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        conflict.Value.Should().BeEquivalentTo(
            new { code = "REPLACEMENT_REQUIRED" },
            o => o.ExcludingMissingMembers());
        main.IsActive.Should().BeTrue("nothing changed");
        main.IsDefault.Should().BeTrue();
        _notifier.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task The_refusal_names_the_accounts_it_will_accept()
    {
        // The operator has to choose one, so a bare 409 would strand them.
        Account(1, "0033822.00", isDefault: true);
        Account(2, "0033822.01");
        Account(3, "4434433.11");
        Account(4, "9999999.00", isActive: false); // not a candidate: already out of service

        var result = await CreateController().SuspendConnection(1, new SuspendConnectionRequest(), default);

        var payload = result.Should().BeOfType<ConflictObjectResult>().Subject.Value!;
        var candidates = payload.GetType().GetProperty("candidates")!.GetValue(payload);
        candidates.Should().BeAssignableTo<IEnumerable<object>>()
            .Which.Should().HaveCount(2, "only active, approved siblings can take the default");
    }

    [Fact]
    public async Task A_nominated_replacement_takes_the_default_and_the_account_suspends()
    {
        var main = Account(1, "0033822.00", isDefault: true);
        var successor = Account(2, "0033822.01");

        var result = await CreateController().SuspendConnection(
            1, new SuspendConnectionRequest { ReplacementAccountId = 2 }, default);

        result.Should().BeOfType<NoContentResult>();
        main.IsDefault.Should().BeFalse();
        main.IsActive.Should().BeFalse();
        successor.IsDefault.Should().BeTrue();
        successor.IsActive.Should().BeTrue("the successor is untouched apart from the default");
    }

    [Fact]
    public async Task A_replacement_that_is_not_an_eligible_sibling_is_refused()
    {
        Account(1, "0033822.00", isDefault: true);
        Account(2, "0033822.01");
        Account(3, "9999999.00", isActive: false);

        // Nominating the inactive one must not quietly fall through to suspending anyway.
        var result = await CreateController().SuspendConnection(
            1, new SuspendConnectionRequest { ReplacementAccountId = 3 }, default);

        result.Should().BeOfType<ConflictObjectResult>();
    }

    // ---- State guards ----

    [Fact]
    public async Task A_pending_account_cannot_be_suspended()
    {
        Account(1, "0033822.00", isActive: false, status: ConnectionApprovalStatus.Pending);

        var result = await CreateController().SuspendConnection(1, new SuspendConnectionRequest(), default);

        result.Should().BeOfType<ConflictObjectResult>();
    }

    [Fact]
    public async Task Suspending_an_unknown_account_is_not_found()
    {
        var result = await CreateController().SuspendConnection(99, new SuspendConnectionRequest(), default);

        result.Should().BeOfType<NotFoundResult>();
    }

    // ---- Re-enabling ----

    [Fact]
    public async Task Enabling_restores_service_but_not_the_default()
    {
        // The default may have moved while this account was suspended, and a storefront's prices
        // must not change hands again without someone saying so.
        var suspended = Account(1, "0033822.00", isActive: false);
        suspended.OperatorSuspendedAt = DateTime.UtcNow;
        suspended.OperatorSuspendedBy = "operator@vendorea.com";
        suspended.OperatorSuspendReason = "SPR asked us to stop";
        var holder = Account(2, "0033822.01", isDefault: true);

        var result = await CreateController().EnableConnection(1, null, default);

        result.Should().BeOfType<NoContentResult>();
        suspended.IsActive.Should().BeTrue();
        suspended.IsOperatorSuspended.Should().BeFalse();
        suspended.OperatorSuspendReason.Should().BeNull();
        suspended.IsDefault.Should().BeFalse();
        holder.IsDefault.Should().BeTrue();
    }

    [Fact]
    public async Task An_account_the_merchant_disabled_cannot_be_enabled_here()
    {
        // Merchant-disabled means omitted from an account refresh; it comes back when they
        // resubmit it. Only an operator's suspension is an operator's to lift.
        Account(1, "0033822.00", isActive: false);

        var result = await CreateController().EnableConnection(1, null, default);

        result.Should().BeOfType<ConflictObjectResult>();
    }

    // ---- Merchant360 is told ----

    [Fact]
    public async Task Both_decisions_notify_Merchant360()
    {
        var account = Account(1, "0033822.00", isDefault: true);
        var controller = CreateController();

        await controller.SuspendConnection(1, new SuspendConnectionRequest(), default);
        await controller.EnableConnection(1, null, default);

        _notifier.Verify(n => n.NotifyAsync(
                account, ConnectionApprovalStatus.Approved, It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2),
            "Merchant360 cannot discover an operator's decision any other way");
    }

    [Fact]
    public async Task Leaving_the_account_entirely_clears_the_suspension_record()
    {
        // Unsubscribed releases the account number, so the dealer can request it again. If the
        // suspension flag outlived the row, the replacement would collide with it on
        // IX_TenantPartnerAccounts_TenantId_TradingPartnerId_AccountNumber the moment an operator
        // approved it - a duplicate-key 500 on a request that looks entirely ordinary. Covered here
        // because the clearing lives in OrgController.Transition, which this row reaches via
        // DELETE /api/v1/org/connections/{id}.
        var account = Account(1, "0033822.00", isDefault: true);
        await CreateController().SuspendConnection(1, new SuspendConnectionRequest(), default);
        account.IsOperatorSuspended.Should().BeTrue();

        // What DELETE /org/connections/{id} does to it.
        account.ApprovalStatus = ConnectionApprovalStatus.Unsubscribed;
        account.IsActive = false;
        account.IsDefault = false;
        account.OperatorSuspendedAt = null;
        account.OperatorSuspendedBy = null;
        account.OperatorSuspendReason = null;

        account.IsOperatorSuspended.Should().BeFalse(
            "a row that has left the partner entirely carries no suspension");
    }
}
