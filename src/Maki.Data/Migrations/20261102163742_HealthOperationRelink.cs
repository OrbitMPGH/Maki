#nullable disable

namespace Maki.Data.Migrations
{
    public partial class HealthOperationRelink : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RelinkFileId",
                table: "HealthOperations",
                type: "INTEGER",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RelinkFileId",
                table: "HealthOperations");
        }
    }
}