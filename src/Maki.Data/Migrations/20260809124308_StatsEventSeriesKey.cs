#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260809124308_StatsEventSeriesKey")]
    public partial class StatsEventSeriesKey : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SeriesKey",
                table: "StatsEvents",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_StatsEvents_SeriesKey",
                table: "StatsEvents",
                column: "SeriesKey");
        }

    }
}
