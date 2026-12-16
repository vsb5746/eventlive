using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EventStudio.Data.Migrations
{
    /// <inheritdoc />
    public partial class GuestSiteCloudId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "CloudId",
                table: "ChatMessages",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessages_EventId_CloudId",
                table: "ChatMessages",
                columns: new[] { "EventId", "CloudId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ChatMessages_EventId_CloudId",
                table: "ChatMessages");

            migrationBuilder.DropColumn(
                name: "CloudId",
                table: "ChatMessages");
        }
    }
}
