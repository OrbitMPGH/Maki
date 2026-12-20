using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
namespace Maki.Api.Tests;
public class LoginRateLimiterTests {
    private sealed class Clock : TimeProvider { private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero); public override DateTimeOffset GetUtcNow() => _now; public void Advance(TimeSpan by) => _now += by; }
    private readonly Clock _time = new();
    private readonly LoginRateLimiter _limiter;
    public LoginRateLimiterTests() => _limiter = new LoginRateLimiter(_time);
    [Fact] public void The_eleventh_attempt_in_a_minute_is_refused_until_the_window_ends() {
        for (var i = 0; i < LoginRateLimiter.PermitLimit; i++) { True(_limiter.TryAcquire("10.0.0.1", out _)); }
        _time.Advance(Secs(20));
        False(_limiter.TryAcquire("10.0.0.1", out var retryAfter));
        Equal(Secs(40), retryAfter);
        _time.Advance(Secs(40));
        True(_limiter.TryAcquire("10.0.0.1", out _));
    }
    [Fact] public void One_address_spending_its_budget_leaves_another_untouched() {
        for (var i = 0; i < LoginRateLimiter.PermitLimit; i++) { _limiter.TryAcquire("10.0.0.1", out _); }
        False(_limiter.TryAcquire("10.0.0.1", out _));
        True(_limiter.TryAcquire("10.0.0.2", out _));
    }
    [Fact] public void Addresses_whose_window_ended_are_swept_by_a_later_attempt() {
        for (var i = 0; i < 50; i++) {
            _limiter.TryAcquire($"10.0.1.{i}", out _);
        }
        Equal(50, _limiter.TrackedAddresses);
        _time.Advance(LoginRateLimiter.Window);
        _limiter.TryAcquire("10.0.0.9", out _);
        Equal(1, _limiter.TrackedAddresses);
    }
    [Theory] [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("::1", "::1")]
    public void An_address_spends_from_its_normalised_bucket(string address, string key) { Equal(key, LoginRateLimiter.KeyFor(IPAddress.Parse(address))); }
}
