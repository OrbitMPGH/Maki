#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20261008231827_ChapterProgressBulkMarked")]
    public partial class ChapterProgressBulkMarked : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "BulkMarked",
                table: "ChapterProgress",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

    }
}
