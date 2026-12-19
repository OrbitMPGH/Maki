#nullable disable

namespace Maki.Data.Migrations
{
    public partial class ProvisionalRating : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "ProvisionalAtChapter",
                table: "UserSeriesStates",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProvisionalRatedAt",
                table: "UserSeriesStates",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ProvisionalRating",
                table: "UserSeriesStates",
                type: "INTEGER",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ProvisionalAtChapter",
                table: "UserSeriesStates");

            migrationBuilder.DropColumn(
                name: "ProvisionalRatedAt",
                table: "UserSeriesStates");

            migrationBuilder.DropColumn(
                name: "ProvisionalRating",
                table: "UserSeriesStates");
        }
    }
}