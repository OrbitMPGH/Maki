#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260923152705_HealthOperationErrorKey")]
    public partial class HealthOperationErrorKey : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ErrorKey",
                table: "HealthOperations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ErrorParamsJson",
                table: "HealthOperations",
                type: "TEXT",
                nullable: true);
        }

    }
}
