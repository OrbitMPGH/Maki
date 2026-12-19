#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260906075109_RenameHealthAnalysisTiers")]
    public partial class RenameHealthAnalysisTiers : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "Deep",
                table: "HealthScans",
                newName: "Verify");

            migrationBuilder.RenameColumn(
                name: "DeepVersion",
                table: "HealthFiles",
                newName: "VerifiedVersion");
        }

    }
}
