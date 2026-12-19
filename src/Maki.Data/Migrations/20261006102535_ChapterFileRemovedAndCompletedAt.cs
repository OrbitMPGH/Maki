#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20261006102535_ChapterFileRemovedAndCompletedAt")]
    public partial class ChapterFileRemovedAndCompletedAt : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "FileRemovedAt",
                table: "Chapters",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CompletedAt",
                table: "ChapterProgress",
                type: "TEXT",
                nullable: true);

            // UpdatedAt is the closest record of when an existing read finished. It can only be
            // later than the real completion, so anything timed off it errs towards waiting longer.
            migrationBuilder.Sql("UPDATE ChapterProgress SET CompletedAt = UpdatedAt WHERE Completed = 1;");
        }

    }
}
