using Maki.Core.Entities;
using Maki.Core.Scrobbling;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

// Explicit UserId predicates: fresh background scopes bypass global query filters.
public class ScrobbleTokenStore(IServiceScopeFactory scopeFactory) : IScrobbleTokenStore
{
    public Task<ScrobbleToken?> GetAsync(int userId, string service, CancellationToken ct = default) =>
        scopeFactory.WithScopedDbAsync(db =>
            db.ScrobbleTokens.AsNoTracking().FirstOrDefaultAsync(t => t.UserId == userId && t.Service == service, ct));

    public Task SaveAsync(ScrobbleToken token, CancellationToken ct = default)
    {
        if (token.UserId == 0)
            throw new ArgumentException("A scrobble token must name the user it belongs to", nameof(token));

        return scopeFactory.WithScopedDbAsync(async db =>
        {
            var existing = await db.ScrobbleTokens
                .FirstOrDefaultAsync(t => t.UserId == token.UserId && t.Service == token.Service, ct);
            if (existing is null) db.ScrobbleTokens.Add(token);
            else
            {
                existing.AccessToken = token.AccessToken;
                existing.RefreshToken = token.RefreshToken;
                existing.ExpiresAt = token.ExpiresAt;
                existing.Username = token.Username;
            }
            await db.SaveChangesAsync(ct);
        });
    }

    public Task DeleteAsync(int userId, string service, CancellationToken ct = default) =>
        scopeFactory.WithScopedDbAsync(db =>
            db.ScrobbleTokens.Where(t => t.UserId == userId && t.Service == service).ExecuteDeleteAsync(ct));
}
