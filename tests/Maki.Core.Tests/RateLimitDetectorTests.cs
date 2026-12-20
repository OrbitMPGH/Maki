namespace Maki.Core.Tests;
public class RateLimitDetectorTests {
    [Fact] public void Detects_RateLimitException_And_Keeps_RetryAfter() { var ex = new RateLimitException("slow down", Secs(30)); True(RateLimitDetector.IsRateLimit(ex, out var retryAfter)); Equal(Secs(30), retryAfter); }
    [Theory] [InlineData(TooManyRequests)]
    [InlineData(ServiceUnavailable)]
    public void Detects_Bare_HttpRequestException_With_RateLimit_Status(HttpStatusCode status) { var ex = new HttpRequestException("boom", null, status); True(RateLimitDetector.IsRateLimit(ex, out var retryAfter)); Null(retryAfter); }
    [Fact] public void Finds_RateLimit_Wrapped_In_Another_Exception() { var ex = new InvalidOperationException("sync failed", new RateLimitException("429", Secs(5))); True(RateLimitDetector.IsRateLimit(ex, out var retryAfter)); Equal(Secs(5), retryAfter); }
    [Fact] public void Finds_RateLimit_Inside_AggregateException() { var ex = new AggregateException(new InvalidOperationException("unrelated"), new RateLimitException("429", Secs(7))); True(RateLimitDetector.IsRateLimit(ex, out var retryAfter)); Equal(Secs(7), retryAfter); }
    [Theory] [InlineData(InternalServerError)]
    public void Ignores_Other_Http_Failures(HttpStatusCode status) { False(RateLimitDetector.IsRateLimit(new HttpRequestException("boom", null, status), out _)); }
    [Fact] public void Ignores_Unrelated_Exceptions() { False(RateLimitDetector.IsRateLimit(new InvalidOperationException("nope"), out _)); }
}
