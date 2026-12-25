using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maki.Data.Migrations
{
    /// <inheritdoc />
    public partial class TrackerStatePushed : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Rows from before may be from a push, so they count as one.
            migrationBuilder.AddColumn<bool>(
                name: "Pushed",
                table: "SeriesScrobbleStates",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "Pushed",
                table: "ScrobbleSyncStates",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Pushed",
                table: "SeriesScrobbleStates");

            migrationBuilder.DropColumn(
                name: "Pushed",
                table: "ScrobbleSyncStates");
        }
    }
}
