namespace Maki.Api.Auth;

public class AdminGuard(MakiDbContext db) {
    // The check and the write that follows it are two statements, so two concurrent demotions could
    // each see the other admin and both commit. Every check-then-save that can remove an admin holds
    // this across both.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public static async Task<IDisposable> LockAsync(CancellationToken ct) {
        await Gate.WaitAsync(ct);
        return new Releaser();
    }

    private sealed class Releaser : IDisposable {
        private int _released;
        public void Dispose() {
            if (Interlocked.Exchange(ref _released, 1) == 0) Gate.Release();
        }
    }

    public async Task<bool> IsLastAdminAsync(int userId, CancellationToken ct) =>
        !await db.Users.AnyAsync(u => u.Id != userId && !u.Disabled && !u.PendingSetup && (u.Permissions & MakiPermission.Admin) != 0, ct);
}
