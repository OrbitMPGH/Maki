#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260906061814_AddHealthAnalysisDepth")]
    public partial class AddHealthAnalysisDepth : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Deep",
                table: "HealthScans",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "DeepVersion",
                table: "HealthFiles",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

    }
}
