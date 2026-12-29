using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Vendorea.PartnerConnect.Domain.Entities;
using Xunit;

namespace Vendorea.PartnerConnect.DatabaseTests;

/// <summary>
/// The one-default-per-partner constraint, proven against real PostgreSQL.
/// </summary>
/// <remarks>
/// A filtered unique index cannot be tested on the InMemory provider — it enforces nothing, so
/// every assertion here would pass vacuously. The default decides which account a dealer's
/// storefront prices come from, so a vacuous pass would be worse than no test.
/// </remarks>
[Collection(PostgresCollection.Name)]
public class DefaultPartnerAccountTests : IAsyncLifetime
{
    private readonly PostgresFixture _pg;
    private int _orgId;
    private int _tenantId;
    private int _otherTenantId;
    private int _partnerId;

    public DefaultPartnerAccountTests(PostgresFixture pg) => _pg = pg;

    public async Task InitializeAsync()
    {
        await _pg.TruncateAsync("TenantPartnerAccounts", "Tenants", "TradingPartners", "Organizations");

        await using var db = _pg.CreateContext();

        var org = new Organization { Code = "ACME", Name = "Acme", Status = OrganizationStatus.Active };
        db.Organizations.Add(org);
        await db.SaveChangesAsync();
        _orgId = org.Id;

        var dealer = new Tenant { OrganizationId = org.Id, Code = "D1", Name = "Dealer1" };
        var other = new Tenant { OrganizationId = org.Id, Code = "D2", Name = "Dealer2" };
        db.Tenants.AddRange(dealer, other);

        var partner = new TradingPartner { Code = "SPR", Name = "S.P. Richards" };
        db.TradingPartners.Add(partner);
        await db.SaveChangesAsync();

        _tenantId = dealer.Id;
        _otherTenantId = other.Id;
        _partnerId = partner.Id;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private TenantPartnerAccount Account(int? tenantId, string number, bool isDefault) => new()
    {
        OrganizationId = _orgId,
        TenantId = tenantId,
        ExternalTenantId = "4",
        TradingPartnerId = _partnerId,
        AccountNumber = number,
        IsDefault = isDefault,
        IsActive = tenantId is not null,
        ApprovalStatus = tenantId is null
            ? ConnectionApprovalStatus.Pending
            : ConnectionApprovalStatus.Approved
    };

    [Fact]
    public async Task One_dealer_may_hold_several_accounts_with_one_partner()
    {
        // The premise of the whole feature: 0033822.00, .01 and a separate group under one dealer.
        await using var db = _pg.CreateContext();
        db.TenantPartnerAccounts.AddRange(
            Account(_tenantId, "0033822.00", isDefault: true),
            Account(_tenantId, "0033822.01", isDefault: false),
            Account(_tenantId, "4434433.11", isDefault: false));

        var act = async () => await db.SaveChangesAsync();

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_second_default_for_the_same_partner_is_rejected()
    {
        // Two defaults means no answer to "what does this cost".
        await using var db = _pg.CreateContext();
        db.TenantPartnerAccounts.Add(Account(_tenantId, "0033822.00", isDefault: true));
        await db.SaveChangesAsync();

        db.TenantPartnerAccounts.Add(Account(_tenantId, "0033822.01", isDefault: true));

        var act = async () => await db.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task Several_pending_rows_may_each_nominate_a_default()
    {
        // This is what the registration flow depends on. A request carries the dealer's
        // nomination on the pending row so approval knows which account they chose rather than
        // making whichever row an admin approved first the default. The index is filtered on
        // "TenantId IS NOT NULL", so pending nominations cannot collide — including across
        // different dealers' simultaneous requests.
        await using var db = _pg.CreateContext();
        db.TenantPartnerAccounts.AddRange(
            Account(tenantId: null, "0033822.00", isDefault: true),
            Account(tenantId: null, "9999999.00", isDefault: true));

        var act = async () => await db.SaveChangesAsync();

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Two_dealers_may_each_have_their_own_default()
    {
        await using var db = _pg.CreateContext();
        db.TenantPartnerAccounts.Add(Account(_tenantId, "0033822.00", isDefault: true));
        db.TenantPartnerAccounts.Add(Account(_otherTenantId, "0044111.00", isDefault: true));

        var act = async () => await db.SaveChangesAsync();

        await act.Should().NotThrowAsync("the constraint is per dealer, not per partner");
    }

    [Fact]
    public async Task Moving_the_default_between_accounts_is_allowed()
    {
        // The refresh endpoint does exactly this, and it must not deadlock against the index.
        await using var db = _pg.CreateContext();
        var main = Account(_tenantId, "0033822.00", isDefault: true);
        var other = Account(_tenantId, "0033822.01", isDefault: false);
        db.TenantPartnerAccounts.AddRange(main, other);
        await db.SaveChangesAsync();

        main.IsDefault = false;
        other.IsDefault = true;

        var act = async () => await db.SaveChangesAsync();

        await act.Should().NotThrowAsync();

        await using var verify = _pg.CreateContext();
        var defaults = await verify.TenantPartnerAccounts
            .Where(a => a.TenantId == _tenantId && a.IsDefault)
            .Select(a => a.AccountNumber)
            .ToListAsync();
        defaults.Should().BeEquivalentTo(new[] { "0033822.01" });
    }

    [Fact]
    public async Task A_dealer_may_have_no_default_at_all()
    {
        // The migration leaves a tenant that already holds several accounts without one, because
        // there is no basis on which to choose. The resolver reports that rather than guessing,
        // so the database must permit the state.
        await using var db = _pg.CreateContext();
        db.TenantPartnerAccounts.AddRange(
            Account(_tenantId, "0033822.00", isDefault: false),
            Account(_tenantId, "0033822.01", isDefault: false));

        var act = async () => await db.SaveChangesAsync();

        await act.Should().NotThrowAsync();
    }
}
