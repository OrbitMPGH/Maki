using Maki.Api.Logging;
using Serilog.Events;
namespace Maki.Api.Tests;
public class HttpRequestLogPolicyTests {
    private static readonly LoggingOptions Options = LoggingOptions.Defaults;
    private static LogEventLevel Level(string method, string path, int status = 200, double elapsedMs = 5, Exception? exception = null, LoggingOptions? options = null) {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.StatusCode = status;
        return HttpRequestLogPolicy.For(options ?? Options)(context, elapsedMs, exception);
    }
    [Theory] [InlineData("/api/v1/opds/root.xml", 200)]
    [InlineData("/api/v1/opds/chapter/9/page/1", 500)]
    public void Opds_never_reaches_the_log(string path, int status) { Equal(LogEventLevel.Verbose, Level("GET", path, status)); }
    [Theory] [InlineData("/signalr/events", 101)]
    [InlineData("/signalr/events", 200)]
    [InlineData("/anything", 101)]
    public void Long_lived_connections_are_not_slow_requests(string path, int status) { NotEqual(LogEventLevel.Warning, Level("GET", path, status, elapsedMs: Options.SlowRequestMs * 100)); }
    [Fact] public void A_throw_is_an_error_whatever_status_was_written() { Equal(LogEventLevel.Error, Level("GET", "/api/v1/series", exception: new InvalidOperationException())); }
    [Theory] [InlineData(400)]
    public void Client_errors_the_server_refused_are_warnings(int status) { Equal(LogEventLevel.Warning, Level("POST", "/api/v1/series", status: status)); }
    [Theory] [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(499)]
    public void Unauthenticated_and_missing_are_ordinary_traffic(int status) { Equal(LogEventLevel.Debug, Level("GET", "/api/v1/auth/me", status: status)); }
    [Fact] public void Mutations_are_the_record_of_who_changed_what() {
        Equal(LogEventLevel.Information, Level("POST", "/api/v1/series"));
        Equal(LogEventLevel.Information, Level("DELETE", "/api/v1/series/3"));
        Equal(LogEventLevel.Information, Level("PUT", "/api/v1/settings/library"));
        Equal(LogEventLevel.Information, Level("PATCH", "/api/v1/series/3"));
    }
    [Fact] public void Successful_reads_drop_to_debug() { Equal(LogEventLevel.Debug, Level("GET", "/api/v1/queue")); Equal(LogEventLevel.Debug, Level("GET", "/api/v1/inbox/unread-count")); Equal(LogEventLevel.Debug, Level("GET", "/api/v1/system/health")); }
    [Theory] [InlineData("/api/v1/mediacover/1036/cover.jpg")]
    [InlineData("/api/v1/reader/chapter/12/page/3")]
    [InlineData("/api/v1/reader/chapter/12/thumb/3")]
    [InlineData("/assets/index-a91f.js")]
    public void Bulk_reads_drop_below_debug(string path) { Equal(LogEventLevel.Verbose, Level("GET", path)); }
    [Fact] public void A_bulk_read_that_404s_stays_below_debug() { Equal(LogEventLevel.Verbose, Level("GET", "/api/v1/mediacover/1/cover.jpg", status: 404)); Equal(LogEventLevel.Verbose, Level("GET", "/favicon.ico", status: 404)); }
    [Fact] public void Reader_reads_that_are_not_images_stay_at_debug() { Equal(LogEventLevel.Debug, Level("GET", "/api/v1/reader/chapter/12/bookmarks")); Equal(LogEventLevel.Debug, Level("GET", "/api/v1/reader/chapter/12")); }
    [Fact] public void A_slow_request_is_a_warning_even_when_it_succeeded() { Equal(LogEventLevel.Warning, Level("GET", "/api/v1/series", elapsedMs: Options.SlowRequestMs)); Equal(LogEventLevel.Debug, Level("GET", "/api/v1/series", elapsedMs: Options.SlowRequestMs - 1)); }
    [Fact] public void A_slow_bulk_read_is_still_a_warning() { Equal(LogEventLevel.Warning, Level("GET", "/api/v1/mediacover/1/cover.jpg", elapsedMs: Options.SlowRequestMs)); }
    [Fact] public void Full_logs_every_request_at_information() {
        var full = Options with { HttpRequests = HttpRequestLogMode.Full };
        Equal(LogEventLevel.Information, Level("GET", "/api/v1/mediacover/1/cover.jpg", options: full));
        Equal(LogEventLevel.Information, Level("GET", "/api/v1/queue", options: full));
        Equal(LogEventLevel.Verbose, Level("GET", "/api/v1/opds/root.xml", options: full));
        Equal(LogEventLevel.Error, Level("GET", "/api/v1/series", status: 503, options: full));
    }
    [Fact] public void Off_keeps_failures_and_slow_requests_and_drops_the_rest() {
        var off = Options with { HttpRequests = HttpRequestLogMode.Off };
        Equal(LogEventLevel.Error, Level("GET", "/api/v1/series", status: 500, options: off));
        Equal(LogEventLevel.Warning, Level("POST", "/api/v1/series", status: 409, options: off));
        Equal(LogEventLevel.Warning, Level("GET", "/api/v1/series", elapsedMs: Options.SlowRequestMs, options: off));
        Equal(LogEventLevel.Verbose, Level("POST", "/api/v1/series", options: off));
        Equal(LogEventLevel.Verbose, Level("GET", "/api/v1/series", options: off));
    }
}
