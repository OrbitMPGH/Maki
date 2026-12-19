#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20261006150824_SeriesReadFileCleanup")]
    public partial class SeriesReadFileCleanup : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ReadFileCleanup",
                table: "Series",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

    }
}
