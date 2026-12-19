#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260929071518_SeriesUpgradeScanReasons")]
    public partial class SeriesUpgradeScanReasons : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "LastUpgradeScanChecked",
                table: "Series",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastUpgradeScanSkipsJson",
                table: "Series",
                type: "TEXT",
                nullable: true);
        }

    }
}
