using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maki.Data.Migrations
{
    /// <inheritdoc />
    public partial class RequestPeople : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ReturnsAt",
                table: "SeriesRequests",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SeriesRequestPeople",
                columns: table => new
                {
                    RequestId = table.Column<int>(type: "INTEGER", nullable: false),
                    UserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Note = table.Column<string>(type: "TEXT", nullable: true),
                    Created = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SeriesRequestPeople", x => new { x.RequestId, x.UserId });
                    table.ForeignKey(
                        name: "FK_SeriesRequestPeople_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SeriesRequestPeople_SeriesRequests_RequestId",
                        column: x => x.RequestId,
                        principalTable: "SeriesRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Everybody who asked before this is on their own request, with the words they asked in.
            migrationBuilder.Sql("""
                INSERT INTO SeriesRequestPeople (RequestId, UserId, Note, Created)
                SELECT Id, UserId, Note, Created FROM SeriesRequests;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_SeriesRequestPeople_UserId",
                table: "SeriesRequestPeople",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SeriesRequestPeople");

            // In SQL: DropColumn rebuilds the table, which loses IX_SeriesRequests_Pending_Identity.
            migrationBuilder.Sql("ALTER TABLE SeriesRequests DROP COLUMN ReturnsAt;");
        }
    }
}
