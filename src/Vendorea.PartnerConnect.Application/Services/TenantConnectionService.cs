using System.Text.Json;
using Microsoft.Extensions.Logging;
using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.Domain.Entities;

namespace Vendorea.PartnerConnect.Application.Services;

/// <inheritdoc />
public class TenantConnectionService : ITenantConnectionService
{
    private readonly IOrganizationRepository _organizationRepository;
    private readonly ITenantPartnerAccountRepository _connectionRepository;
    private readonly ILogger<TenantConnectionService> _logger;
    private readonly IPartnerAccountVerifier? _accountVerifier;

    public TenantConnectionService(
        IOrganizationRepository organizationRepository,
        ITenantPartnerAccountRepository connectionRepository,
        ILogger<TenantConnectionService> logger,
        IPartnerAccountVerifier? accountVerifier = null)
    {
        _organizationRepository = organizationRepository;
        _connectionRepository = connectionRepository;
        _logger = logger;
        // Optional: with no verifier every addition queues for an operator, which is the behaviour
        // this replaces. Nothing is auto-approved by its absence.
        _accountVerifier = accountVerifier;
    }

    public async Task<RequestConnectionResult> RequestConnectionAsync(
        int organizationId, RequestConnectionInput input, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input.ExternalTenantId))
            return RequestConnectionResult.Failed("Tenant's org id is required");
        // Normalise the two shapes into one. A caller on the single-account contract supplies
        // AccountNumber; one on the new contract supplies Accounts. Both end up as a list, so the
        // rest of this method has a single case to reason about.
        var requested = NormaliseAccounts(input);
        if (requested.Count == 0)
            return RequestConnectionResult.Failed(
                "At least one partner account is required", ConnectionRequestErrors.EmptyAccountList);

        var duplicate = requested
            .GroupBy(a => a.AccountNumber, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            return RequestConnectionResult.Failed(
                $"Account number '{duplicate.Key}' appears more than once",
                ConnectionRequestErrors.DuplicateAccountNumber);

        var defaults = requested.Count(a => a.IsDefault);
        if (defaults == 0)
            return RequestConnectionResult.Failed(
                "Exactly one account must be marked default", ConnectionRequestErrors.NoDefaultAccount);
        if (defaults > 1)
            return RequestConnectionResult.Failed(
                "Only one account may be marked default", ConnectionRequestErrors.MultipleDefaultAccounts);

        var org = await _organizationRepository.GetByIdWithPartnersAsync(organizationId, cancellationToken);
        if (org is null)
            return RequestConnectionResult.Failed("Organization not found");
        if (!EffectiveStatus.IsOrganizationActive(org))
            return RequestConnectionResult.Failed("Organization is not active");
        if (org.Partners.All(p => p.TradingPartnerId != input.TradingPartnerId))
            return RequestConnectionResult.Failed("Partner is not enabled for this organization");

        // Existing accounts are compared by NUMBER, not by tenant+partner. The old check refused a
        // second connection for a tenant and partner outright, which is exactly what a dealer with
        // several accounts needs.
        var existing = await FindConnectionsAsync(
            organizationId, input.ExternalTenantId, input.TradingPartnerId, cancellationToken);
        // Cancelled and Unsubscribed rows do not reserve their account number. Both are the
        // merchant's own doing - a withdrawn request and an account they switched off - so a
        // dealer who changes their mind must be able to ask again. Denied still blocks: that was
        // an operator's refusal, and a resubmission must not quietly overturn it.
        var terminalByMerchant = new[]
        {
            ConnectionApprovalStatus.Cancelled,
            ConnectionApprovalStatus.Unsubscribed
        };
        var existingNumbers = existing
            .Where(c => !terminalByMerchant.Contains(c.ApprovalStatus))
            .Select(c => c.AccountNumber)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var alreadyThere = requested.FirstOrDefault(a => existingNumbers.Contains(a.AccountNumber));
        if (alreadyThere is not null)
            return RequestConnectionResult.Failed(
                $"A connection already exists for account '{alreadyThere.AccountNumber}'",
                ConnectionRequestErrors.DuplicateAccountNumber);

        var confirmationJson = input.ConfirmationFields is { Count: > 0 }
            ? JsonSerializer.Serialize(input.ConfirmationFields)
            : null;

        var created = new List<TenantPartnerAccount>(requested.Count);
        foreach (var account in requested)
        {
            var connection = new TenantPartnerAccount
            {
                OrganizationId = organizationId,
                ExternalTenantId = input.ExternalTenantId,
                TradingPartnerId = input.TradingPartnerId,
                AccountNumber = account.AccountNumber,
                DisplayName = account.DisplayName,
                // The nomination is carried on the pending row. The unique index is filtered on
                // "TenantId IS NOT NULL", so several pending rows nominating a default cannot
                // collide - and approval then knows which account the dealer chose rather than
                // making whichever row an admin happened to approve first the default.
                IsDefault = account.IsDefault,
                BusinessName = input.BusinessName,
                ContactFirstName = input.ContactFirstName,
                ContactLastName = input.ContactLastName,
                ContactEmail = input.ContactEmail,
                // The SPR BuyerOrg/GroupCode (SpecialIdentifyingCode) is required to place orders
                // but isn't always supplied. Fall back to the account number so a connection is
                // never born unable to order; an explicit value still takes precedence.
                SpecialIdentifyingCode = string.IsNullOrWhiteSpace(account.SpecialIdentifyingCode)
                    ? account.AccountNumber
                    : account.SpecialIdentifyingCode,
                Notes = input.Notes,
                ConfirmationFieldsJson = confirmationJson,
                ApprovalStatus = ConnectionApprovalStatus.Pending,
                IsActive = false,
                CreatedAt = DateTime.UtcNow
            };

            created.Add(await _connectionRepository.AddAsync(connection, cancellationToken));
        }

        _logger.LogInformation(
            "Connection requested with {AccountCount} account(s): org {OrgId}, partner {PartnerId}, tenant org-id {ExternalTenantId}",
            created.Count, organizationId, input.TradingPartnerId, input.ExternalTenantId);

        // The nominated default leads, so a caller reading the first element gets the account the
        // price file will be published against.
        var defaultNumber = requested.First(a => a.IsDefault).AccountNumber;
        var ordered = created
            .OrderByDescending(c => string.Equals(c.AccountNumber, defaultNumber, StringComparison.OrdinalIgnoreCase))
            .ThenBy(c => c.Id)
            .ToList();

        return RequestConnectionResult.Succeeded(ordered);
    }

    public async Task<RefreshAccountsResult> RefreshAccountsAsync(
        int organizationId,
        string externalTenantId,
        int tradingPartnerId,
        IReadOnlyList<RequestConnectionAccountInput> accounts,
        CancellationToken cancellationToken = default)
    {
        var desired = accounts?
            .Where(a => !string.IsNullOrWhiteSpace(a.AccountNumber))
            .Select(a => a with { AccountNumber = a.AccountNumber.Trim() })
            .ToList() ?? new List<RequestConnectionAccountInput>();

        if (desired.Count == 0)
            return RefreshAccountsResult.Failed(
                "At least one account is required", ConnectionRequestErrors.EmptyAccountList);

        var duplicate = desired
            .GroupBy(a => a.AccountNumber, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            return RefreshAccountsResult.Failed(
                $"Account number '{duplicate.Key}' appears more than once",
                ConnectionRequestErrors.DuplicateAccountNumber);

        var defaults = desired.Count(a => a.IsDefault);
        if (defaults == 0)
            return RefreshAccountsResult.Failed(
                "Exactly one account must be marked default", ConnectionRequestErrors.NoDefaultAccount);
        if (defaults > 1)
            return RefreshAccountsResult.Failed(
                "Only one account may be marked default", ConnectionRequestErrors.MultipleDefaultAccounts);

        var existing = await FindConnectionsAsync(
            organizationId, externalTenantId, tradingPartnerId, cancellationToken);
        if (existing.Count == 0)
            return RefreshAccountsResult.Failed(
                "No connection exists for this tenant and partner",
                ConnectionRequestErrors.ConnectionNotFound);

        var wanted = desired.ToDictionary(a => a.AccountNumber, StringComparer.OrdinalIgnoreCase);

        // Dropping the account a storefront's prices come from, without naming a replacement, is
        // refused rather than quietly promoting another. The caller nominates its own default, so
        // this only bites when the current default is simply absent from the submission.
        var currentDefault = existing.FirstOrDefault(c => c.IsDefault && c.IsActive);
        if (currentDefault is not null && !wanted.ContainsKey(currentDefault.AccountNumber))
        {
            return RefreshAccountsResult.Failed(
                $"Account '{currentDefault.AccountNumber}' is the current default and cannot be removed " +
                "without nominating a replacement in the same submission",
                ConnectionRequestErrors.DefaultAccountRemoved);
        }

        var unchanged = new List<TenantPartnerAccount>();
        var disabled = new List<TenantPartnerAccount>();
        var addedPending = new List<TenantPartnerAccount>();
        var autoApprovedAccounts = new List<TenantPartnerAccount>();
        var reactivated = new List<TenantPartnerAccount>();

        // Omitted means disabled. Never deleted: the rows carry orders and price history, and an
        // order already placed on one still has its acknowledgement, shipment notice and invoice
        // to receive - inbound correlation does not check whether the account is still active.
        foreach (var account in existing)
        {
            if (wanted.ContainsKey(account.AccountNumber) || !account.IsActive)
                continue;
            if (account.ApprovalStatus == ConnectionApprovalStatus.Cancelled)
                continue;

            account.IsActive = false;
            account.IsDefault = false;
            account.UpdatedAt = DateTime.UtcNow;
            await _connectionRepository.UpdateAsync(account, cancellationToken);
            disabled.Add(account);

            _logger.LogInformation(
                "Account {AccountId} ({AccountNumber}) disabled: omitted from the submitted set for tenant {ExternalTenantId}",
                account.Id, account.AccountNumber, externalTenantId);
        }

        foreach (var want in desired)
        {
            var match = existing.FirstOrDefault(c =>
                string.Equals(c.AccountNumber, want.AccountNumber, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                // An addition is a claim to hold that account with the partner. The dealer's say-so
                // is not enough, but nor is an operator's: the approval screen shows only what the
                // dealer typed, so a human approving it is a rubber stamp. Ask the partner instead.
                //
                // Only for a dealer who already holds an approved account with this partner. The
                // FIRST account is the relationship itself and still needs a person - and there is
                // no established account to authenticate the check with anyway.
                var template = existing[0];
                var established = existing.Any(c =>
                    c.ApprovalStatus == ConnectionApprovalStatus.Approved && c.IsActive);

                var verification = established && _accountVerifier is not null
                    ? await _accountVerifier.VerifyAsync(
                        organizationId, externalTenantId, tradingPartnerId, want.AccountNumber, cancellationToken)
                    : AccountVerificationResult.Unavailable(
                        established ? "No account verifier configured" : "First account with this partner");

                var autoApproved = verification.Status == AccountVerificationStatus.Verified;
                var created = await _connectionRepository.AddAsync(new TenantPartnerAccount
                {
                    OrganizationId = organizationId,
                    ExternalTenantId = externalTenantId,
                    TradingPartnerId = tradingPartnerId,
                    AccountNumber = want.AccountNumber,
                    DisplayName = want.DisplayName,
                    IsDefault = want.IsDefault,
                    BusinessName = template.BusinessName,
                    ContactFirstName = template.ContactFirstName,
                    ContactLastName = template.ContactLastName,
                    ContactEmail = template.ContactEmail,
                    SpecialIdentifyingCode = string.IsNullOrWhiteSpace(want.SpecialIdentifyingCode)
                        ? want.AccountNumber
                        : want.SpecialIdentifyingCode,
                    ApprovalStatus = autoApproved
                        ? ConnectionApprovalStatus.Approved
                        : ConnectionApprovalStatus.Pending,
                    IsActive = autoApproved,
                    // Only the tenant link makes an account usable, and an auto-approved addition
                    // belongs to a dealer who already has one - so it is taken from the sibling
                    // rather than left for an operator to resolve.
                    TenantId = autoApproved ? template.TenantId : null,
                    VerifiedAt = autoApproved ? DateTime.UtcNow : null,
                    DecidedAt = autoApproved ? DateTime.UtcNow : null,
                    // Carried either way: on a hold it is what tells an operator why, and on a pass
                    // it records what the partner said when asked.
                    DecisionReason = verification.Message,
                    CreatedAt = DateTime.UtcNow
                }, cancellationToken);

                if (autoApproved)
                {
                    autoApprovedAccounts.Add(created);
                    _logger.LogInformation(
                        "Account {AccountId} ({AccountNumber}) auto-approved for tenant {ExternalTenantId}: " +
                        "the partner confirmed it",
                        created.Id, created.AccountNumber, externalTenantId);
                }
                else
                {
                    addedPending.Add(created);
                    _logger.LogInformation(
                        "Account {AccountId} ({AccountNumber}) queued for approval for tenant " +
                        "{ExternalTenantId} ({VerificationStatus}): {Reason}",
                        created.Id, created.AccountNumber, externalTenantId,
                        verification.Status, verification.Message ?? "no detail");
                }
                continue;
            }

            var changed = false;

            // Reactivating the ORIGINAL row rather than creating a second one. Its id is what the
            // caller sends when placing an order, and historic orders point at it; a new row would
            // orphan that history - and the unique index would refuse it anyway.
            // Unsubscribed counts as reactivatable alongside Approved. The operator already
            // verified this account with the partner and the dealer only ever turned it off
            // themselves, so resubmitting it is the same round-trip as omitting and restoring -
            // it does not need approving a second time. Denied is deliberately absent: an
            // operator's refusal is not undone by the dealer resubmitting the account.
            if (!match.IsActive
                && (match.ApprovalStatus == ConnectionApprovalStatus.Approved
                    || match.ApprovalStatus == ConnectionApprovalStatus.Unsubscribed))
            {
                var wasUnsubscribed = match.ApprovalStatus == ConnectionApprovalStatus.Unsubscribed;

                // Submitting a suspended account back lifts the suspension. An operator's
                // suspension is therefore a stop the dealer can clear, not a hard block: if the
                // reason was a supplier telling us to stop trading on this account, the suspension
                // will not survive the dealer resubmitting it. Logged as a warning rather than
                // information because it reverses an operator's decision and nothing else tells
                // them it happened.
                if (match.IsOperatorSuspended)
                {
                    _logger.LogWarning(
                        "Account {AccountId} ({AccountNumber}) re-enabled by a merchant refresh for " +
                        "tenant {ExternalTenantId}, lifting the suspension set by {SuspendedBy} at " +
                        "{SuspendedAt:u}: {SuspendReason}",
                        match.Id, match.AccountNumber, externalTenantId,
                        match.OperatorSuspendedBy, match.OperatorSuspendedAt,
                        string.IsNullOrWhiteSpace(match.OperatorSuspendReason)
                            ? "(no reason recorded)"
                            : match.OperatorSuspendReason);

                    match.OperatorSuspendedAt = null;
                    match.OperatorSuspendedBy = null;
                    match.OperatorSuspendReason = null;
                }

                match.ApprovalStatus = ConnectionApprovalStatus.Approved;
                match.IsActive = true;
                changed = true;
                reactivated.Add(match);
                _logger.LogInformation(
                    "Account {AccountId} ({AccountNumber}) reactivated for tenant {ExternalTenantId}{FromUnsubscribed}",
                    match.Id, match.AccountNumber, externalTenantId,
                    wasUnsubscribed ? " (was unsubscribed)" : string.Empty);
            }

            if (!string.IsNullOrWhiteSpace(want.DisplayName) && match.DisplayName != want.DisplayName)
            {
                match.DisplayName = want.DisplayName;
                changed = true;
            }

            // The default only moves between accounts that are actually usable. A pending account
            // cannot become the one a storefront prices from until it is approved.
            var shouldBeDefault = want.IsDefault && match.ApprovalStatus == ConnectionApprovalStatus.Approved;
            if (match.IsDefault != shouldBeDefault && match.TenantId is not null)
            {
                match.IsDefault = shouldBeDefault;
                changed = true;
                _logger.LogInformation(
                    "Account {AccountId} ({AccountNumber}) default changed to {IsDefault} for tenant {ExternalTenantId}",
                    match.Id, match.AccountNumber, shouldBeDefault, externalTenantId);
            }

            if (changed)
            {
                match.UpdatedAt = DateTime.UtcNow;
                await _connectionRepository.UpdateAsync(match, cancellationToken);
                if (!reactivated.Contains(match))
                    unchanged.Add(match);
            }
            else
            {
                unchanged.Add(match);
            }
        }

        _logger.LogInformation(
            "Refreshed accounts for tenant {ExternalTenantId} partner {PartnerId}: " +
            "{Unchanged} unchanged, {Disabled} disabled, {Added} added, {AutoApproved} auto-approved, " +
            "{Reactivated} reactivated",
            externalTenantId, tradingPartnerId,
            unchanged.Count, disabled.Count, addedPending.Count, autoApprovedAccounts.Count,
            reactivated.Count);

        // Auto-approved accounts are reported as added: from the merchant's side they are new
        // accounts, and the status on each one already says which are usable now.
        return RefreshAccountsResult.Succeeded(
            unchanged, disabled, addedPending.Concat(autoApprovedAccounts).ToList(), reactivated);
    }

    /// <summary>
    /// Reduces the two request shapes to one list of accounts.
    /// </summary>
    /// <remarks>
    /// A caller on the single-account contract supplies AccountNumber and no list; that account is
    /// the default by definition, since it is the only one. A caller on the new contract supplies
    /// the list and nominates the default itself.
    /// </remarks>
    private static List<RequestConnectionAccountInput> NormaliseAccounts(RequestConnectionInput input)
    {
        if (input.Accounts is { Count: > 0 })
        {
            return input.Accounts
                .Where(a => !string.IsNullOrWhiteSpace(a.AccountNumber))
                .Select(a => a with { AccountNumber = a.AccountNumber.Trim() })
                .ToList();
        }

        if (string.IsNullOrWhiteSpace(input.AccountNumber))
            return new List<RequestConnectionAccountInput>();

        return new List<RequestConnectionAccountInput>
        {
            new(input.AccountNumber.Trim(), input.SpecialIdentifyingCode, DisplayName: null, IsDefault: true)
        };
    }

    public async Task<ConnectionChangeResult> CancelConnectionAsync(
        int organizationId, string externalTenantId, int tradingPartnerId,
        CancellationToken cancellationToken = default, string? accountNumber = null)
    {
        var matches = await FindConnectionsAsync(organizationId, externalTenantId, tradingPartnerId, cancellationToken);
        if (matches.Count == 0)
            return ConnectionChangeResult.NotFound("No connection found for this tenant and partner");

        // Several accounts may be pending at once - a dealer submits them together - so withdrawing
        // "the request" has to say which. See UnsubscribeConnectionAsync.
        var candidates = matches
            .Where(c => c.ApprovalStatus == ConnectionApprovalStatus.Pending)
            .ToList();

        if (!string.IsNullOrWhiteSpace(accountNumber))
        {
            candidates = candidates
                .Where(c => string.Equals(c.AccountNumber, accountNumber, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (candidates.Count == 0)
                return ConnectionChangeResult.NotFound(
                    $"No pending request found for account '{accountNumber}'");
        }
        else if (candidates.Count > 1)
        {
            return ConnectionChangeResult.Invalid(
                "This tenant has several pending requests with this partner (" +
                string.Join(", ", candidates.Select(c => c.AccountNumber).OrderBy(n => n)) +
                "). Name the account to cancel, or use DELETE /api/v1/org/connections/{id}.");
        }

        var pending = candidates.FirstOrDefault();
        if (pending != null)
        {
            pending.ApprovalStatus = ConnectionApprovalStatus.Cancelled;
            pending.IsActive = false;
            pending.DecidedAt = DateTime.UtcNow;
            pending.UpdatedAt = DateTime.UtcNow;
            await _connectionRepository.UpdateAsync(pending, cancellationToken);
            _logger.LogInformation(
                "Connection {ConnectionId} cancelled by merchant: org {OrgId}, partner {PartnerId}, tenant org-id {ExternalTenantId}",
                pending.Id, organizationId, tradingPartnerId, externalTenantId);
            return ConnectionChangeResult.Ok(pending);
        }

        // Idempotent: a request that was already cancelled is treated as success.
        var alreadyCancelled = matches.FirstOrDefault(c => c.ApprovalStatus == ConnectionApprovalStatus.Cancelled);
        if (alreadyCancelled != null)
            return ConnectionChangeResult.Ok(alreadyCancelled);

        return ConnectionChangeResult.Invalid(
            "Connection is not pending; only a pending request can be cancelled (use unsubscribe for an approved connection)");
    }

    public async Task<ConnectionChangeResult> UnsubscribeConnectionAsync(
        int organizationId, string externalTenantId, int tradingPartnerId,
        CancellationToken cancellationToken = default, string? accountNumber = null)
    {
        var matches = await FindConnectionsAsync(organizationId, externalTenantId, tradingPartnerId, cancellationToken);
        if (matches.Count == 0)
            return ConnectionChangeResult.NotFound("No connection found for this tenant and partner");

        // A dealer may hold several accounts with one partner, so "unsubscribe the dealer from the
        // partner" no longer names a row. Picking the first approved one would switch off whichever
        // account a query happened to return - possibly the one their storefront prices from.
        var candidates = matches
            .Where(c => c.ApprovalStatus == ConnectionApprovalStatus.Approved)
            .ToList();

        if (!string.IsNullOrWhiteSpace(accountNumber))
        {
            candidates = candidates
                .Where(c => string.Equals(c.AccountNumber, accountNumber, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (candidates.Count == 0)
                return ConnectionChangeResult.NotFound(
                    $"No approved connection found for account '{accountNumber}'");
        }
        else if (candidates.Count > 1)
        {
            return ConnectionChangeResult.Invalid(
                "This tenant holds several approved accounts with this partner (" +
                string.Join(", ", candidates.Select(c => c.AccountNumber).OrderBy(n => n)) +
                "). Name the account to unsubscribe, or use DELETE /api/v1/org/connections/{id}.");
        }

        var approved = candidates.FirstOrDefault();
        if (approved != null)
        {
            approved.ApprovalStatus = ConnectionApprovalStatus.Unsubscribed;
            approved.IsActive = false;
            // Release the default slot: the unique index ignores approval status, so an
            // unsubscribed row that stays default blocks every later nomination.
            approved.IsDefault = false;
            approved.DecidedAt = DateTime.UtcNow;
            approved.UpdatedAt = DateTime.UtcNow;
            await _connectionRepository.UpdateAsync(approved, cancellationToken);
            _logger.LogInformation(
                "Connection {ConnectionId} unsubscribed by merchant: org {OrgId}, partner {PartnerId}, tenant org-id {ExternalTenantId}",
                approved.Id, organizationId, tradingPartnerId, externalTenantId);
            return ConnectionChangeResult.Ok(approved);
        }

        // Idempotent: an already-unsubscribed connection is treated as success.
        var alreadyUnsubscribed = matches.FirstOrDefault(c => c.ApprovalStatus == ConnectionApprovalStatus.Unsubscribed);
        if (alreadyUnsubscribed != null)
            return ConnectionChangeResult.Ok(alreadyUnsubscribed);

        if (matches.Any(c => c.ApprovalStatus == ConnectionApprovalStatus.Pending))
            return ConnectionChangeResult.Invalid("Connection is still pending; cancel the request instead of unsubscribing");

        return ConnectionChangeResult.Invalid("No active subscription to unsubscribe");
    }

    /// <summary>
    /// Finds the connection rows for an (organization, merchant tenant, PartnerConnect partner) tuple.
    /// ExternalTenantId is M360's tenant id; TradingPartnerId is PartnerConnect's own id (the value
    /// returned by GET /api/v1/org/partners), NOT the caller's local partner id.
    /// </summary>
    private async Task<List<TenantPartnerAccount>> FindConnectionsAsync(
        int organizationId, string externalTenantId, int tradingPartnerId, CancellationToken cancellationToken)
    {
        var all = await _connectionRepository.GetConnectionsAsync(organizationId, null, cancellationToken);
        return all
            .Where(c => c.TradingPartnerId == tradingPartnerId
                && string.Equals(c.ExternalTenantId, externalTenantId, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
}
