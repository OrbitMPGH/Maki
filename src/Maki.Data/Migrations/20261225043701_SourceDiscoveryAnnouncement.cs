using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maki.Data.Migrations
{
    /// <summary>
    /// Queues the one-off notice that Maki now looks for sources for series already in the library.
    /// Admins only (Permissions bit 1), since only they can switch the search off. A fresh install has just
    /// the unclaimed first account and no series when this runs, so nobody there is shown it; the same
    /// account beside a library is an upgrade from before accounts existed, and does get it.
    /// </summary>
    public partial class SourceDiscoveryAnnouncement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(
                "INSERT OR IGNORE INTO UserSettings (UserId, \"Key\", Value) " +
                "SELECT Id, 'ui.sourcediscoveryannouncement', 'pending' FROM AspNetUsers " +
                "WHERE (Permissions & 1) != 0 AND (PendingSetup = 0 OR EXISTS (SELECT 1 FROM Series))");

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("DELETE FROM UserSettings WHERE \"Key\" = 'ui.sourcediscoveryannouncement'");
    }
}
