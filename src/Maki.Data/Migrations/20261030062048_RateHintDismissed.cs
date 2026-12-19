#nullable disable

namespace Maki.Data.Migrations
{
    public partial class RateHintDismissed : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "RateHintDismissedAt",
                table: "UserSeriesStates",
                type: "TEXT",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RateHintDismissedAt",
                table: "UserSeriesStates");
        }
    }
}