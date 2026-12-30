using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Vendorea.PartnerConnect.Application.Interfaces;
using Vendorea.PartnerConnect.Application.Services;
using Vendorea.PartnerConnect.Contracts.Interfaces;
using Vendorea.PartnerConnect.Domain.Entities;

namespace Vendorea.PartnerConnect.Api.Controllers.Admin;

/// <summary>
/// Admin controller for tenant-partner connections. A connection enrolls a tenant with a partner;
/// the tenant is created/linked only when the connection is approved.
/// </summary>
[ApiController]
[Route("api/admin/connections")]
public class AdminConnectionsController : ControllerBase
{
    private readonly ITenantPartnerAccountRepository _connectionRepository;
    private readonly IOrganizationRepository _organizationRepository;
    private readonly ITradingPartnerRepository _partnerRepository;
    private readonly ITenantRepository _tenantRepository;
    private readonly ITenantConnectionService _connectionService;
    private readonly IConnectionChangeNotifier _notifier;
    private readonly ILogger<AdminConnectionsController> _logger;

    public AdminConnectionsController(
        ITenantPartnerAccountRepository connectionRepository,
        IOrganizationRepository organizationRepository,
        ITradingPartnerRepository partnerRepository,
        ITenantRepository tenantRepository,
        ITenantConnectionService connectionService,
        IConnectionChangeNotifier notifier,
        ILogger<AdminConnectionsController> logger)
    {
        _connectionRepository = connectionRepository;
        _organizationRepository = organizationRepository;
        _partnerRepository = partnerRepository;
        _tenantRepository = tenantRepository;
        _connectionService = connectionService;
        _notifier = notifier;
        _logger = logger;
    }

