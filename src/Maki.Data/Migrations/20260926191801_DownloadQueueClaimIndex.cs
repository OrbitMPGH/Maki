#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260926191801_DownloadQueueClaimIndex")]
    public partial class DownloadQueueClaimIndex : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_DownloadQueue_Protocol_Status_SortOrder_QueuedAt",
                table: "DownloadQueue",
                columns: new[] { "Protocol", "Status", "SortOrder", "QueuedAt" });
        }

    }
}
