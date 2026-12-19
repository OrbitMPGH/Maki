#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260718163202_SeriesRating")]
    public partial class SeriesRating : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Rating",
                table: "Series",
                type: "INTEGER",
                nullable: true);
        }

    }
}
