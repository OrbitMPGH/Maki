#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260810070241_AddDownloadQueueSortOrder")]
    public partial class AddDownloadQueueSortOrder : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SortOrder",
                table: "DownloadQueue",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

    }
}
