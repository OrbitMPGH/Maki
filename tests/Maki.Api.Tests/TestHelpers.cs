using Maki.Api.Hubs; using Maki.Core.Download; using Maki.Core.Inbox; using Maki.Core.Indexers; using Maki.Core.Notifications; using Microsoft.AspNetCore.SignalR;
namespace Maki.Api.Tests;
internal static class TestSessions {
    public static Microsoft.AspNetCore.Http.HttpContext SignedInAt(DateTimeOffset at) {
        var properties = new Microsoft.AspNetCore.Authentication.AuthenticationProperties();
        properties.Items[Maki.Api.Auth.AccountCredentials.SignedInAtItem] =
            at.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var ticket = new Microsoft.AspNetCore.Authentication.AuthenticationTicket(new System.Security.Claims.ClaimsPrincipal(), properties, "test"); var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Features.Set<Microsoft.AspNetCore.Authentication.IAuthenticateResultFeature>(new ResultFeature { AuthenticateResult = Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(ticket) });
        return http;
    }
    private sealed class ResultFeature : Microsoft.AspNetCore.Authentication.IAuthenticateResultFeature {
        public Microsoft.AspNetCore.Authentication.AuthenticateResult? AuthenticateResult { get; set; }
    }
}
internal static class Wait {
    public static async Task UntilAsync(Func<bool> condition, string because, TimeSpan? timeout = null) {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition()) { Assert.True(DateTime.UtcNow < deadline, because); await Task.Delay(5); }
    }
    public static async Task UntilAsync(Func<Task<bool>> condition, string because, TimeSpan? timeout = null) {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!await condition()) { Assert.True(DateTime.UtcNow < deadline, because); await Task.Delay(5); }
    }
}
internal sealed class RecordingNotifications() : NotificationService(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), [], NullLogger<NotificationService>.Instance) {
    public List<(NotificationEventType Type, NotificationMessage Message)> Sent { get; } = [];
    public override void Dispatch(NotificationEventType type, NotificationMessage message) => Sent.Add((type, message));
}
internal sealed class RecordingInbox() : InboxService(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), null!, null!, null!, TimeProvider.System, NullLogger<InboxService>.Instance) {
    public List<(InboxEventType Type, InboxMessage Message, InboxAudience Audience)> Raised { get; } = [];
    public List<(InboxEventType Type, InboxMessage Message, int SeriesId)> RaisedForSeries { get; } = [];
    public override void Raise(InboxEventType type, InboxMessage message, InboxAudience audience) {
        lock (Raised) { Raised.Add((type, message, audience)); }
    }
    public override void RaiseForSeries(InboxEventType type, InboxMessage message, int seriesId) {
        lock (RaisedForSeries) { RaisedForSeries.Add((type, message, seriesId)); }
    }
    public int DurableRaiseFailures { get; set; }
    public override Task RaiseOrThrowAsync(InboxEventType type, InboxMessage message, InboxAudience audience, CancellationToken ct = default, IReadOnlyList<PushDevice>? pushDevices = null) { if (DurableRaiseFailures-- > 0) throw new InvalidOperationException("inbox write failed"); Raised.Add((type, message, audience)); return Task.CompletedTask; }
    public override Task RaiseAsync(InboxEventType type, InboxMessage message, InboxAudience audience, CancellationToken ct = default, IReadOnlyList<PushDevice>? pushDevices = null) { Raised.Add((type, message, audience)); return Task.CompletedTask; }
    public IServiceScopeFactory? Scopes { get; set; }
    public override async Task RaiseAlongsideAsync(InboxEventType type, InboxMessage message, InboxAudience audience, Action<Maki.Data.MakiDbContext> alongside, CancellationToken ct = default) {
        if (DurableRaiseFailures-- > 0) throw new InvalidOperationException("inbox write failed");
        if (Scopes is not null) { using var scope = Scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<Maki.Data.MakiDbContext>(); alongside(db); await db.SaveChangesAsync(ct); }
        lock (Raised) { Raised.Add((type, message, audience)); }
    }
}
internal sealed class TestCurrentUser(int userId, string userName = "test", MakiPermission permissions = MakiPermission.Admin, bool authenticated = true, bool allRootFolders = true, IReadOnlySet<int>? rootFolderIds = null, string maxContentRating = "erotica") : ICurrentUser {
    public bool IsAuthenticated { get; } = authenticated;
    public int UserId { get; } = userId;
    public string UserName { get; } = userName;
    public MakiPermission Permissions { get; } = permissions;
    public bool AllRootFolders { get; } = allRootFolders;
    public IReadOnlySet<int> RootFolderIds { get; } = rootFolderIds ?? new HashSet<int>();
    public string MaxContentRating { get; } = maxContentRating;
}
internal sealed class StoppedClock(DateTimeOffset now) : TimeProvider {
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}
internal static class Sources {
    public static SourceAvailability AllEnabled => new(new FakeAppSettings(), new SourceRegistry([]));
    public static SourceAvailability Disabled(params string[] names) => new(new FakeAppSettings().Set(SettingKeys.SourcesDisabled, string.Join(',', names)), new SourceRegistry([]));
    public static ChapterSourceResolver SingleChapterResolver(SourceAvailability? availability, params string[] sourceNames) {
        var fakes = sourceNames.Select(name => new FakeSource { Name = name, OnListChapters = _ => [new(name, "s", "1", "1", 1m, null, null, "en", null)] });
        return Resolver(new SourceRegistry(fakes), availability);
    }
    public static ChapterSourceResolver Resolver(SourceRegistry registry, SourceAvailability? availability = null, ChapterListingSchedule? listingSchedule = null) =>
        new(registry, availability ?? AllEnabled, new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance), new SourceOrderService(registry, TestQuality.Create(registry)), listingSchedule);
}
internal sealed class FakeAppSettings : IAppSettings {
    private readonly Dictionary<string, string> _values = new();
    public FakeAppSettings Set(string key, string value) { _values[key] = value; return this; }
    public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(_values.GetValueOrDefault(key));
    public Task SetAsync(string key, string? value, CancellationToken ct = default) {
        if (string.IsNullOrWhiteSpace(value)) { _values.Remove(key); }
        else { _values[key] = value; }
        return Task.CompletedTask;
    }
}
internal sealed class NoopHubContext : IHubContext<EventsHub> {
    public IHubClients Clients { get; } = new NoopHubClients();
    public IGroupManager Groups => throw new NotSupportedException("Not used by EventBroadcaster");
    private sealed class NoopHubClients : IHubClients {
        private static readonly IClientProxy Proxy = new NoopClientProxy();
        public IClientProxy All => Proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Client(string connectionId) => Proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
        public IClientProxy Group(string groupName) => Proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
        public IClientProxy User(string userId) => Proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
    }
    private sealed class NoopClientProxy : IClientProxy { public Task SendCoreAsync(string method, object?[] args, CancellationToken ct = default) => Task.CompletedTask; }
}
internal sealed class StubHttpClientFactory(string body, HttpStatusCode status = HttpStatusCode.OK) : IHttpClientFactory {
    public string? LastRequestUri { get; private set; }
    public HttpClient CreateClient(string name) => new(new Handler(this, body, status));
    private sealed class Handler(StubHttpClientFactory owner, string body, HttpStatusCode status) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            owner.LastRequestUri = request.RequestUri?.ToString();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
internal static class TestIndexers { public static IndexerRegistry Registry(IHttpClientFactory http) => new([new ProwlarrClient(http), new JackettClient(http, NullLogger<JackettClient>.Instance)]); }
internal sealed class FakeTorrentClient : ITorrentClient {
    public List<ClientTorrent> Torrents { get; } = [];
    public List<string> AddedLinks { get; } = [];
    public List<(byte[] File, string Hash)> AddedFiles { get; } = [];
    public string? HashToReturn { get; set; }
    public TorrentClientKind Kind => TorrentClientKind.QBittorrent;
    public bool UsesUsername => true;
    public string DefaultUrl => "http://localhost:8080";
    public Task PingAsync(TorrentClientSettings settings, CancellationToken ct = default) => Task.CompletedTask;
    public Task<string?> AddAsync(TorrentClientSettings settings, string magnetOrUrl, CancellationToken ct = default) { AddedLinks.Add(magnetOrUrl); return Task.FromResult(HashToReturn); }
    public Task AddFileAsync(TorrentClientSettings settings, byte[] torrent, string infoHash, CancellationToken ct = default) { AddedFiles.Add((torrent, infoHash)); return Task.CompletedTask; }
    public Exception? ListFailure { get; set; }
    public int ListCalls { get; private set; }
    public Action? OnList { get; set; }
    public Task<IReadOnlyList<ClientTorrent>> ListAsync(TorrentClientSettings settings, CancellationToken ct = default) {
        ListCalls++; OnList?.Invoke();
        return ListFailure is { } failure ? Task.FromException<IReadOnlyList<ClientTorrent>>(failure) : Task.FromResult<IReadOnlyList<ClientTorrent>>(Torrents.ToList());
    }
    public List<(string Hash, bool DeleteData)> Removed { get; } = [];
    public Exception? RemoveFailure { get; set; }
    public HashSet<string> OutsideLabel { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Task<TorrentRemoval> RemoveAsync(TorrentClientSettings settings, string hash, bool deleteData, CancellationToken ct = default) {
        if (RemoveFailure is { } failure) { return Task.FromException<TorrentRemoval>(failure); }
        if (OutsideLabel.Contains(hash)) { return Task.FromResult(TorrentRemoval.HeldOutsideLabel); }
        if (Torrents.RemoveAll(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)) == 0) { return Task.FromResult(TorrentRemoval.Absent); }
        Removed.Add((hash, deleteData)); return Task.FromResult(TorrentRemoval.Removed);
    }
    public TorrentSeedLimits? SeedLimits { get; set; } = TorrentSeedLimits.None;
    public Task<TorrentSeedLimits> GetSeedLimitsAsync(TorrentClientSettings settings, CancellationToken ct = default) => SeedLimits is { } limits ? Task.FromResult(limits) : Task.FromException<TorrentSeedLimits>(new TorrentClientException(TorrentClientFailure.Unreachable, "down"));
    public TorrentClientRegistry Registry() => new([this]);
}
internal static class TestRecycleBin {
    public static RecycleBinService For(Maki.Data.MakiDbContext db, IAppSettings? settings = null, RecycleBinMover? mover = null, ICurrentUser? user = null) => new(db, settings ?? new FakeAppSettings(), user ?? new TestCurrentUser(1), mover ?? new RecycleBinMover(), TimeProvider.System, NullLogger<RecycleBinService>.Instance);
}
internal static class TestDeletion { public static ChapterFileDeletion For(Maki.Data.MakiDbContext db, RecycleBinService? bin = null) => new(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), TimeProvider.System, bin ?? TestRecycleBin.For(db), NullLogger<ChapterFileDeletion>.Instance); }
