using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maki.Data.Migrations
{
    /// <inheritdoc />
    public partial class SourceReleases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SourceReleases",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SourceMappingId = table.Column<int>(type: "INTEGER", nullable: false),
                    Path = table.Column<string>(type: "TEXT", nullable: false),
                    Language = table.Column<string>(type: "TEXT", nullable: false),
                    SizeBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    UploadedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    VolumeStart = table.Column<int>(type: "INTEGER", nullable: true),
                    VolumeEnd = table.Column<int>(type: "INTEGER", nullable: true),
                    Contents = table.Column<int>(type: "INTEGER", nullable: false),
                    MarkersJson = table.Column<string>(type: "TEXT", nullable: true),
                    ContentsReadAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ContentsFailures = table.Column<int>(type: "INTEGER", nullable: false),
                    ContentsRetryAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FirstSeenAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceReleases", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SourceReleases_SourceMappings_SourceMappingId",
                        column: x => x.SourceMappingId,
                        principalTable: "SourceMappings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SourceReleases_Contents_VolumeStart",
                table: "SourceReleases",
                columns: new[] { "Contents", "VolumeStart" });

            migrationBuilder.CreateIndex(
                name: "IX_SourceReleases_SourceMappingId_Path",
                table: "SourceReleases",
                columns: new[] { "SourceMappingId", "Path" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SourceReleases");
        }
    }
}
