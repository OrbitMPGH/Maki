using Microsoft.EntityFrameworkCore.Metadata;
namespace Maki.Api.Tests;
public class QueryFilterCoverageTests {
    private static readonly string[] Unfiltered =
    ["AuthEvent", "HealthFile", "HealthHistory", "HealthOperation", "HealthScan", "IdentityUserClaim`1", "IdentityUserLogin`1", "IdentityUserToken`1", "ImportBatchFolder", "UserApiKey", "UserRootFolder"];
    [Fact] public void Every_user_owned_and_series_child_table_has_a_query_filter() {
        using var db = new TestDb();
        using var context = db.NewContext();
        string[] seriesChildren = ["Series", "Chapter", "ChapterFile", "SourceMapping", "DownloadQueueItem"];
        var unfiltered = context.Model.GetEntityTypes().Where(t => t.BaseType is null && !t.IsOwned()).Where(t => seriesChildren.Contains(t.ClrType.Name) || t.FindProperty("UserId") is not null || t.FindProperty("SeriesId") is not null || t.FindProperty("ChapterId") is not null).Where(t => !t.GetDeclaredQueryFilters().Any()).Select(t => t.ClrType.Name)
            .Order(StringComparer.Ordinal).ToList();
        Assert.Equal(Unfiltered, unfiltered);
    }
}
