#nullable disable

namespace Maki.Data.Migrations
{
    public partial class AddChapterProgressPageOffset : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "PageOffset",
                table: "ChapterProgress",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PageOffset",
                table: "ChapterProgress");
        }
    }
}