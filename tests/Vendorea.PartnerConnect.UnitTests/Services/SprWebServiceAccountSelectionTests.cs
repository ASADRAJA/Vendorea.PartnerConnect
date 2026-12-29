using FluentAssertions;
using Moq;
using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.Domain.Entities;
using Vendorea.PartnerConnect.Infrastructure.Services;
using Vendorea.PartnerConnect.PartnerAdapters.SPR;
using Xunit;

namespace Vendorea.PartnerConnect.UnitTests.Services;

/// <summary>
/// Which SPR account a live stock or freight call is priced against.
/// </summary>
/// <remarks>
/// This used to be <c>FirstOrDefault</c> over the tenant's approved connections — correct only
/// while every dealer held one account. With several it priced against whichever row the
/// repository returned first, and said nothing about it. Since <c>CustNumber</c> is the field SPR
/// actually prices against, that is a real price from a real account, just not the intended one.
///
/// The two identifiers are deliberately separated: GroupCode authenticates the tenant and stays
/// the default account's, CustNumber follows the account being priced.
/// </remarks>
public class SprWebServiceAccountSelectionTests
{
    private const string ExternalTenantId = "4";

    private readonly Mock<ITradingPartnerRepository> _partners = new();
    private readonly Mock<ITenantPartnerAccountRepository> _accounts = new();
    private readonly Mock<ICredentialProtector> _protector = new();

    private readonly Organization _org = new() { Id = 1, Code = "VENDOREA", Name = "Vendorea", Status = OrganizationStatus.Active };
    private readonly Tenant _tenant = new() { Id = 7, Code = "D1", Name = "Dealer1", Status = TenantStatus.Active };

