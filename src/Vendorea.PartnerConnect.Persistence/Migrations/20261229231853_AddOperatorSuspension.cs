using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vendorea.PartnerConnect.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOperatorSuspension : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "OperatorSuspendReason",
                table: "TenantPartnerAccounts",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "OperatorSuspendedAt",
                table: "TenantPartnerAccounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OperatorSuspendedBy",
                table: "TenantPartnerAccounts",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OperatorSuspendReason",
                table: "TenantPartnerAccounts");

            migrationBuilder.DropColumn(
                name: "OperatorSuspendedAt",
                table: "TenantPartnerAccounts");

            migrationBuilder.DropColumn(
                name: "OperatorSuspendedBy",
                table: "TenantPartnerAccounts");
        }
    }
}
