using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maki.Data.Migrations
{
    /// <inheritdoc />
    public partial class UpscaleFactor : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "UpscaleFactor",
                table: "SourceQualitySamples",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "UpscaleCheckedAtUtc",
                table: "ChapterFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "UpscaleFactor",
                table: "ChapterFiles",
                type: "REAL",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "UpscaleFactor",
                table: "SourceQualitySamples");

            migrationBuilder.DropColumn(
                name: "UpscaleCheckedAtUtc",
                table: "ChapterFiles");

            migrationBuilder.DropColumn(
                name: "UpscaleFactor",
                table: "ChapterFiles");
        }
    }
}
