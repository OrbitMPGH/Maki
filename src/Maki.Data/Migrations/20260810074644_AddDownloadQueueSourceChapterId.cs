#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260810074644_AddDownloadQueueSourceChapterId")]
    public partial class AddDownloadQueueSourceChapterId : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SourceChapterId",
                table: "DownloadQueue",
                type: "TEXT",
                nullable: true);
        }

    }
}