    /// <summary>Lists connections, optionally filtered by organization and approval status.</summary>
    [HttpGet]
    public async Task<IActionResult> GetConnections(
        [FromQuery] int? organizationId,
        [FromQuery] string? status,
        CancellationToken cancellationToken)
    {
        ConnectionApprovalStatus? statusFilter =
            Enum.TryParse<ConnectionApprovalStatus>(status, ignoreCase: true, out var s) ? s : null;

        var connections = await _connectionRepository.GetConnectionsAsync(organizationId, statusFilter, cancellationToken);
        var items = connections.Select(MapToDto).ToList();

        return Ok(new ConnectionListResult
        {
            Total = items.Count,
            PendingCount = items.Count(c => c.ApprovalStatus == "Pending"),
            ApprovedCount = items.Count(c => c.ApprovalStatus == "Approved"),
            DeniedCount = items.Count(c => c.ApprovalStatus == "Denied"),
            Items = items
        });
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetConnection(int id, CancellationToken cancellationToken)
    {
        var connection = await _connectionRepository.GetByIdWithDetailsAsync(id, cancellationToken);
        return connection is null ? NotFound() : Ok(MapToDto(connection));
    }

    /// <summary>Returns the partners an organization may connect to (selected at registration).</summary>
    [HttpGet("options")]
    public async Task<IActionResult> GetOptions([FromQuery] int organizationId, CancellationToken cancellationToken)
    {
        var org = await _organizationRepository.GetByIdWithPartnersAsync(organizationId, cancellationToken);
        if (org is null)
            return NotFound();

        var partners = org.Partners
            .Where(p => p.TradingPartner != null)
            .Select(p => new ConnectionPartnerOptionDto
            {
                TradingPartnerId = p.TradingPartnerId,
                Name = p.TradingPartner!.Name,
                Code = p.TradingPartner.Code
            })
            .ToList();

        return Ok(partners);
    }

    /// <summary>Returns the partner's tenant-confirmation field names (drives the dynamic form).</summary>
    [HttpGet("partner-fields")]
    public async Task<IActionResult> GetPartnerFields([FromQuery] int tradingPartnerId, CancellationToken cancellationToken)
    {
        var partner = await _partnerRepository.GetByIdAsync(tradingPartnerId, cancellationToken);
        if (partner is null)
            return NotFound();

        return Ok(ParseConfirmationFieldNames(partner.TenantConfirmationFieldsJson));
    }

    /// <summary>Requests a new tenant-partner connection (status = Pending; no tenant yet).</summary>
    [HttpPost]
    public async Task<IActionResult> CreateConnection([FromBody] CreateConnectionRequest request, CancellationToken cancellationToken)
    {
        var result = await _connectionService.RequestConnectionAsync(
            request.OrganizationId,
            new RequestConnectionInput(
                request.TradingPartnerId,
                request.ExternalTenantId,
                request.AccountNumber,
                request.ContactFirstName,
                request.ContactLastName,
                request.SpecialIdentifyingCode,
                request.Notes,
                request.ConfirmationFields),
            cancellationToken);

        if (!result.Success)
            return BadRequest(new { error = result.Error });

        var detail = await _connectionRepository.GetByIdWithDetailsAsync(result.Connection!.Id, cancellationToken);
        return CreatedAtAction(nameof(GetConnection), new { id = result.Connection.Id }, MapToDto(detail!));
    }

    /// <summary>Approves a connection: creates the tenant if new (else links) and activates.</summary>
    [HttpPost("{id:int}/approve")]
    public async Task<IActionResult> ApproveConnection(int id, [FromBody] DecisionRequest? request, CancellationToken cancellationToken)
    {
        var connection = await _connectionRepository.GetByIdWithDetailsAsync(id, cancellationToken);
        if (connection is null)
            return NotFound();
        if (connection.ApprovalStatus != ConnectionApprovalStatus.Pending)
            return BadRequest(new { error = "Only pending connections can be approved" });
        if (connection.OrganizationId is null)
            return BadRequest(new { error = "Connection has no organization" });

        // Guard the effective-status invariant: an active connection requires an active org.
        var org = await _organizationRepository.GetByIdAsync(connection.OrganizationId.Value, cancellationToken);
        if (org is null)
            return BadRequest(new { error = "Organization not found" });
        if (!EffectiveStatus.IsOrganizationActive(org))
            return BadRequest(new { error = "Cannot approve a connection while its organization is not active" });

        // Create the tenant if (org, external id) is new; otherwise link to the existing one.
        var tenant = await _tenantRepository.GetByOrgAndExternalIdAsync(
            connection.OrganizationId.Value, connection.ExternalTenantId, cancellationToken);

        // An active connection requires an active tenant — don't attach one to a suspended tenant.
        if (tenant is not null && tenant.Status != TenantStatus.Active)
            return BadRequest(new { error = "Cannot approve a connection for a tenant that is not active; reactivate the tenant first" });

        if (tenant is null)
        {
            tenant = new Tenant
            {
                OrganizationId = connection.OrganizationId.Value,
                ExternalId = connection.ExternalTenantId,
                Code = Truncate(connection.ExternalTenantId, 50),
                Name = BuildTenantName(connection),
                ContactFirstName = connection.ContactFirstName,
                ContactLastName = connection.ContactLastName,
                ContactEmail = connection.ContactEmail,
                Status = TenantStatus.Active,
                CreatedAt = DateTime.UtcNow
            };
            tenant = await _tenantRepository.AddAsync(tenant, cancellationToken);
            _logger.LogInformation("Created tenant {TenantId} (org {OrgId}, external {ExternalId}) on connection approval",
                tenant.Id, tenant.OrganizationId, tenant.ExternalId);
        }
        else
        {
            // Fill gaps on an existing tenant from a newer connection, without overwriting anything
            // already set - a later connection is a fresh source of detail, not an authority on what
            // is already there.
            var changed = false;

            if (string.IsNullOrEmpty(tenant.ContactFirstName) && !string.IsNullOrEmpty(connection.ContactFirstName))
            {
                tenant.ContactFirstName = connection.ContactFirstName;
                tenant.ContactLastName = connection.ContactLastName;
                changed = true;
            }

            if (string.IsNullOrEmpty(tenant.ContactEmail) && !string.IsNullOrEmpty(connection.ContactEmail))
            {
                tenant.ContactEmail = connection.ContactEmail;
                changed = true;
            }

            if (changed)
                await _tenantRepository.UpdateAsync(tenant, cancellationToken);
        }

        var previousStatus = connection.ApprovalStatus;

        connection.TenantId = tenant.Id;
        connection.ApprovalStatus = ConnectionApprovalStatus.Approved;
        connection.IsActive = true;

        // Which account becomes the default - the one the price file is published against, and the
        // one live pricing is quoted on. Without a default the web-service resolver refuses to
        // guess, so a newly approved connection must end up with one.
        //
        // The dealer's nomination wins. It rides on the pending row's IsDefault, which is
        // unconstrained there because the unique index is filtered on "TenantId IS NOT NULL".
        // Without honouring it, whichever row an admin happened to approve first would become the
        // default, and a dealer's storefront prices would come from an account they did not choose.
        var existingDefault = await _connectionRepository.GetDefaultAccountAsync(
            tenant.Id, connection.TradingPartnerId, cancellationToken);

        if (existingDefault is not null && existingDefault.Id != connection.Id)
        {
            // Already settled. A later account never takes over from the one a storefront's
            // prices already come from, even if it was nominated.
            connection.IsDefault = false;
        }
        else if (connection.IsDefault)
        {
            _logger.LogInformation(
                "Account {AccountId} ({AccountNumber}) is the nominated default for tenant {TenantId} partner {PartnerId}",
                connection.Id, connection.AccountNumber, tenant.Id, connection.TradingPartnerId);
        }
        else
        {
            // Not nominated and no default yet. If a sibling request nominated one, leave the
            // place open for it rather than taking it: approving .01 before .00 must not make
            // .01 the account the dealer prices from.
            var siblings = await _connectionRepository.GetConnectionsAsync(
                connection.OrganizationId!.Value, ConnectionApprovalStatus.Pending, cancellationToken);
            var nominatedElsewhere = siblings.Any(c =>
                c.Id != connection.Id
                && c.TradingPartnerId == connection.TradingPartnerId
                && string.Equals(c.ExternalTenantId, connection.ExternalTenantId, StringComparison.OrdinalIgnoreCase)
                && c.IsDefault);

            if (!nominatedElsewhere)
            {
                connection.IsDefault = true;
                _logger.LogInformation(
                    "Account {AccountId} ({AccountNumber}) is the default for tenant {TenantId} partner {PartnerId} (none nominated)",
                    connection.Id, connection.AccountNumber, tenant.Id, connection.TradingPartnerId);
            }
            else
            {
                _logger.LogInformation(
                    "Account {AccountId} ({AccountNumber}) approved without default; tenant {TenantId} has a nominated default still pending",
                    connection.Id, connection.AccountNumber, tenant.Id);
            }
        }

        connection.VerifiedAt = DateTime.UtcNow;
        connection.DecidedAt = DateTime.UtcNow;
        connection.DecisionReason = request?.Reason;
        await _connectionRepository.UpdateAsync(connection, cancellationToken);

        _logger.LogInformation("Approved connection {ConnectionId} -> tenant {TenantId}", id, tenant.Id);

        await _notifier.NotifyAsync(connection, previousStatus, User?.Identity?.Name, cancellationToken);

        return NoContent();
    }

    /// <summary>Denies a pending connection.</summary>
    [HttpPost("{id:int}/deny")]
    public async Task<IActionResult> DenyConnection(int id, [FromBody] DecisionRequest? request, CancellationToken cancellationToken)
    {
        var connection = await _connectionRepository.GetByIdAsync(id, cancellationToken);
        if (connection is null)
            return NotFound();

        var previousStatus = connection.ApprovalStatus;
        connection.ApprovalStatus = ConnectionApprovalStatus.Denied;
        connection.IsActive = false;
        // Denying an account that was already approved and default must release the default slot.
        // The unique index does not filter on status, so a denied row keeping IsDefault would block
        // every later nomination for this tenant and partner. See Transition in OrgController.
        connection.IsDefault = false;
        connection.DecidedAt = DateTime.UtcNow;
        connection.DecisionReason = request?.Reason;
        await _connectionRepository.UpdateAsync(connection, cancellationToken);

        _logger.LogInformation("Denied connection {ConnectionId}", id);

        // A denial is a decision the dealer is waiting on, and one Merchant360 cannot discover.
        await _notifier.NotifyAsync(connection, previousStatus, User?.Identity?.Name, cancellationToken);

        return NoContent();
    }

    /// <summary>
    /// Suspends an approved, active account: PartnerConnect stops trading on it until it is
    /// re-enabled here, or until the merchant submits the account back in an account refresh.
    /// </summary>
    /// <remarks>
    /// Suspension is not a denial. "Denied" means a request was refused; this account was live and
    /// has been switched off, so the row stays <c>Approved</c> and only IsActive is cleared - which
    /// MapStatus already renders as "Suspended" to the merchant. OperatorSuspendedAt is what
    /// separates it from an account the MERCHANT disabled by omitting it from a refresh, so an
    /// operator can see which it was - but it does not outrank them: resubmitting the account in a
    /// refresh lifts the suspension.
    /// </remarks>
    [HttpPost("{id:int}/suspend")]
    public async Task<IActionResult> SuspendConnection(
        int id, [FromBody] SuspendConnectionRequest? request, CancellationToken cancellationToken)
    {
        var connection = await _connectionRepository.GetByIdAsync(id, cancellationToken);
        if (connection is null)
            return NotFound();

        if (connection.ApprovalStatus != ConnectionApprovalStatus.Approved || !connection.IsActive)
            return Conflict(new { error = "Only an approved, active account can be suspended" });

        // Suspending the account a storefront prices from would silently cost the dealer their
        // stock and price checks for this partner: the resolver looks for the default and returns
        // NoDefaultAccount when there is none, even with live siblings. So the default only moves
        // where an operator says where it moves to.
        if (connection.IsDefault && connection.TenantId is not null)
        {
            var siblings = await _connectionRepository.GetByTenantIdAsync(
                connection.TenantId.Value, cancellationToken);
            var candidates = siblings
                .Where(c => c.Id != connection.Id
                    && c.TradingPartnerId == connection.TradingPartnerId
                    && c.ApprovalStatus == ConnectionApprovalStatus.Approved
                    && c.IsActive)
                .ToList();

            if (candidates.Count > 0)
            {
                var replacement = candidates.FirstOrDefault(c => c.Id == request?.ReplacementAccountId);
                if (replacement is null)
                {
                    return Conflict(new
                    {
                        error = "This is the default account. Nominate a replacement to suspend it.",
                        code = "REPLACEMENT_REQUIRED",
                        candidates = candidates
                            .OrderBy(c => c.AccountNumber, StringComparer.OrdinalIgnoreCase)
                            .Select(c => new { c.Id, c.AccountNumber, c.DisplayName })
                    });
                }

                // Release before claiming. UX_TenantPartnerAccounts_OneDefaultPerPartner permits one
                // default per tenant and partner, so setting the replacement first would collide.
                connection.IsDefault = false;
                await _connectionRepository.UpdateAsync(connection, cancellationToken);

                replacement.IsDefault = true;
                await _connectionRepository.UpdateAsync(replacement, cancellationToken);

                _logger.LogInformation(
                    "Default moved from account {FromId} ({FromNumber}) to {ToId} ({ToNumber}) for tenant {TenantId}",
                    connection.Id, connection.AccountNumber, replacement.Id, replacement.AccountNumber,
                    connection.TenantId);
            }
            else
            {
                // The only account they have. There is nothing to reprice to, so suspending it is
                // allowed - it leaves the dealer with no connection to this partner at all, which
                // is exactly what an operator asking for this means.
                connection.IsDefault = false;
            }
        }

        var previousStatus = connection.ApprovalStatus;
        connection.IsActive = false;
        connection.IsDefault = false;
        connection.OperatorSuspendedAt = DateTime.UtcNow;
        connection.OperatorSuspendedBy = User?.Identity?.Name ?? "admin";
        connection.OperatorSuspendReason = request?.Reason;
        await _connectionRepository.UpdateAsync(connection, cancellationToken);

        _logger.LogInformation(
            "Suspended connection {ConnectionId} ({AccountNumber}) by {By}: {Reason}",
            id, connection.AccountNumber, connection.OperatorSuspendedBy,
            string.IsNullOrWhiteSpace(request?.Reason) ? "(no reason given)" : request!.Reason);

        await _notifier.NotifyAsync(connection, previousStatus, User?.Identity?.Name, cancellationToken);

        return NoContent();
    }

    /// <summary>Re-enables an account an operator had suspended.</summary>
    /// <remarks>
    /// The default is deliberately not restored. It may have moved to another account while this
    /// one was suspended, and a storefront's prices must not change hands without someone saying so.
    /// </remarks>
    [HttpPost("{id:int}/enable")]
    public async Task<IActionResult> EnableConnection(
        int id, [FromBody] DecisionRequest? request, CancellationToken cancellationToken)
    {
        var connection = await _connectionRepository.GetByIdAsync(id, cancellationToken);
        if (connection is null)
            return NotFound();

        if (!connection.IsOperatorSuspended)
            return Conflict(new { error = "This account is not suspended by an operator" });

        var previousStatus = connection.ApprovalStatus;
        connection.ApprovalStatus = ConnectionApprovalStatus.Approved;
        connection.IsActive = true;
        connection.OperatorSuspendedAt = null;
        connection.OperatorSuspendedBy = null;
        connection.OperatorSuspendReason = null;
        await _connectionRepository.UpdateAsync(connection, cancellationToken);

        _logger.LogInformation("Enabled connection {ConnectionId} ({AccountNumber}) by {By}",
            id, connection.AccountNumber, User?.Identity?.Name ?? "admin");

        await _notifier.NotifyAsync(connection, previousStatus, User?.Identity?.Name, cancellationToken);

        return NoContent();
    }

    /// <summary>
    /// The tenant's display name: the business name when the requesting system sent one, otherwise
    /// the contact, otherwise the external id.
    /// </summary>
    /// <remarks>
    /// The contact fallback is what every tenant used to get, because the connection carried no
    /// business name - so a dealer trading as "Dealer1" appeared throughout as "John Dealer", its
    /// owner. Kept only for connections raised before BusinessName existed; the last fallback names
    /// a tenant after a bare id, which is a sign the caller sent nothing useful at all.
    /// </remarks>
    private static string BuildTenantName(TenantPartnerAccount c)
    {
        if (!string.IsNullOrWhiteSpace(c.BusinessName))
            return c.BusinessName.Trim();

        var contact = $"{c.ContactFirstName} {c.ContactLastName}".Trim();
        return string.IsNullOrWhiteSpace(contact) ? c.ExternalTenantId : contact;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static List<string> ParseConfirmationFieldNames(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new List<string>();
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static ConnectionDto MapToDto(TenantPartnerAccount c)
    {
        Dictionary<string, string>? fields = null;
        if (!string.IsNullOrWhiteSpace(c.ConfirmationFieldsJson))
        {
            try { fields = JsonSerializer.Deserialize<Dictionary<string, string>>(c.ConfirmationFieldsJson); }
            catch { /* ignore */ }
        }

        return new ConnectionDto
        {
            Id = c.Id,
            OrganizationId = c.OrganizationId ?? 0,
            OrganizationName = c.Organization?.Name,
            TradingPartnerId = c.TradingPartnerId,
            PartnerName = c.TradingPartner?.Name,
            ExternalTenantId = c.ExternalTenantId,
            TenantId = c.TenantId,
            TenantName = c.Tenant?.Name,
            AccountNumber = c.AccountNumber,
            DisplayName = c.DisplayName,
            IsDefault = c.IsDefault,
            ContactFirstName = c.ContactFirstName,
            ContactLastName = c.ContactLastName,
            SpecialIdentifyingCode = c.SpecialIdentifyingCode,
            Notes = c.Notes,
            ConfirmationFields = fields ?? new Dictionary<string, string>(),
            ApprovalStatus = c.ApprovalStatus.ToString(),
            DecisionReason = c.DecisionReason,
            IsActive = c.IsActive,
            IsOperatorSuspended = c.IsOperatorSuspended,
            OperatorSuspendedAt = c.OperatorSuspendedAt,
            OperatorSuspendedBy = c.OperatorSuspendedBy,
            OperatorSuspendReason = c.OperatorSuspendReason,
            CreatedAt = c.CreatedAt,
            DecidedAt = c.DecidedAt
        };
    }
}

public class ConnectionDto
{
    public int Id { get; set; }
    /// <summary>Whether PartnerConnect will trade on this account right now.</summary>
    public bool IsActive { get; set; }
    /// <summary>True while an operator has it suspended, as opposed to the merchant.</summary>
    public bool IsOperatorSuspended { get; set; }
    public DateTime? OperatorSuspendedAt { get; set; }
    public string? OperatorSuspendedBy { get; set; }
    public string? OperatorSuspendReason { get; set; }
    public int OrganizationId { get; set; }
    public string? OrganizationName { get; set; }
    public int TradingPartnerId { get; set; }
    public string? PartnerName { get; set; }
    public string ExternalTenantId { get; set; } = string.Empty;
    public int? TenantId { get; set; }
    public string? TenantName { get; set; }
    public string AccountNumber { get; set; } = string.Empty;

    /// <summary>The dealer's own label for this account. "0033822.01" tells an operator nothing.</summary>
    public string? DisplayName { get; set; }

    /// <summary>Whether this is the account the partner's price file is published against.</summary>
    public bool IsDefault { get; set; }

    public string? ContactFirstName { get; set; }
    public string? ContactLastName { get; set; }
    public string? SpecialIdentifyingCode { get; set; }
    public string? Notes { get; set; }
    public Dictionary<string, string> ConfirmationFields { get; set; } = new();
    public string ApprovalStatus { get; set; } = string.Empty;
    public string? DecisionReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
}

public class ConnectionListResult
{
    public int Total { get; set; }
    public int PendingCount { get; set; }
    public int ApprovedCount { get; set; }
    public int DeniedCount { get; set; }
    public List<ConnectionDto> Items { get; set; } = new();
}

public class ConnectionPartnerOptionDto
{
    public int TradingPartnerId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
}

public class CreateConnectionRequest
{
    public int OrganizationId { get; set; }
    public int TradingPartnerId { get; set; }
    public string ExternalTenantId { get; set; } = string.Empty;
    public string AccountNumber { get; set; } = string.Empty;
    public string? ContactFirstName { get; set; }
    public string? ContactLastName { get; set; }
    public string? SpecialIdentifyingCode { get; set; }
    public string? Notes { get; set; }
    public Dictionary<string, string>? ConfirmationFields { get; set; }
}

public class DecisionRequest
{
    public string? Reason { get; set; }
}

/// <summary>Body for suspending an account.</summary>
public class SuspendConnectionRequest
{
    /// <summary>Why it is being suspended. Recorded for operators; not shown to the merchant.</summary>
    public string? Reason { get; set; }

    /// <summary>
    /// The account that becomes the default when the one being suspended currently holds it.
    /// Required in that case whenever the dealer has another active account with the partner;
    /// omitting it returns 409 with the candidates rather than leaving them with no default.
    /// </summary>
    public int? ReplacementAccountId { get; set; }
}
