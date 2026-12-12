using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LosLms.Migrations
{
    /// <inheritdoc />
    public partial class AddVerificationReuse : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReusedFromApplicationId",
                table: "VerificationEvidence",
                type: "varchar(20)",
                maxLength: 20,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<long>(
                name: "ReusedFromEvidenceId",
                table: "VerificationEvidence",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SourceVerifiedAt",
                table: "VerificationEvidence",
                type: "datetime(6)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReusedFromApplicationId",
                table: "VerificationEvidence");

            migrationBuilder.DropColumn(
                name: "ReusedFromEvidenceId",
                table: "VerificationEvidence");

            migrationBuilder.DropColumn(
                name: "SourceVerifiedAt",
                table: "VerificationEvidence");
        }
    }
}
