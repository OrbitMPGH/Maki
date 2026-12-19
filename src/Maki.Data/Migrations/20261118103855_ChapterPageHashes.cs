#nullable disable

namespace Maki.Data.Migrations
{
    public partial class ChapterPageHashes : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PageHashes",
                table: "ChapterSourceLinks",
                type: "TEXT",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PageHashes",
                table: "ChapterSourceLinks");
        }
    }
}