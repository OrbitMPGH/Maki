#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260917062430_RecommendationSentiment")]
    public partial class RecommendationSentiment : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Sentiment",
                table: "RecommendationFeedback",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

    }
}
