using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vendorea.PartnerConnect.Persistence.Migrations
{
    /// <summary>
    /// Releases the default flag from accounts that are no longer in active service.
    /// </summary>
    /// <remarks>
    /// UX_TenantPartnerAccounts_OneDefaultPerPartner is filtered on
    /// <c>"IsDefault" AND "TenantId" IS NOT NULL</c> with no regard for approval status, so a
    /// denied or unsubscribed row that kept IsDefault holds its tenant's only default slot. Every
    /// later nomination for that tenant and partner then fails on a duplicate key, and the dealer
    /// is left permanently unable to have a default - unrecoverable without direct SQL.
    ///
    /// The code paths that created this state are fixed in the same change (Transition in
    /// OrgController, DenyConnection, UnsubscribeConnectionAsync). This repairs rows written
    /// before that fix. It is expected to update nothing on test and production, where no account
    /// has yet been denied or unsubscribed; it exists because the states are reachable on a build
    /// that is already deployed.
    /// </remarks>
    public partial class ReleaseDefaultOnInactiveAccounts : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Approved-but-inactive is deliberately left alone: that is a suspended account, and
            // the refresh path already clears IsDefault when it disables one. Only rows the dealer
            // or an operator has taken out of service entirely are repaired here.
            migrationBuilder.Sql(
                "UPDATE \"TenantPartnerAccounts\" " +
                "SET \"IsDefault\" = false, \"UpdatedAt\" = now() " +
                "WHERE \"IsDefault\" " +
                "  AND \"ApprovalStatus\" IN ('Denied', 'Cancelled', 'Unsubscribed');");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Not reversed. Restoring the flag would recreate the blocked state, and on a tenant
            // that has since nominated a replacement it would violate the unique index outright.
        }
    }
}
