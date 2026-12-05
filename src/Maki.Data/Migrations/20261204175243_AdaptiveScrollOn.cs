using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maki.Data.Migrations
{
    /// <inheritdoc />
    public partial class AdaptiveScrollOn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Adaptive scrolling became the default; saved prefs stored the old default explicitly.
            const string flip = "json_set({0}, '$.adaptiveScroll', json('true'))";
            const string isOff = "CASE WHEN json_valid({0}) THEN json_extract({0}, '$.adaptiveScroll') END = 0";

            migrationBuilder.Sql(
                $"UPDATE \"UserSettings\" SET \"Value\" = {string.Format(flip, "\"Value\"")} " +
                $"WHERE \"Key\" = 'reader.prefs' AND {string.Format(isOff, "\"Value\"")};");
            migrationBuilder.Sql(
                $"UPDATE \"ReadingProfiles\" SET \"PrefsJson\" = {string.Format(flip, "\"PrefsJson\"")} " +
                $"WHERE {string.Format(isOff, "\"PrefsJson\"")};");
            migrationBuilder.Sql(
                $"UPDATE \"UserSeriesStates\" SET \"ReaderPrefsJson\" = {string.Format(flip, "\"ReaderPrefsJson\"")} " +
                $"WHERE \"ReaderPrefsJson\" IS NOT NULL AND {string.Format(isOff, "\"ReaderPrefsJson\"")};");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
