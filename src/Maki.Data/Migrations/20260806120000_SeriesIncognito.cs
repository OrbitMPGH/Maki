#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260806120000_SeriesIncognito")]
    public partial class SeriesIncognito : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Incognito",
                table: "Series",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

    }
}
