#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260710180630_SeriesNumberingClash")]
    public partial class SeriesNumberingClash : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "NumberingClash",
                table: "Series",
                type: "TEXT",
                nullable: true);
        }

    }
}
