#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260927213827_SeriesUpgradeScan")]
    public partial class SeriesUpgradeScan : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "LastUpgradeScanProbed",
                table: "Series",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LastUpgradeScanQueued",
                table: "Series",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastUpgradeScanUtc",
                table: "Series",
                type: "TEXT",
                nullable: true);
        }

    }
}
