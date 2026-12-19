#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20261111214516_VolumeFirst")]
    public partial class VolumeFirst : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "VolumeFirst",
                table: "TorrentProposals",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "VolumeFirstPendingAt",
                table: "Series",
                type: "TEXT",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "VolumeFirst",
                table: "TorrentProposals");

            migrationBuilder.DropColumn(
                name: "VolumeFirstPendingAt",
                table: "Series");
        }
    }
}