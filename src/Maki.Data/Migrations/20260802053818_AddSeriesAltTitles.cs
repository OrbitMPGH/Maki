#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260802053818_AddSeriesAltTitles")]
    public partial class AddSeriesAltTitles : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AltTitles",
                table: "Series",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");
        }

    }
}
