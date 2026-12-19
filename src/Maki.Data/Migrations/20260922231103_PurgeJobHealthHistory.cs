#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260922231103_PurgeJobHealthHistory")]
    public partial class PurgeJobHealthHistory : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DELETE FROM "HealthHistory"
                WHERE "Kind" = 'job'
                  AND ("MessageKey" = 'health.check.jobSucceeded'
                       OR ("MessageKey" IS NULL AND "Message" LIKE '%last run succeeded'));
                """);
        }

    }
}
