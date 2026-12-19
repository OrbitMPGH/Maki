#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260929052533_MeasuredQualityWeights")]
    public partial class MeasuredQualityWeights : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CompressionWeight",
                table: "UpgradeProfiles",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ResolutionWeight",
                table: "UpgradeProfiles",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

    }
}
