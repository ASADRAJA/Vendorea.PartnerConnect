using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Vendorea.PartnerConnect.Domain.Entities;

namespace Vendorea.PartnerConnect.Persistence.Configurations;

public class TenantPartnerAccountConfiguration : IEntityTypeConfiguration<TenantPartnerAccount>
{
    public void Configure(EntityTypeBuilder<TenantPartnerAccount> builder)
    {
        builder.ToTable("TenantPartnerAccounts");

        builder.HasKey(e => e.Id);

        builder.Property(e => e.AccountNumber)
            .HasMaxLength(100)
            .IsRequired()
            .HasColumnType("citext");

        builder.Property(e => e.DisplayName)
            .HasMaxLength(200);

        builder.Property(e => e.ExternalTenantId)
            .HasMaxLength(100);

        // Tolerant read: legacy rows predating this column have an empty-string value; map any
        // unrecognized value to Pending instead of throwing during materialization.
        builder.Property(e => e.ApprovalStatus)
            .HasConversion(
                v => v.ToString(),
                v => ParseApprovalStatus(v))
            .HasMaxLength(20);

        builder.Property(e => e.DecisionReason)
            .HasMaxLength(1000);

        builder.Property(e => e.OperatorSuspendedBy)
            .HasMaxLength(256);

        builder.Property(e => e.OperatorSuspendReason)
            .HasMaxLength(1000);

        // Computed from OperatorSuspendedAt; never stored.
        builder.Ignore(e => e.IsOperatorSuspended);

        builder.Property(e => e.ContactFirstName)
            .HasMaxLength(100);

        builder.Property(e => e.ContactLastName)
            .HasMaxLength(100);

        builder.Property(e => e.SpecialIdentifyingCode)
            .HasMaxLength(200);

        builder.Property(e => e.Notes)
            .HasMaxLength(2000);

        // Account number uniqueness applies once a tenant exists (approved connections).
        builder.HasIndex(e => new { e.TenantId, e.TradingPartnerId, e.AccountNumber })
            .IsUnique()
            .HasFilter("\"TenantId\" IS NOT NULL");

        // At most one default account per tenant per partner.
        //
        // The default is the account a partner publishes the price file against, and it decides
        // what a dealer's storefront sells at. A tenant with two defaults has no answer to "what
        // does this cost", and a tenant with none silently falls back to whichever account a query
        // happened to return first - which is what the SPR web-service resolver used to do.
        //
        // Filtered so the rule applies only where it means something: rows without a tenant are
        // unapproved requests, and a non-default account is unconstrained.
        builder.HasIndex(e => new { e.TenantId, e.TradingPartnerId })
            .IsUnique()
            .HasDatabaseName("UX_TenantPartnerAccounts_OneDefaultPerPartner")
            .HasFilter("\"IsDefault\" AND \"TenantId\" IS NOT NULL");

        builder.HasIndex(e => e.TenantId);
        builder.HasIndex(e => e.TradingPartnerId);
        builder.HasIndex(e => e.AccountNumber);
        builder.HasIndex(e => new { e.OrganizationId, e.ApprovalStatus });

        builder.HasOne(e => e.TradingPartner)
            .WithMany()
            .HasForeignKey(e => e.TradingPartnerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Organization)
            .WithMany()
            .HasForeignKey(e => e.OrganizationId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasMany(e => e.Orders)
            .WithOne(e => e.TenantPartnerAccount)
            .HasForeignKey(e => e.TenantPartnerAccountId)
            .OnDelete(DeleteBehavior.Restrict);
    }

    private static ConnectionApprovalStatus ParseApprovalStatus(string value) =>
        Enum.TryParse<ConnectionApprovalStatus>(value, out var s) ? s : ConnectionApprovalStatus.Pending;
}
