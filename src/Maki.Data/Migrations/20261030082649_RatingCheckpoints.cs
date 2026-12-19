#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20261030082649_RatingCheckpoints")]
    public partial class RatingCheckpoints : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastRatingCheckpointAt",
                table: "UserSeriesStates",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PendingRatingCheckpoint",
                table: "UserSeriesStates",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "RatingCheckpointsSeen",
                table: "UserSeriesStates",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "RatingPromptDismissals",
                table: "UserSeriesStates",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastRatingCheckpointAt",
                table: "UserSeriesStates");

            migrationBuilder.DropColumn(
                name: "PendingRatingCheckpoint",
                table: "UserSeriesStates");

            migrationBuilder.DropColumn(
                name: "RatingCheckpointsSeen",
                table: "UserSeriesStates");

            migrationBuilder.DropColumn(
                name: "RatingPromptDismissals",
                table: "UserSeriesStates");
        }
    }
}