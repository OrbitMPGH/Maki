#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260929064848_UpgradeProfileDescription")]
    public partial class UpgradeProfileDescription : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "UpgradeProfiles",
                type: "TEXT",
                nullable: true);
        }

    }
}
