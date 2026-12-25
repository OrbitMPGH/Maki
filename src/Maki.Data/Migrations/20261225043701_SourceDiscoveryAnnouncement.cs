using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Maki.Data.Migrations
{
    /// <summary>
    /// Queues the one-off notice that Maki now looks for sources for series already in the library.
    /// Admins only (Permissions bit 1), since they are the ones who can fix a wrong match or switch the
    /// search off. No account on a fresh install is set up when this runs, so nobody there is shown it.
    /// </summary>
    public partial class SourceDiscoveryAnnouncement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(
                "INSERT OR IGNORE INTO UserSettings (UserId, \"Key\", Value) " +
                "SELECT Id, 'ui.sourcediscoveryannouncement', 'pending' FROM AspNetUsers " +
                "WHERE PendingSetup = 0 AND (Permissions & 1) != 0");

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("DELETE FROM UserSettings WHERE \"Key\" = 'ui.sourcediscoveryannouncement'");
    }
}
