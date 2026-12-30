using Microsoft.Extensions.Logging;
using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.PartnerAdapters.SPR.Soap;

namespace Vendorea.PartnerConnect.Infrastructure.Services;

/// <summary>
/// Asks SPR whether it recognises an account number, by pricing a real item against it.
/// </summary>
/// <remarks>
/// Verified against SPR's test endpoint on 2026-12-30. A stock check on a known item returns:
///
///   known account    -> the item echoed back (UPC, description, retail and dealer price), even
///                       when the item is out of stock at every DC
///   unknown account  -> "There was No Customer match found for '0033822.99'.", every item field
///                       null, PricingIncluded false
///
/// The tenant authenticates with its default account's GroupCode either way, so an unknown
/// CustNumber is the only thing SPR can object to - which is what makes the answer specific to the
/// account rather than to the dealer.
///
/// The decision is taken on whether the item came back, NOT on the message text. SPR can reword
/// prose; an item echo is structural. PricingIncluded alone is not enough either, because a probe
/// item SPR does not stock would clear it on a perfectly good account.
/// </remarks>
public class SprPartnerAccountVerifier : IPartnerAccountVerifier
{
    private const string SprPartnerCode = "SPR";

    private readonly SprWebServiceContextResolver _context;
    private readonly ISprInteractiveServices _spr;
    private readonly ITradingPartnerRepository _partners;
    private readonly ITenantRepository _tenants;
    private readonly ISprPriceRecordRepository _prices;
    private readonly ILogger<SprPartnerAccountVerifier> _logger;

    public SprPartnerAccountVerifier(
        SprWebServiceContextResolver context,
        ISprInteractiveServices spr,
        ITradingPartnerRepository partners,
        ITenantRepository tenants,
        ISprPriceRecordRepository prices,
        ILogger<SprPartnerAccountVerifier> logger)
    {
        _context = context;
        _spr = spr;
        _partners = partners;
        _tenants = tenants;
        _prices = prices;
        _logger = logger;
    }

    public async Task<AccountVerificationResult> VerifyAsync(
        int organizationId,
        string externalTenantId,
        int tradingPartnerId,
        string accountNumber,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(accountNumber))
            return AccountVerificationResult.Unavailable("No account number to check");

        try
        {
            // Only SPR can be asked this way. Every other partner keeps manual approval rather
            // than being auto-approved by a check that does not exist for it.
            var partner = await _partners.GetByIdAsync(tradingPartnerId, cancellationToken);
            if (!string.Equals(partner?.Code, SprPartnerCode, StringComparison.OrdinalIgnoreCase))
                return AccountVerificationResult.Unavailable("Live account checks are only available for SPR");

            var probeItem = await FindProbeItemAsync(organizationId, externalTenantId, cancellationToken);
            if (probeItem is null)
            {
                // Without a real item the two outcomes are indistinguishable, so say we cannot tell.
                return AccountVerificationResult.Unavailable(
                    "No priced item available to check the account against");
            }

            var ctx = await _context.ResolveAsync(
                organizationId, externalTenantId, cancellationToken, candidateAccountNumber: accountNumber);
            if (ctx.Status != SprContextStatus.Ok || ctx.Config is null)
                return AccountVerificationResult.Unavailable($"SPR context unavailable ({ctx.Status})");

            var result = await _spr.DealerStockCheckAsync(
                ctx.Config,
                new SprStockCheckQuery { ItemNumber = probeItem, AvailableOnly = false },
                cancellationToken);

            // The item echo is the signal. An unknown account returns nothing about the item at all.
            var itemCameBack = !string.IsNullOrWhiteSpace(result.Description)
                || !string.IsNullOrWhiteSpace(result.Upc)
                || result.RetailPrice is not null;

            var message = result.RtnMessage ?? result.ErrorMessage;

            if (itemCameBack)
            {
                _logger.LogInformation(
                    "SPR recognised account {AccountNumber} for tenant {ExternalTenantId} " +
                    "(probed with {Item}, RtnStatus {RtnStatus})",
                    accountNumber, externalTenantId, probeItem, result.RtnStatus);
                return AccountVerificationResult.Verified(message);
            }

            // RtnStatus is logged deliberately. SPR almost certainly has a specific code for an
            // unknown customer, and keying on that would be sounder than inferring from an absent
            // item echo - but it has not been confirmed, so it is recorded rather than relied on.
            _logger.LogWarning(
                "SPR did not recognise account {AccountNumber} for tenant {ExternalTenantId} " +
                "(probed with {Item}, RtnStatus {RtnStatus}): {Message}",
                accountNumber, externalTenantId, probeItem, result.RtnStatus, message);
            return AccountVerificationResult.Rejected(message);
        }
        catch (Exception ex)
        {
            // Unreachable, timed out, malformed reply: we do not know, so we do not guess. The
            // account stays pending for an operator rather than being approved or refused on an
            // outage.
            _logger.LogError(ex,
                "Could not check account {AccountNumber} with SPR for tenant {ExternalTenantId}",
                accountNumber, externalTenantId);
            return AccountVerificationResult.Unavailable(ex.Message);
        }
    }

    /// <summary>
    /// A SKU from the dealer's own current price file, so the probe asks about something SPR
    /// certainly knows. Falls back to nothing rather than to a hardcoded item, which would rot.
    /// </summary>
    private async Task<string?> FindProbeItemAsync(
        int organizationId, string externalTenantId, CancellationToken cancellationToken)
    {
        var tenant = await _tenants.GetByOrgAndExternalIdAsync(organizationId, externalTenantId, cancellationToken);
        if (tenant is null)
            return null;

        var page = await _prices.GetCurrentPricePageAsync(
            tenant.Id, SprPartnerCode, search: null, skip: 0, take: 1, cancellationToken);

        return page.Items.Count > 0 ? page.Items[0].Sku : null;
    }
}
