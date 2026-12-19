#nullable disable

namespace Maki.Data.Migrations
{
    public partial class ChapterNumberAsReal : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<double>(
                name: "Number",
                table: "Chapters",
                type: "REAL",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "TEXT",
                oldPrecision: 9,
                oldScale: 3,
                oldNullable: true);
        }

    }
}
