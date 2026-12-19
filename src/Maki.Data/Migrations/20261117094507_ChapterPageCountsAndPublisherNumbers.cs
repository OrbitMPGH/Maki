#nullable disable

namespace Maki.Data.Migrations
{
    public partial class ChapterPageCountsAndPublisherNumbers : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PublisherNumbers",
                table: "SourceMappings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PageCount",
                table: "ChapterSourceLinks",
                type: "INTEGER",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PublisherNumbers",
                table: "SourceMappings");

            migrationBuilder.DropColumn(
                name: "PageCount",
                table: "ChapterSourceLinks");
        }
    }
}