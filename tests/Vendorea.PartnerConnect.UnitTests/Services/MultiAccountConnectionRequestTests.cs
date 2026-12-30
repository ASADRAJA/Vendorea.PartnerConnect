using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.Application.Services;
using Vendorea.PartnerConnect.Domain.Entities;
using Xunit;

namespace Vendorea.PartnerConnect.UnitTests.Services;

/// <summary>
/// Registering a dealer's several accounts with one partner in a single request.
/// </summary>
/// <remarks>
/// A dealer holds more than one account with S.P. Richards — 0033822.00, .01, .02, sometimes a
/// separate group such as 4434433.11. The partner publishes the price file against one of them,
/// and orders may be placed against any. The request now carries the set and nominates which is
/// the default.
/// </remarks>
public class MultiAccountConnectionRequestTests
{
    private const string ExternalTenantId = "4";
    private const int PartnerId = 1;
    private const int OrgId = 1;

    private readonly Mock<IOrganizationRepository> _orgs = new();
    private readonly Mock<IPartnerAccountVerifier> _verifier = new();
    private readonly Mock<ITenantPartnerAccountRepository> _accounts = new();
    private readonly List<TenantPartnerAccount> _existing = new();
    private readonly List<TenantPartnerAccount> _added = new();
    private readonly TenantConnectionService _service;

