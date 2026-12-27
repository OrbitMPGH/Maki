using Maki.Api.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class KavitaProgressPusherOrderTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private sealed class Recording(IServiceScopeFactory scopes, SettingsService settings) : KavitaProgressPusher(
        scopes, settings, new UserSettingsStoreService(scopes), new KavitaUserResolver(scopes, settings), null!, null!,
        NullLogger<KavitaProgressPusher>.Instance)
    {
        private int _running;
        public List<int> Sent { get; } = [];
        public bool Overlapped { get; private set; }
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal override async Task PushAsync(int userId, int seriesId, IReadOnlyCollection<int> chapterIds, CancellationToken ct)
        {
            Overlapped |= Interlocked.Increment(ref _running) > 1;
            await Task.Delay(5, ct);
            Sent.AddRange(chapterIds);
            Interlocked.Decrement(ref _running);
            if (Sent.Count == 20)
            {
                Done.SetResult();
            }

            if (chapterIds.Contains(3))
            {
                throw new HttpRequestException("Kavita is away");
            }
        }
    }

    [Fact]
    public async Task Pushes_go_out_one_at_a_time_in_the_order_they_were_queued()
    {
        var pusher = new Recording(_db.ScopeFactory(), new SettingsService(_db.ScopeFactory()));

        for (var n = 1; n <= 20; n++)
        {
            pusher.QueuePush(1, 1, [n]);
        }

        await pusher.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pusher.Overlapped);
        Assert.Equal(Enumerable.Range(1, 20), pusher.Sent);
    }
}
