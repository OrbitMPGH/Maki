namespace Maki.Api.Auth;

public class AuthEventLogger(MakiDbContext db, TimeProvider clock) {
    const int MaxRows = 5000;
    public async Task LogAsync(
        AuthEventType type, string userName, int? userId = null, HttpContext? context = null, string? detail = null,
        CancellationToken ct = default) {
        db.AuthEvents.Add(new AuthEvent {
            Timestamp = clock.GetUtcNow().UtcDateTime,
            Type = type,
            UserId = userId,

            UserName = Truncate(userName, 256) ?? "",
            ClientIp = context?.Connection.RemoteIpAddress?.ToString(),

            UserAgent = Truncate(context?.Request.Headers.UserAgent.FirstOrDefault(), 256),
            Detail = detail
        });
        await db.SaveChangesAsync(ct);

        await db.Database.ExecuteSqlRawAsync($"DELETE FROM AuthEvents WHERE Id <= (SELECT MAX(Id) FROM AuthEvents) - {MaxRows}", ct);
    }

    static string? Truncate(string? value, int max) => value is null || value.Length <= max ? value : value[..max];
}
