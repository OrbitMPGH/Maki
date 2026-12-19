#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260831065659_WatchedChapters")]
    public partial class WatchedChapters : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Watched",
                table: "ChapterProgress",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

    }
}
