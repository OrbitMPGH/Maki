#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260923142808_HomeReadingHide")]
    public partial class HomeReadingHide : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "HiddenFromHomeAt",
                table: "UserSeriesStates",
                type: "TEXT",
                nullable: true);
        }

    }
}
