#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260902005450_AddSourceMappingOrigin")]
    public partial class AddSourceMappingOrigin : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Origin",
                table: "SourceMappings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

    }
}
