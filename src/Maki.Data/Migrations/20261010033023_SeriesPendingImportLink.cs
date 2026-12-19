#nullable disable

namespace Maki.Data.Migrations
{
    public partial class SeriesPendingImportLink : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PendingImportLink",
                table: "Series",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PendingImportLink",
                table: "Series");
        }
    }
}