#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260724120000_AddSeriesKitsuId")]
    public partial class AddSeriesKitsuId : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "KitsuId",
                table: "Series",
                type: "INTEGER",
                nullable: true);
        }

    }
}
