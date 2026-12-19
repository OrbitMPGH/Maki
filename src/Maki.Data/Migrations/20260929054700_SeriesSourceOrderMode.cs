#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260929054700_SeriesSourceOrderMode")]
    public partial class SeriesSourceOrderMode : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SourceOrderMode",
                table: "Series",
                type: "INTEGER",
                nullable: true);
        }

    }
}
