using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maki.Data.Migrations
{
    /// <inheritdoc />
    public partial class ResetSlicedStripHashes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Strips of pages these sites cut in slices, made when a slice could be read as a two-page spread;
            // the page check fetches them again.
            migrationBuilder.Sql(
                "UPDATE \"ChapterSourceLinks\" SET \"StripHashes\" = NULL WHERE \"StripHashes\" IS NOT NULL AND \"SourceMappingId\" IN " +
                "(SELECT \"Id\" FROM \"SourceMappings\" WHERE \"SourceName\" IN ('topmanhua', 'mangakakalot'));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
