#nullable disable

namespace Maki.Data.Migrations
{
    public partial class SeriesPrepareChapters : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PrepareChapters",
                table: "Series",
                type: "INTEGER",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PrepareChapters",
                table: "Series");
        }
    }
}