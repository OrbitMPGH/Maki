#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260928190325_AnimeWatchPendingTo")]
    public partial class AnimeWatchPendingTo : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "AnimeWatchPendingTo",
                table: "UserSeriesStates",
                type: "REAL",
                nullable: true);
        }

    }
}
