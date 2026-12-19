#nullable disable

namespace Maki.Data.Migrations
{
    public partial class UpscaleFactor : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "UpscaleFactor",
                table: "SourceQualitySamples",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "UpscaleCheckedAtUtc",
                table: "ChapterFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "UpscaleFactor",
                table: "ChapterFiles",
                type: "REAL",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "UpscaleFactor",
                table: "SourceQualitySamples");

            migrationBuilder.DropColumn(
                name: "UpscaleCheckedAtUtc",
                table: "ChapterFiles");

            migrationBuilder.DropColumn(
                name: "UpscaleFactor",
                table: "ChapterFiles");
        }
    }
}