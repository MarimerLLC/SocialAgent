using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SocialAgent.Data.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddNotificationEventFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsBackfill",
                table: "Notifications",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "StoredAt",
                table: "Notifications",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            // Rows stored before events existed: their platform time stands in for when they were
            // stored, and none of them is news, so none is ever sent as an event.
            migrationBuilder.Sql("UPDATE \"Notifications\" SET \"StoredAt\" = \"CreatedAt\", \"IsBackfill\" = 1;");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_StoredAt_Id",
                table: "Notifications",
                columns: new[] { "StoredAt", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Notifications_StoredAt_Id",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "IsBackfill",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "StoredAt",
                table: "Notifications");
        }
    }
}
