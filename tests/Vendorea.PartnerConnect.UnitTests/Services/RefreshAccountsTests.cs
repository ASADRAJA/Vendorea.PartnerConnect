using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.Application.Services;
using Vendorea.PartnerConnect.Domain.Entities;
using Xunit;

namespace Vendorea.PartnerConnect.UnitTests.Services;

/// <summary>
/// Reconciling a dealer's account list against the full desired set.
/// </summary>
/// <remarks>
/// Declarative, not incremental: anything omitted is disabled. That is the sharp edge — a caller
/// that sent a partial list believing it was a delta would disable everything it left out — so
/// the behaviour is pinned here rather than left to the caller to get right.
/// </remarks>
public class RefreshAccountsTests
{
    private const string ExternalTenantId = "4";
    private const int PartnerId = 1;
    private const int OrgId = 1;

    private readonly Mock<IOrganizationRepository> _orgs = new();
    private readonly Mock<ITenantPartnerAccountRepository> _accounts = new();
    private readonly List<TenantPartnerAccount> _existing = new();
    private readonly TenantConnectionService _service;
    private int _nextId = 100;

    public RefreshAccountsTests()
    {
        _accounts.Setup(a => a.GetConnectionsAsync(OrgId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _existing);
        _accounts.Setup(a => a.AddAsync(It.IsAny<TenantPartnerAccount>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TenantPartnerAccount a, CancellationToken _) => { a.Id = ++_nextId; return a; });

        _service = new TenantConnectionService(
            _orgs.Object, _accounts.Object, NullLogger<TenantConnectionService>.Instance);
    }

    private TenantPartnerAccount Existing(
        int id, string number, bool isDefault = false, bool isActive = true,
        ConnectionApprovalStatus status = ConnectionApprovalStatus.Approved)
    {
        var a = new TenantPartnerAccount
        {
            Id = id,
            TenantId = 7,
            OrganizationId = OrgId,
            ExternalTenantId = ExternalTenantId,
            TradingPartnerId = PartnerId,
            AccountNumber = number,
            IsDefault = isDefault,
            IsActive = isActive,
            ApprovalStatus = status
        };
        _existing.Add(a);
        return a;
    }

    private Task<RefreshAccountsResult> Refresh(params RequestConnectionAccountInput[] accounts) =>
        _service.RefreshAccountsAsync(OrgId, ExternalTenantId, PartnerId, accounts);

    // ---- the reconciliation ----

    [Fact]
    public async Task An_omitted_account_is_disabled()
    {
        Existing(41, "0033822.00", isDefault: true);
        var willCall = Existing(42, "0033822.01");

        var result = await Refresh(new RequestConnectionAccountInput("0033822.00", IsDefault: true));

        result.Success.Should().BeTrue();
        result.Disabled.Should().ContainSingle().Which.Id.Should().Be(42);
        willCall.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task A_disabled_account_is_never_deleted()
    {
        // The rows carry orders and price history, and an order already placed on one still has
        // its acknowledgement, shipment notice and invoice to receive.
        Existing(41, "0033822.00", isDefault: true);
        Existing(42, "0033822.01");

        await Refresh(new RequestConnectionAccountInput("0033822.00", IsDefault: true));

        _existing.Should().HaveCount(2, "disabling is a flag, not a removal");
        _existing.Single(a => a.Id == 42).IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task A_new_account_queues_for_approval()
    {
        // Adding is a claim to hold that account with the partner, which is what approval checks.
        Existing(41, "0033822.00", isDefault: true);

        var result = await Refresh(
            new("0033822.00", IsDefault: true),
            new("0033822.02", DisplayName: "Discount", IsDefault: false));

        result.AddedPending.Should().ContainSingle();
        var added = result.AddedPending[0];
        added.AccountNumber.Should().Be("0033822.02");
        added.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Pending);
        added.IsActive.Should().BeFalse("an addition is not usable until approved");
    }

    [Fact]
    public async Task Re_adding_a_removed_account_reactivates_the_original_row()
    {
        // Its id is what the caller sends when placing an order, and historic orders point at it.
        // A second row would orphan that history — and the unique index would refuse it anyway.
        Existing(41, "0033822.00", isDefault: true);
        var removed = Existing(42, "0033822.01", isActive: false);

        var result = await Refresh(
            new("0033822.00", IsDefault: true),
            new("0033822.01", IsDefault: false));

        result.Reactivated.Should().ContainSingle().Which.Id.Should().Be(42);
        result.AddedPending.Should().BeEmpty("the account already exists");
        removed.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task Resubmitting_an_unchanged_list_does_nothing()
    {
        Existing(41, "0033822.00", isDefault: true);
        Existing(42, "0033822.01");

        var result = await Refresh(
            new("0033822.00", IsDefault: true),
            new("0033822.01", IsDefault: false));

        result.Unchanged.Should().HaveCount(2);
        result.Disabled.Should().BeEmpty();
        result.AddedPending.Should().BeEmpty();
        result.Reactivated.Should().BeEmpty();
    }

    [Fact]
    public async Task The_default_can_be_moved_to_another_account()
    {
        var main = Existing(41, "0033822.00", isDefault: true);
        var other = Existing(42, "0033822.01");

        var result = await Refresh(
            new("0033822.00", IsDefault: false),
            new("0033822.01", IsDefault: true));

        result.Success.Should().BeTrue();
        main.IsDefault.Should().BeFalse();
        other.IsDefault.Should().BeTrue();
    }

    // ---- what must be refused ----

    [Fact]
    public async Task Dropping_the_current_default_is_refused()
    {
        // Silently promoting another account would change what a storefront sells at with nobody
        // aware. The submission is rejected instead.
        Existing(41, "0033822.00", isDefault: true);
        Existing(42, "0033822.01");

        var result = await Refresh(new RequestConnectionAccountInput("0033822.01", IsDefault: true));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ConnectionRequestErrors.DefaultAccountRemoved);
    }

    [Fact]
    public async Task A_rejected_submission_changes_nothing()
    {
        var main = Existing(41, "0033822.00", isDefault: true);
        var other = Existing(42, "0033822.01");

        // Two defaults — invalid.
        var result = await Refresh(
            new("0033822.00", IsDefault: true),
            new("0033822.01", IsDefault: true));

        result.Success.Should().BeFalse();
        main.IsActive.Should().BeTrue();
        other.IsActive.Should().BeTrue();
        _accounts.Verify(a => a.UpdateAsync(It.IsAny<TenantPartnerAccount>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_empty_set_is_refused_rather_than_disabling_everything()
    {
        // The most destructive possible submission, and the one a caller sending a delta by
        // mistake would produce.
        Existing(41, "0033822.00", isDefault: true);

        var result = await Refresh();

        result.ErrorCode.Should().Be(ConnectionRequestErrors.EmptyAccountList);
        _existing[0].IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task A_tenant_with_no_connection_is_not_found()
    {
        var result = await Refresh(new RequestConnectionAccountInput("0033822.00", IsDefault: true));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ConnectionRequestErrors.ConnectionNotFound);
    }

    [Fact]
    public async Task A_repeated_account_number_is_refused()
    {
        Existing(41, "0033822.00", isDefault: true);

        var result = await Refresh(
            new("0033822.00", IsDefault: true),
            new("0033822.00", IsDefault: false));

        result.ErrorCode.Should().Be(ConnectionRequestErrors.DuplicateAccountNumber);
    }

    [Fact]
    public async Task A_pending_addition_does_not_become_the_default()
    {
        // An account nobody has approved cannot be the one a storefront prices from.
        Existing(41, "0033822.00", isDefault: true);

        var result = await Refresh(
            new("0033822.00", IsDefault: true),
            new("0033822.02", IsDefault: false));

        result.AddedPending[0].IsDefault.Should().BeFalse();
        _existing[0].IsDefault.Should().BeTrue();
    }
}
