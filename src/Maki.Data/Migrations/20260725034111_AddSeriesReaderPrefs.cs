#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260725034111_AddSeriesReaderPrefs")]
    public partial class AddSeriesReaderPrefs : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReaderPrefsJson",
                table: "Series",
                type: "TEXT",
                nullable: true);
        }

    }
}
