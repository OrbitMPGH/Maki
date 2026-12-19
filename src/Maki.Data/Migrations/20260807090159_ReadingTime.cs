#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260807090159_ReadingTime")]
    public partial class ReadingTime : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ReadSeconds",
                table: "ChapterProgress",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ReportedSeconds",
                table: "ChapterProgress",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

    }
}
