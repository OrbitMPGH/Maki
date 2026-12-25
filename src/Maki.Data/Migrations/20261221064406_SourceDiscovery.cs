using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maki.Data.Migrations
{
    /// <inheritdoc />
    public partial class SourceDiscovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DiscoveredAt",
                table: "SourceMappings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ListingRetryAt",
                table: "SourceMappings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SourceMappingRejections",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SeriesId = table.Column<int>(type: "INTEGER", nullable: false),
                    SourceName = table.Column<string>(type: "TEXT", nullable: false),
                    SourceSeriesId = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceMappingRejections", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SourceMappingRejections_Series_SeriesId",
                        column: x => x.SeriesId,
                        principalTable: "Series",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SourceSearchStates",
                columns: table => new
                {
                    SeriesId = table.Column<int>(type: "INTEGER", nullable: false),
                    SourceName = table.Column<string>(type: "TEXT", nullable: false),
                    LastAttemptAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastOutcome = table.Column<int>(type: "INTEGER", nullable: false),
                    NoMatchStreak = table.Column<int>(type: "INTEGER", nullable: false),
                    FailureStreak = table.Column<int>(type: "INTEGER", nullable: false),
                    NextSearchAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceSearchStates", x => new { x.SeriesId, x.SourceName });
                    table.ForeignKey(
                        name: "FK_SourceSearchStates_Series_SeriesId",
                        column: x => x.SeriesId,
                        principalTable: "Series",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SourceMappingRejections_SeriesId_SourceName_SourceSeriesId",
                table: "SourceMappingRejections",
                columns: new[] { "SeriesId", "SourceName", "SourceSeriesId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SourceSearchStates_SourceName_NextSearchAt",
                table: "SourceSearchStates",
                columns: new[] { "SourceName", "NextSearchAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SourceMappingRejections");

            migrationBuilder.DropTable(
                name: "SourceSearchStates");

            migrationBuilder.DropColumn(
                name: "DiscoveredAt",
                table: "SourceMappings");

            migrationBuilder.DropColumn(
                name: "ListingRetryAt",
                table: "SourceMappings");
        }
    }
}
