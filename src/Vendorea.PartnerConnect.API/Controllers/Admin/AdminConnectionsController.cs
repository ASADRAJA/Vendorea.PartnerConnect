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
    private readonly IOutboxService _outbox;
    private readonly ILogger<AdminConnectionsController> _logger;

    public AdminConnectionsController(
        ITenantPartnerAccountRepository connectionRepository,
        IOrganizationRepository organizationRepository,
        ITradingPartnerRepository partnerRepository,
        ITenantRepository tenantRepository,
        ITenantConnectionService connectionService,
        IOutboxService outbox,
        ILogger<AdminConnectionsController> logger)
    {
        _connectionRepository = connectionRepository;
        _organizationRepository = organizationRepository;
        _partnerRepository = partnerRepository;
        _tenantRepository = tenantRepository;
        _connectionService = connectionService;
        _outbox = outbox;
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

        await NotifyMerchant360Async(connection, tenant, previousStatus, cancellationToken);

        return NoContent();
    }

    /// <summary>
    /// Tells Merchant360 that a connection changed, carrying the account it affects.
    /// </summary>
    /// <remarks>
    /// Staged on the outbox, never called inline. An approval that failed because Merchant360 was
    /// briefly unreachable would be an approval an admin has to repeat, and the notification would
    /// be lost rather than retried.
    ///
    /// The account's id is the point of the message: it is what Merchant360 sends as
    /// PartnerConnectionId on orders and live price checks, and short of polling the connection
    /// feed there is no other way for it to learn one.
    ///
    /// Only the changed account is carried, not the tenant's whole set - approving one addition is
    /// not a change to the others.
    /// </remarks>
    private async Task NotifyMerchant360Async(
        TenantPartnerAccount connection,
        Tenant tenant,
        ConnectionApprovalStatus previousStatus,
        CancellationToken cancellationToken)
    {
        // Merchant360 identifies the merchant by its own id, which we hold as the tenant's
        // ExternalId. Without a numeric one there is nobody to tell.
        if (!int.TryParse(tenant.ExternalId, out var merchantId))
        {
            _logger.LogWarning(
                "Tenant {TenantId} has no numeric ExternalId; not notifying Merchant360 of connection {ConnectionId}",
                tenant.Id, connection.Id);
            return;
        }

        var partner = await _partnerRepository.GetByIdAsync(connection.TradingPartnerId, cancellationToken);

        try
        {
            await _outbox.EnqueueAsync(
                Merchant360OutboxMessageTypes.SubscriptionStatus,
                new Merchant360SubscriptionStatusOutboxPayload
                {
                    Request = new SubscriptionStatusChangedDto
                    {
                        TenantId = merchantId,
                        TradingPartnerId = connection.TradingPartnerId,
                        TradingPartnerCode = partner?.Code ?? string.Empty,
                        AccountNumber = connection.AccountNumber,
                        PreviousStatus = previousStatus.ToString(),
                        NewStatus = connection.ApprovalStatus.ToString(),
                        ChangedAt = DateTime.UtcNow,
                        ChangedBy = User?.Identity?.Name ?? "admin",
                        Accounts =
                        {
                            new SubscriptionAccountDto
                            {
                                PartnerConnectionId = connection.Id,
                                AccountNumber = connection.AccountNumber,
                                DisplayName = connection.DisplayName,
                                IsDefault = connection.IsDefault,
                                IsActive = connection.IsActive,
                                ApprovalStatus = connection.ApprovalStatus.ToString()
                            }
                        }
                    }
                },
                correlationId: connection.Id.ToString(),
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            // Never fails the decision an admin just made. The connection is approved either way;
            // Merchant360 reconciles from the connection feed if this never lands.
            _logger.LogError(ex,
                "Could not queue the Merchant360 notification for connection {ConnectionId}", connection.Id);
        }
    }

    /// <summary>Denies a pending connection.</summary>
    [HttpPost("{id:int}/deny")]
    public async Task<IActionResult> DenyConnection(int id, [FromBody] DecisionRequest? request, CancellationToken cancellationToken)
    {
        var connection = await _connectionRepository.GetByIdAsync(id, cancellationToken);
        if (connection is null)
            return NotFound();

        connection.ApprovalStatus = ConnectionApprovalStatus.Denied;
        connection.IsActive = false;
        connection.DecidedAt = DateTime.UtcNow;
        connection.DecisionReason = request?.Reason;
        await _connectionRepository.UpdateAsync(connection, cancellationToken);

        _logger.LogInformation("Denied connection {ConnectionId}", id);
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
            CreatedAt = c.CreatedAt,
            DecidedAt = c.DecidedAt
        };
    }
}

public class ConnectionDto
{
    public int Id { get; set; }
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
