using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.Domain.Entities;
using Vendorea.PartnerConnect.PartnerAdapters.SPR;
using Vendorea.PartnerConnect.PartnerAdapters.SPR.Soap;

namespace Vendorea.PartnerConnect.Infrastructure.Services;

public enum SprContextStatus
{
    Ok,
    NotConfigured,
    NoActiveConnection,

    /// <summary>
    /// The tenant has active SPR accounts but none is marked default, so there is no basis for
    /// choosing which one to price against. Reported rather than guessed.
    /// </summary>
    NoDefaultAccount
}

public record SprWebServiceContextResult(SprContextStatus Status, SprWebServiceConfig? Config);

/// <summary>
/// Shared resolver for SPR interactive-web-service calls: loads the SPR partner's web-service
/// config + decrypted password and the dealer's effectively-active SPR connection (for the SPR
/// customer number that drives pricing), and enforces that only SPR-subscribed tenants may call.
/// Used by both the stock-check and freight services so the gating logic can't drift.
/// </summary>
public class SprWebServiceContextResolver
{
    private const string SprPartnerCode = "SPR";

    private readonly ITradingPartnerRepository _partnerRepository;
    private readonly ITenantPartnerAccountRepository _connectionRepository;
    private readonly ICredentialProtector _credentialProtector;

    public SprWebServiceContextResolver(
        ITradingPartnerRepository partnerRepository,
        ITenantPartnerAccountRepository connectionRepository,
        ICredentialProtector credentialProtector)
    {
        _partnerRepository = partnerRepository;
        _connectionRepository = connectionRepository;
        _credentialProtector = credentialProtector;
    }

    /// <summary>
    /// Resolves the SPR web-service context for a tenant, optionally pricing against a specific
    /// account rather than the tenant's default.
    /// </summary>
    /// <param name="partnerConnectionId">
    /// The account to price against (a TenantPartnerAccount id). Omit for the tenant's default.
    /// Validated to belong to this organization and this tenant before it is used - it ends up on
    /// the wire as the number SPR prices against, so a caller must not be able to name an account
    /// the dealer does not hold.
    /// </param>
    /// <param name="candidateAccountNumber">
    /// An account number to price against that has no row yet, for asking SPR whether it knows an
    /// account a dealer has only just claimed. The tenant still authenticates with its own default
    /// account's GroupCode, so only the pricing account is unproven - which is the whole question.
    /// Ignored when <paramref name="partnerConnectionId"/> is given; never reachable from a
    /// request, because a caller naming an arbitrary number is exactly what the id check prevents.
    /// </param>
    public async Task<SprWebServiceContextResult> ResolveAsync(
        int organizationId,
        string externalTenantId,
        CancellationToken cancellationToken,
        int? partnerConnectionId = null,
        string? candidateAccountNumber = null)
    {
        var partner = await _partnerRepository.GetByCodeAsync(SprPartnerCode, cancellationToken);
        if (partner is null)
            return new SprWebServiceContextResult(SprContextStatus.NotConfigured, null);

        var config = SprConfiguration.FromJson(partner.TransportConfigJson);
        var credentials = SprCredentials.FromJson(_credentialProtector.Unprotect(partner.TransportCredentialsJson));

        if (string.IsNullOrWhiteSpace(config.WebServicesBaseUrl)
            || string.IsNullOrWhiteSpace(config.WebServicesUserId)
            || string.IsNullOrWhiteSpace(credentials.WebServicesPassword))
        {
            return new SprWebServiceContextResult(SprContextStatus.NotConfigured, null);
        }

        var approved = await _connectionRepository.GetConnectionsAsync(
            organizationId, ConnectionApprovalStatus.Approved, cancellationToken);

        var tenantAccounts = approved.Where(c =>
            c.TradingPartnerId == partner.Id
            && string.Equals(c.ExternalTenantId, externalTenantId, StringComparison.OrdinalIgnoreCase)
            && c.Tenant is not null
            && c.Organization is not null
            && EffectiveStatus.IsConnectionEffectivelyActive(c, c.Tenant, c.Organization))
            .ToList();

        if (tenantAccounts.Count == 0)
            return new SprWebServiceContextResult(SprContextStatus.NoActiveConnection, null);

        // The tenant's identity with SPR comes from its DEFAULT account, not from whichever row a
        // query returned first. This used to be FirstOrDefault, which was right only while every
        // dealer had one account; with several it priced against an arbitrary one and said nothing.
        var defaultAccount = tenantAccounts.FirstOrDefault(c => c.IsDefault);
        if (defaultAccount is null)
            return new SprWebServiceContextResult(SprContextStatus.NoDefaultAccount, null);

        // The account being priced. Defaults to the tenant's default; a caller may name another,
        // but only one this tenant actually holds.
        var pricingAccount = defaultAccount;
        if (partnerConnectionId is not null)
        {
            pricingAccount = tenantAccounts.FirstOrDefault(c => c.Id == partnerConnectionId.Value);
            if (pricingAccount is null)
                return new SprWebServiceContextResult(SprContextStatus.NoActiveConnection, null);
        }

        var connection = defaultAccount;

        // A number with no row yet overrides the pricing account, but only when the caller did not
        // name a real one. GroupCode below still comes from the default account, so the tenant
        // authenticates as itself and an unknown CustNumber is the only thing SPR can object to.
        var unprovenAccount = partnerConnectionId is null && !string.IsNullOrWhiteSpace(candidateAccountNumber)
            ? candidateAccountNumber
            : null;

        // GroupCode is PER-TENANT: each SPR-subscribed tenant is itself an SPR customer with its own
        // web-services group code, stored on the connection (SpecialIdentifyingCode). It is DISTINCT
        // from the dealer's customer/account number. UserID/Password/BaseUrl remain the shared,
        // partner-level web-service credentials. CustNumber (below) carries the per-tenant dealer
        // account number that drives pricing. Falls back to the account number only if no per-tenant
        // group code is set on the connection.
        var groupCode = !string.IsNullOrWhiteSpace(connection.SpecialIdentifyingCode)
            ? connection.SpecialIdentifyingCode
            : connection.AccountNumber;

        return new SprWebServiceContextResult(SprContextStatus.Ok, new SprWebServiceConfig
        {
            BaseUrl = config.WebServicesBaseUrl!,
            GroupCode = groupCode,
            UserId = config.WebServicesUserId!,
            Password = credentials.WebServicesPassword!,
            // GroupCode (above) authenticates the TENANT and stays the default account's.
            // CustNumber is the account SPR PRICES against and follows the requested one.
            // Taking both from the same row would send a sub-account number as the group code,
            // which is not a web-services identity and would fail authentication.
            CustNumber = unprovenAccount ?? pricingAccount.AccountNumber,
            PricingAccountId = unprovenAccount is null ? pricingAccount.Id : null,
            PricingAccountNumber = unprovenAccount ?? pricingAccount.AccountNumber,
            TimeoutSeconds = config.WebServicesTimeoutSeconds
        });
    }
}
