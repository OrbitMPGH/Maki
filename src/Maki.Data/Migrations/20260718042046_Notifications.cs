#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260718042046_Notifications")]
    public partial class Notifications : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Notifications",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Type = table.Column<int>(type: "INTEGER", nullable: false),
                    ConfigJson = table.Column<string>(type: "TEXT", nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    OnChapterDownloaded = table.Column<bool>(type: "INTEGER", nullable: false),
                    OnDownloadFailed = table.Column<bool>(type: "INTEGER", nullable: false),
                    OnNewChapterAvailable = table.Column<bool>(type: "INTEGER", nullable: false),
                    OnImportCompleted = table.Column<bool>(type: "INTEGER", nullable: false),
                    OnHealthIssue = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Notifications", x => x.Id);
                });
        }

    }
}
