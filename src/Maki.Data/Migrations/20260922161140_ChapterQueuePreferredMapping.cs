#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260922161140_ChapterQueuePreferredMapping")]
    public partial class ChapterQueuePreferredMapping : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PreferredMappingId",
                table: "DownloadQueue",
                type: "INTEGER",
                nullable: true);
        }

    }
}
