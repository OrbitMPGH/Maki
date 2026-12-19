#nullable disable

namespace Maki.Data.Migrations
{
    public partial class RemoveSeriesMonitoredFlag : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Monitored",
                table: "Series");
        }

    }
}
