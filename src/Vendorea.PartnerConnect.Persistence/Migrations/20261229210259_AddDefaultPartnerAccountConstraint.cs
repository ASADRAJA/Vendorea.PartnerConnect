using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vendorea.PartnerConnect.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDefaultPartnerAccountConstraint : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Backfill BEFORE the index, or a tenant that somehow already has two defaults would
            // fail the migration rather than be told about it. Nothing has a default today: the
            // flag has existed since the baseline and nothing ever set it.
            //
            // Only a tenant+partner holding EXACTLY ONE account gets one. A tenant that already
            // holds several has no basis on which to choose, and guessing would decide where a
            // dealer's prices come from by accident. Those are left without a default, which the
            // resolver now reports as a configuration error rather than pricing against whichever
            // account a query happened to return first - the behaviour this change exists to end.
            migrationBuilder.Sql(
                "UPDATE \"TenantPartnerAccounts\" a " +
                "SET \"IsDefault\" = true, \"UpdatedAt\" = now() " +
                "WHERE a.\"TenantId\" IS NOT NULL AND a.\"IsDefault\" = false " +
                "  AND (SELECT count(*) FROM \"TenantPartnerAccounts\" s " +
                "       WHERE s.\"TenantId\" = a.\"TenantId\" " +
                "         AND s.\"TradingPartnerId\" = a.\"TradingPartnerId\") = 1;");

            migrationBuilder.CreateIndex(
                name: "UX_TenantPartnerAccounts_OneDefaultPerPartner",
                table: "TenantPartnerAccounts",
                columns: new[] { "TenantId", "TradingPartnerId" },
                unique: true,
                filter: "\"IsDefault\" AND \"TenantId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_TenantPartnerAccounts_OneDefaultPerPartner",
                table: "TenantPartnerAccounts");

            // The backfill is deliberately not reversed: clearing every default would leave the
            // resolver with nothing to select, and a default an operator has set since is not
            // ours to discard.
        }
    }
}