    public SprWebServiceAccountSelectionTests()
    {
        _tenant.OrganizationId = _org.Id;

        var config = new SprConfiguration
        {
            WebServicesBaseUrl = "http://sprwstst.sprich.com/sprws/",
            WebServicesUserId = "WebService",
            WebServicesTimeoutSeconds = 30
        };

        _partners.Setup(p => p.GetByCodeAsync("SPR", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TradingPartner
            {
                Id = 1,
                Code = "SPR",
                Name = "S.P. Richards",
                TransportConfigJson = System.Text.Json.JsonSerializer.Serialize(config),
                TransportCredentialsJson = "stub"
            });

        _protector.Setup(p => p.Unprotect(It.IsAny<string?>()))
            .Returns("{\"WebServicesPassword\":\"pw\"}");
    }

    private TenantPartnerAccount Account(int id, string number, bool isDefault, string? groupCode = null) => new()
    {
        Id = id,
        TenantId = _tenant.Id,
        OrganizationId = _org.Id,
        TradingPartnerId = 1,
        ExternalTenantId = ExternalTenantId,
        AccountNumber = number,
        SpecialIdentifyingCode = groupCode,
        IsDefault = isDefault,
        IsActive = true,
        ApprovalStatus = ConnectionApprovalStatus.Approved,
        Tenant = _tenant,
        Organization = _org
    };

    private SprWebServiceContextResolver ResolverOver(params TenantPartnerAccount[] accounts)
    {
        _accounts.Setup(a => a.GetConnectionsAsync(_org.Id, ConnectionApprovalStatus.Approved, It.IsAny<CancellationToken>()))
            .ReturnsAsync(accounts);
        return new SprWebServiceContextResolver(_partners.Object, _accounts.Object, _protector.Object);
    }

    // ---- the account that gets priced ----

    [Fact]
    public async Task The_default_account_is_priced_not_the_first_one()
    {
        // Ordered so the default is NOT first: the old FirstOrDefault would have taken .01.
        var resolver = ResolverOver(
            Account(42, "0033822.01", isDefault: false, groupCode: "0033822.01"),
            Account(41, "0033822.00", isDefault: true,  groupCode: "0033822.00"));

        var result = await resolver.ResolveAsync(_org.Id, ExternalTenantId, default);

        result.Status.Should().Be(SprContextStatus.Ok);
        result.Config!.CustNumber.Should().Be("0033822.00");
    }

    [Fact]
    public async Task A_named_account_is_priced_instead_of_the_default()
    {
        var resolver = ResolverOver(
            Account(41, "0033822.00", isDefault: true,  groupCode: "0033822.00"),
            Account(42, "0033822.01", isDefault: false, groupCode: "0033822.01"));

        var result = await resolver.ResolveAsync(_org.Id, ExternalTenantId, default, partnerConnectionId: 42);

        result.Status.Should().Be(SprContextStatus.Ok);
        result.Config!.CustNumber.Should().Be("0033822.01");
        result.Config.PricingAccountId.Should().Be(42);
        result.Config.PricingAccountNumber.Should().Be("0033822.01");
    }

    [Fact]
    public async Task The_group_code_stays_the_tenants_when_a_sub_account_is_priced()
    {
        // The crux. GroupCode authenticates the tenant to the web service and is not an account
        // number; sending the sub-account's would fail authentication.
        var resolver = ResolverOver(
            Account(41, "0033822.00", isDefault: true,  groupCode: "GRP-DEALER1"),
            Account(42, "0033822.01", isDefault: false, groupCode: "0033822.01"));

        var result = await resolver.ResolveAsync(_org.Id, ExternalTenantId, default, partnerConnectionId: 42);

        result.Config!.GroupCode.Should().Be("GRP-DEALER1");
        result.Config.CustNumber.Should().Be("0033822.01");
    }

    // ---- refusing to guess ----

    [Fact]
    public async Task No_default_is_reported_rather_than_guessed()
    {
        // Two accounts, neither default. Pricing against either would be a coin toss, and the
        // dealer would see a plausible price from the wrong contract.
        var resolver = ResolverOver(
            Account(41, "0033822.00", isDefault: false),
            Account(42, "0033822.01", isDefault: false));

        var result = await resolver.ResolveAsync(_org.Id, ExternalTenantId, default);

        result.Status.Should().Be(SprContextStatus.NoDefaultAccount);
        result.Config.Should().BeNull();
    }

    [Fact]
    public async Task An_account_belonging_to_another_tenant_is_refused()
    {
        // The id reaches SPR as the number they price against, so a caller must not be able to
        // name an account this dealer does not hold.
        var resolver = ResolverOver(Account(41, "0033822.00", isDefault: true));

        var result = await resolver.ResolveAsync(_org.Id, ExternalTenantId, default, partnerConnectionId: 999);

        result.Status.Should().Be(SprContextStatus.NoActiveConnection);
        result.Config.Should().BeNull();
    }

    [Fact]
    public async Task A_tenant_with_no_accounts_is_unchanged()
    {
        var resolver = ResolverOver();

        var result = await resolver.ResolveAsync(_org.Id, ExternalTenantId, default);

        result.Status.Should().Be(SprContextStatus.NoActiveConnection);
    }

    // ---- the single-account case, which must be untouched ----

    [Fact]
    public async Task One_default_account_behaves_exactly_as_before()
    {
        var resolver = ResolverOver(Account(41, "0033822.00", isDefault: true, groupCode: "0033822.00"));

        var result = await resolver.ResolveAsync(_org.Id, ExternalTenantId, default);

        result.Status.Should().Be(SprContextStatus.Ok);
        result.Config!.GroupCode.Should().Be("0033822.00");
        result.Config.CustNumber.Should().Be("0033822.00");
    }

    [Fact]
    public async Task The_resolved_account_is_reported_so_a_price_can_say_where_it_came_from()
    {
        // The caller omitted an account and got the default. Without the echo a price is a number
        // with no stated basis, which is the problem this whole change is about.
        var resolver = ResolverOver(
            Account(41, "0033822.00", isDefault: true),
            Account(42, "0033822.01", isDefault: false));

        var result = await resolver.ResolveAsync(_org.Id, ExternalTenantId, default);

        result.Config!.PricingAccountId.Should().Be(41);
        result.Config.PricingAccountNumber.Should().Be("0033822.00");
    }

    [Fact]
    public async Task An_inactive_account_cannot_be_priced_against()
    {
        // A disabled account is one the dealer has disclaimed; quoting on it would be quoting on
        // a contract they no longer use.
        var disabled = Account(42, "0033822.01", isDefault: false);
        disabled.IsActive = false;
        var resolver = ResolverOver(Account(41, "0033822.00", isDefault: true), disabled);

        var result = await resolver.ResolveAsync(_org.Id, ExternalTenantId, default, partnerConnectionId: 42);

        result.Status.Should().Be(SprContextStatus.NoActiveConnection);
    }

    [Fact]
    public async Task A_group_code_still_falls_back_to_the_account_number()
    {
        // Existing behaviour for connections with no SpecialIdentifyingCode set.
        var resolver = ResolverOver(Account(41, "0033822.00", isDefault: true, groupCode: null));

        var result = await resolver.ResolveAsync(_org.Id, ExternalTenantId, default);

        result.Config!.GroupCode.Should().Be("0033822.00");
    }
}