    public MultiAccountConnectionRequestTests()
    {
        _orgs.Setup(o => o.GetByIdWithPartnersAsync(OrgId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Organization
            {
                Id = OrgId,
                Code = "VENDOREA",
                Name = "Vendorea",
                Status = OrganizationStatus.Active,
                Partners = new List<OrganizationPartner> { new() { TradingPartnerId = PartnerId } }
            });

        _accounts.Setup(a => a.GetConnectionsAsync(OrgId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _existing);

        var nextId = 40;
        _accounts.Setup(a => a.AddAsync(It.IsAny<TenantPartnerAccount>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TenantPartnerAccount a, CancellationToken _) =>
            {
                a.Id = ++nextId;
                _added.Add(a);
                return a;
            });

        // Unless a test says otherwise the partner cannot be reached, which must never auto-approve.
        _verifier.Setup(v => v.VerifyAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AccountVerificationResult.Unavailable("not reachable in tests"));

        _service = new TenantConnectionService(
            _orgs.Object, _accounts.Object, NullLogger<TenantConnectionService>.Instance,
            _verifier.Object);
    }

    private static RequestConnectionInput Request(params RequestConnectionAccountInput[] accounts) =>
        new(PartnerId, ExternalTenantId, AccountNumber: string.Empty, Accounts: accounts);

    // ---- the shape this change exists for ----

    [Fact]
    public async Task Several_accounts_are_registered_from_one_request()
    {
        var result = await _service.RequestConnectionAsync(OrgId, Request(
            new("0033822.00", DisplayName: "Main account", IsDefault: true),
            new("0033822.01", DisplayName: "Will call", IsDefault: false),
            new("4434433.11", DisplayName: "Contract pricing", IsDefault: false)));

        result.Success.Should().BeTrue();
        result.Accounts.Should().HaveCount(3);
        _added.Select(a => a.AccountNumber)
            .Should().BeEquivalentTo("0033822.00", "0033822.01", "4434433.11");
    }

    [Fact]
    public async Task The_nominated_default_is_carried_on_the_pending_row()
    {
        // The nomination has to survive until approval, or whichever row an admin approved first
        // would become the account the dealer's prices come from. Pending rows sit outside the
        // unique index, which is filtered on "TenantId IS NOT NULL", so this cannot collide.
        await _service.RequestConnectionAsync(OrgId, Request(
            new("0033822.00", IsDefault: false),
            new("0033822.01", IsDefault: true)));

        _added.Single(a => a.AccountNumber == "0033822.01").IsDefault.Should().BeTrue();
        _added.Single(a => a.AccountNumber == "0033822.00").IsDefault.Should().BeFalse();
    }

    [Fact]
    public async Task The_default_leads_the_returned_list()
    {
        var result = await _service.RequestConnectionAsync(OrgId, Request(
            new("0033822.01", IsDefault: false),
            new("0033822.00", IsDefault: true)));

        result.Accounts![0].AccountNumber.Should().Be("0033822.00");
    }

    [Fact]
    public async Task Each_account_keeps_its_own_label_and_group_code()
    {
        await _service.RequestConnectionAsync(OrgId, Request(
            new("0033822.00", SpecialIdentifyingCode: "GRP-1", DisplayName: "Main", IsDefault: true),
            new("0033822.01", SpecialIdentifyingCode: null, DisplayName: "Will call", IsDefault: false)));

        var willCall = _added.Single(a => a.AccountNumber == "0033822.01");
        willCall.DisplayName.Should().Be("Will call");
        // Falls back to the account number so a connection is never born unable to order.
        willCall.SpecialIdentifyingCode.Should().Be("0033822.01");
        _added.Single(a => a.AccountNumber == "0033822.00").SpecialIdentifyingCode.Should().Be("GRP-1");
    }

    // ---- validation ----

    [Fact]
    public async Task A_request_with_no_default_is_refused()
    {
        var result = await _service.RequestConnectionAsync(OrgId, Request(
            new("0033822.00", IsDefault: false),
            new("0033822.01", IsDefault: false)));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ConnectionRequestErrors.NoDefaultAccount);
        _added.Should().BeEmpty("a rejected submission applies none of itself");
    }

    [Fact]
    public async Task A_request_with_two_defaults_is_refused()
    {
        var result = await _service.RequestConnectionAsync(OrgId, Request(
            new("0033822.00", IsDefault: true),
            new("0033822.01", IsDefault: true)));

        result.ErrorCode.Should().Be(ConnectionRequestErrors.MultipleDefaultAccounts);
        _added.Should().BeEmpty();
    }

    [Fact]
    public async Task A_repeated_account_number_is_refused()
    {
        var result = await _service.RequestConnectionAsync(OrgId, Request(
            new("0033822.00", IsDefault: true),
            new("0033822.00", IsDefault: false)));

        result.ErrorCode.Should().Be(ConnectionRequestErrors.DuplicateAccountNumber);
        _added.Should().BeEmpty();
    }

    [Fact]
    public async Task An_empty_list_is_refused()
    {
        var result = await _service.RequestConnectionAsync(OrgId, Request());

        result.ErrorCode.Should().Be(ConnectionRequestErrors.EmptyAccountList);
    }

    [Fact]
    public async Task An_account_the_dealer_already_has_is_refused()
    {
        _existing.Add(new TenantPartnerAccount
        {
            Id = 1, OrganizationId = OrgId, ExternalTenantId = ExternalTenantId,
            TradingPartnerId = PartnerId, AccountNumber = "0033822.00",
            ApprovalStatus = ConnectionApprovalStatus.Approved
        });

        var result = await _service.RequestConnectionAsync(OrgId, Request(
            new RequestConnectionAccountInput("0033822.00", IsDefault: true)));

        result.ErrorCode.Should().Be(ConnectionRequestErrors.DuplicateAccountNumber);
    }

    [Fact]
    public async Task A_second_account_for_a_dealer_who_already_has_one_is_allowed()
    {
        // The old rule refused any second connection for a tenant and partner outright, which is
        // exactly what a dealer with several accounts needs to do.
        _existing.Add(new TenantPartnerAccount
        {
            Id = 1, OrganizationId = OrgId, ExternalTenantId = ExternalTenantId,
            TradingPartnerId = PartnerId, AccountNumber = "0033822.00",
            ApprovalStatus = ConnectionApprovalStatus.Approved
        });

        var result = await _service.RequestConnectionAsync(OrgId, Request(
            new RequestConnectionAccountInput("0033822.01", IsDefault: true)));

        result.Success.Should().BeTrue();
        _added.Should().ContainSingle().Which.AccountNumber.Should().Be("0033822.01");
    }

    // ---- the older contract ----

    [Fact]
    public async Task A_single_account_request_still_works_and_is_the_default()
    {
        // Callers that have not moved to the list keep working, so the two systems deploy
        // independently. One account is the default by definition.
        var result = await _service.RequestConnectionAsync(
            OrgId, new RequestConnectionInput(PartnerId, ExternalTenantId, "0033822.00"));

        result.Success.Should().BeTrue();
        _added.Should().ContainSingle();
        _added[0].AccountNumber.Should().Be("0033822.00");
        _added[0].IsDefault.Should().BeTrue();
    }

    [Fact]
    public async Task A_request_with_neither_shape_is_refused()
    {
        var result = await _service.RequestConnectionAsync(
            OrgId, new RequestConnectionInput(PartnerId, ExternalTenantId, AccountNumber: ""));

        result.ErrorCode.Should().Be(ConnectionRequestErrors.EmptyAccountList);
    }

    // ---- Reviving an account the dealer previously switched off ----

    private TenantPartnerAccount Existing(
        string accountNumber, ConnectionApprovalStatus status, bool isActive = false, int id = 10)
    {
        var row = new TenantPartnerAccount
        {
            Id = id,
            OrganizationId = OrgId,
            TenantId = 1,
            ExternalTenantId = ExternalTenantId,
            TradingPartnerId = PartnerId,
            AccountNumber = accountNumber,
            ApprovalStatus = status,
            IsActive = isActive
        };
        _existing.Add(row);
        return row;
    }

    [Fact]
    public async Task An_unsubscribed_account_can_be_requested_again()
    {
        // It could not before: the duplicate check reserved the number for any row that was not
        // Cancelled, so a dealer who switched an account off could never reconnect it - not by
        // requesting, not by refreshing, and with no admin screen to undo it either.
        Existing("0033822.01", ConnectionApprovalStatus.Unsubscribed);

        // A lone account nominates itself: the no-default check runs before the duplicate check.
        var result = await _service.RequestConnectionAsync(OrgId, Request(
            new RequestConnectionAccountInput("0033822.01", DisplayName: "Will call", IsDefault: true)));

        result.Success.Should().BeTrue();
        _added.Should().ContainSingle().Which.AccountNumber.Should().Be("0033822.01");
    }

    [Fact]
    public async Task A_denied_account_still_cannot_be_requested_again()
    {
        // An operator refused this account with the partner. A resubmission must not overturn
        // that quietly; the operator re-approves the existing row instead.
        Existing("0033822.01", ConnectionApprovalStatus.Denied);

        var result = await _service.RequestConnectionAsync(OrgId, Request(
            new RequestConnectionAccountInput("0033822.01", DisplayName: "Will call", IsDefault: true)));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ConnectionRequestErrors.DuplicateAccountNumber);
        _added.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refresh_revives_an_unsubscribed_account_without_a_second_approval()
    {
        // The operator already verified this account with the partner and the dealer only ever
        // turned it off themselves, so resubmitting it is the same round-trip as omitting and
        // restoring an account - not a fresh claim needing review.
        var row = Existing("0033822.01", ConnectionApprovalStatus.Unsubscribed);
        Existing("0033822.00", ConnectionApprovalStatus.Approved, isActive: true, id: 11);

        var result = await _service.RefreshAccountsAsync(
            OrgId, ExternalTenantId, PartnerId,
            new[]
            {
                new RequestConnectionAccountInput("0033822.00", IsDefault: true),
                new RequestConnectionAccountInput("0033822.01", IsDefault: false)
            });

        result.Success.Should().BeTrue();
        row.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Approved);
        row.IsActive.Should().BeTrue();
        result.Reactivated.Should().ContainSingle().Which.AccountNumber.Should().Be("0033822.01");
        _added.Should().BeEmpty("the original row carries the orders and price history");
    }

