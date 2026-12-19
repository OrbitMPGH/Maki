#nullable disable

namespace Maki.Data.Migrations
{
    public partial class SeriesRequestEdits : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "EditedAt",
                table: "SeriesRequests",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "EditedByUserId",
                table: "SeriesRequests",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "OriginalChapterEnd",
                table: "SeriesRequests",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "OriginalChapterStart",
                table: "SeriesRequests",
                type: "REAL",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SeriesRequests_EditedByUserId",
                table: "SeriesRequests",
                column: "EditedByUserId");

            migrationBuilder.AddForeignKey(
                name: "FK_SeriesRequests_AspNetUsers_EditedByUserId",
                table: "SeriesRequests",
                column: "EditedByUserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

    }
}
