#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260810144922_AddSeriesContentRating")]
    public partial class AddSeriesContentRating : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ContentRating",
                table: "Series",
                type: "TEXT",
                nullable: true);
        }

    }
}
