#nullable disable

namespace Maki.Data.Migrations
{
    public partial class NotificationSeriesArchived : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "OnSeriesArchived",
                table: "Notifications",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OnSeriesArchived",
                table: "Notifications");
        }
    }
}