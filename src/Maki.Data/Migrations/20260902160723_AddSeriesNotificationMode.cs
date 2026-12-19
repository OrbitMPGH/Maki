#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260902160723_AddSeriesNotificationMode")]
    public partial class AddSeriesNotificationMode : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "NotificationMode",
                table: "UserSeriesStates",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

    }
}
