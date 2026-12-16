using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LosLms.Migrations
{
    /// <inheritdoc />
    public partial class AddPaidToDigio : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "PaidToDigio",
                table: "DigioRequest",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "PaidToDigio",
                table: "ApiUsageLog",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            // Companies ticked today: mark what was already logged (at zero) and sent for them. No rate or amount changes, so nothing
            // already billable (a row with a price from before the tick) is touched.
            // "+ 0" keeps the comparison numeric on SQLite too, where the tests run this step and decimals are text.
            const string direct = "(SELECT Id FROM Companies WHERE PaysDigioDirectly = 1)";
            migrationBuilder.Sql(
                "UPDATE ApiUsageLog SET PaidToDigio = 1 WHERE UnitRate + 0 = 0 AND ApiCode <> 'VIDEO_KYC_INHOUSE' AND CompanyId IN " + direct);
            migrationBuilder.Sql("UPDATE DigioRequest SET PaidToDigio = 1 WHERE CompanyId IN " + direct);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PaidToDigio",
                table: "DigioRequest");

            migrationBuilder.DropColumn(
                name: "PaidToDigio",
                table: "ApiUsageLog");
        }
    }
}
