#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260804205721_SeriesSourceMatchPending")]
    public partial class SeriesSourceMatchPending : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SourceMatchPending",
                table: "Series",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

    }
}
