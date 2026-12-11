using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LosLms.Migrations
{
    /// <inheritdoc />
    public partial class AddPresentationRequestId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RequestId",
                table: "Presentation",
                type: "int",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Presentation_RequestId",
                table: "Presentation",
                column: "RequestId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Presentation_RequestId",
                table: "Presentation");

            migrationBuilder.DropColumn(
                name: "RequestId",
                table: "Presentation");
        }
    }
}
