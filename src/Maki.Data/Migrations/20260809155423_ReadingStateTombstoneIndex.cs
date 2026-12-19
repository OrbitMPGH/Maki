#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260809155423_ReadingStateTombstoneIndex")]
    public partial class ReadingStateTombstoneIndex : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_ReadingStates_Tombstones",
                table: "ReadingStates",
                columns: new[] { "KavitaSeriesId", "SeriesId" },
                filter: "\"SeriesId\" IS NULL AND \"KavitaSeriesId\" IS NULL");
        }

    }
}
