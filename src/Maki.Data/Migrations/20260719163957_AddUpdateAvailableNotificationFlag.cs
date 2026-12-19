#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260719163957_AddUpdateAvailableNotificationFlag")]
    public partial class AddUpdateAvailableNotificationFlag : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "OnUpdateAvailable",
                table: "Notifications",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

    }
}