    [Fact]
    public async Task A_refresh_does_not_revive_a_denied_account()
    {
        var row = Existing("0033822.01", ConnectionApprovalStatus.Denied);
        Existing("0033822.00", ConnectionApprovalStatus.Approved, isActive: true, id: 11);

        var result = await _service.RefreshAccountsAsync(
            OrgId, ExternalTenantId, PartnerId,
            new[]
            {
                new RequestConnectionAccountInput("0033822.00", IsDefault: true),
                new RequestConnectionAccountInput("0033822.01", IsDefault: false)
            });

        result.Success.Should().BeTrue();
        row.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Denied, "an operator's refusal stands");
        row.IsActive.Should().BeFalse();
        result.Reactivated.Should().BeEmpty();
    }

    // ---- Resubmitting a suspended account lifts the suspension ----

    private TenantPartnerAccount Suspended(string accountNumber, int id = 10)
    {
        var row = Existing(accountNumber, ConnectionApprovalStatus.Approved, isActive: false, id: id);
        row.OperatorSuspendedAt = new DateTime(2026, 12, 29, 23, 0, 0, DateTimeKind.Utc);
        row.OperatorSuspendedBy = "operator@vendorea.com";
        row.OperatorSuspendReason = "Supplier asked us to stop";
        return row;
    }

    [Fact]
    public async Task A_refresh_re_enables_a_suspended_account()
    {
        // This asserted the opposite until the precedence was reversed deliberately: a suspension
        // is a stop the dealer can clear, not a hard block. Submitting the account back turns it
        // on again, so a suspension does not survive the dealer resubmitting it.
        var suspended = Suspended("0033822.01");
        Existing("0033822.00", ConnectionApprovalStatus.Approved, isActive: true, id: 11);

        var result = await _service.RefreshAccountsAsync(
            OrgId, ExternalTenantId, PartnerId,
            new[]
            {
                new RequestConnectionAccountInput("0033822.00", IsDefault: true),
                new RequestConnectionAccountInput("0033822.01", IsDefault: false)
            });

        result.Success.Should().BeTrue();
        suspended.IsActive.Should().BeTrue();
        result.Reactivated.Should().ContainSingle().Which.AccountNumber.Should().Be("0033822.01");
    }

    [Fact]
    public async Task Re_enabling_clears_the_suspension_rather_than_leaving_it_recorded()
    {
        // The flag has to go, not just IsActive. A row that is active while still reading as
        // suspended would show as Suspended in the portal and offer an Enable button that does
        // nothing, and the admin Enable endpoint would refuse it as already enabled.
        var suspended = Suspended("0033822.01");
        Existing("0033822.00", ConnectionApprovalStatus.Approved, isActive: true, id: 11);

        await _service.RefreshAccountsAsync(
            OrgId, ExternalTenantId, PartnerId,
            new[]
            {
                new RequestConnectionAccountInput("0033822.00", IsDefault: true),
                new RequestConnectionAccountInput("0033822.01", IsDefault: false)
            });

        suspended.IsOperatorSuspended.Should().BeFalse();
        suspended.OperatorSuspendedBy.Should().BeNull();
        suspended.OperatorSuspendReason.Should().BeNull();
    }

    [Fact]
    public async Task A_refresh_that_omits_a_suspended_account_leaves_it_suspended()
    {
        // Only submitting it lifts the suspension. Omitting it is the dealer saying they do not
        // hold the account, which must not quietly clear the operator's record of why it stopped.
        var suspended = Suspended("0033822.01");
        Existing("0033822.00", ConnectionApprovalStatus.Approved, isActive: true, id: 11);

        var result = await _service.RefreshAccountsAsync(
            OrgId, ExternalTenantId, PartnerId,
            new[] { new RequestConnectionAccountInput("0033822.00", IsDefault: true) });

        result.Success.Should().BeTrue();
        result.Disabled.Should().BeEmpty("it was already out of service");
        suspended.IsActive.Should().BeFalse();
        suspended.IsOperatorSuspended.Should().BeTrue();
    }

    // ---- Asking the partner instead of asking an operator ----

    private void PartnerSays(AccountVerificationResult result) =>
        _verifier.Setup(v => v.VerifyAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    private RequestConnectionAccountInput[] BothAccounts() => new[]
    {
        new RequestConnectionAccountInput("0033822.00", IsDefault: true),
        new RequestConnectionAccountInput("0033822.01", IsDefault: false)
    };

    [Fact]
    public async Task An_added_account_the_partner_confirms_is_approved_without_an_operator()
    {
        // The approval screen shows only what the dealer typed, so a human approving this is a
        // rubber stamp. SPR can actually answer the question, so it is asked.
        Existing("0033822.00", ConnectionApprovalStatus.Approved, isActive: true, id: 11);
        PartnerSays(AccountVerificationResult.Verified("OK"));

        var result = await _service.RefreshAccountsAsync(OrgId, ExternalTenantId, PartnerId, BothAccounts());

        result.Success.Should().BeTrue();
        var added = _added.Should().ContainSingle().Subject;
        added.AccountNumber.Should().Be("0033822.01");
        added.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Approved);
        added.IsActive.Should().BeTrue();
        added.TenantId.Should().Be(1, "it inherits the link from the sibling that is already approved");
        added.IsDefault.Should().BeFalse("it was not nominated");
    }

    [Fact]
    public async Task An_added_account_the_partner_rejects_is_held_with_the_reason()
    {
        // The operator needs to see why. "No Customer match found" is a different conversation
        // from an account that simply has not been checked yet.
        Existing("0033822.00", ConnectionApprovalStatus.Approved, isActive: true, id: 11);
        PartnerSays(AccountVerificationResult.Rejected("There was No Customer match found for '0033822.01'."));

        var result = await _service.RefreshAccountsAsync(OrgId, ExternalTenantId, PartnerId, BothAccounts());

        result.Success.Should().BeTrue("a rejected addition does not fail the whole refresh");
        var added = _added.Should().ContainSingle().Subject;
        added.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Pending);
        added.IsActive.Should().BeFalse();
        added.TenantId.Should().BeNull();
        added.DecisionReason.Should().Contain("No Customer match found");
    }

    [Fact]
    public async Task An_unreachable_partner_holds_the_account_rather_than_approving_it()
    {
        // An outage must not become an approval. Unavailable is not a pass.
        Existing("0033822.00", ConnectionApprovalStatus.Approved, isActive: true, id: 11);
        PartnerSays(AccountVerificationResult.Unavailable("Connection timed out"));

        await _service.RefreshAccountsAsync(OrgId, ExternalTenantId, PartnerId, BothAccounts());

        var added = _added.Should().ContainSingle().Subject;
        added.ApprovalStatus.Should().Be(ConnectionApprovalStatus.Pending);
        added.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task The_first_account_with_a_partner_is_never_auto_approved()
    {
        // That one is the relationship itself, and there is no established account to authenticate
        // the check with. Even a partner saying yes does not bypass the operator here.
        Existing("0033822.00", ConnectionApprovalStatus.Pending, isActive: false, id: 11);
        PartnerSays(AccountVerificationResult.Verified("OK"));

        await _service.RefreshAccountsAsync(OrgId, ExternalTenantId, PartnerId, BothAccounts());

        _added.Should().ContainSingle().Which.ApprovalStatus
            .Should().Be(ConnectionApprovalStatus.Pending);
        _verifier.Verify(v => v.VerifyAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never, "there is nothing to authenticate the check with");
    }

    [Fact]
    public async Task With_no_verifier_configured_every_addition_queues_as_before()
    {
        var service = new TenantConnectionService(
            _orgs.Object, _accounts.Object, NullLogger<TenantConnectionService>.Instance);
        Existing("0033822.00", ConnectionApprovalStatus.Approved, isActive: true, id: 11);

        await service.RefreshAccountsAsync(OrgId, ExternalTenantId, PartnerId, BothAccounts());

        _added.Should().ContainSingle().Which.ApprovalStatus
            .Should().Be(ConnectionApprovalStatus.Pending);
    }

    [Fact]
    public async Task The_account_being_claimed_is_the_one_checked()
    {
        // Not the default, and not the sibling: the number under verification is the new one.
        Existing("0033822.00", ConnectionApprovalStatus.Approved, isActive: true, id: 11);
        PartnerSays(AccountVerificationResult.Verified("OK"));

        await _service.RefreshAccountsAsync(OrgId, ExternalTenantId, PartnerId, BothAccounts());

        _verifier.Verify(v => v.VerifyAsync(
            OrgId, ExternalTenantId, PartnerId, "0033822.01", It.IsAny<CancellationToken>()), Times.Once);
    }
}
