#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260825094146_AddSeriesPublisher")]
    public partial class AddSeriesPublisher : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Publisher",
                table: "Series",
                type: "TEXT",
                nullable: true);
        }

    }
}
