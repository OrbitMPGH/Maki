#nullable disable

namespace Maki.Data.Migrations
{
    /// <summary>
    /// Queues the one-off "more appearance options" notice for everyone who already has an account,
    /// the same way <see cref="LanguageAnnouncement"/> did: the row is what makes the notice appear,
    /// so an account created after this release never gets one.
    /// </summary>
    [DbContext(typeof(MakiDbContext)), Migration("20260930054701_AppearanceAnnouncement")]
    public partial class AppearanceAnnouncement : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(
                "INSERT OR IGNORE INTO UserSettings (UserId, \"Key\", Value) " +
                "SELECT Id, 'ui.appearanceannouncement', 'pending' FROM AspNetUsers WHERE PendingSetup = 0");
    }
}
