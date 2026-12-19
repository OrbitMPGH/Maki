#nullable disable

namespace Maki.Data.Migrations
{
    public partial class ChapterFileSeriesCascade : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Rows orphaned by series deletions from before this FK existed would
            // violate the constraint the moment the table is rebuilt.
            migrationBuilder.Sql("DELETE FROM ChapterFiles WHERE SeriesId NOT IN (SELECT Id FROM Series);");

            migrationBuilder.AddForeignKey(
                name: "FK_ChapterFiles_Series_SeriesId",
                table: "ChapterFiles",
                column: "SeriesId",
                principalTable: "Series",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

    }
}
