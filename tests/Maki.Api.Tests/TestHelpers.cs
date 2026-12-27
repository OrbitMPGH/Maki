using System.Collections.Concurrent;
using System.Net;
using Maki.Api.Hubs;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Download;
using Maki.Core.Inbox;
using Maki.Core.Indexers;
using Maki.Core.Notifications;
using Maki.Core.Security;
using Maki.Core.Sources;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>A request as the authentication middleware leaves it for a session cookie that signed in at a given time.</summary>
internal static class TestSessions
{
    public static Microsoft.AspNetCore.Http.HttpContext SignedInAt(DateTimeOffset at)
    {
        var properties = new Microsoft.AspNetCore.Authentication.AuthenticationProperties();
        properties.Items[Maki.Api.Auth.AccountCredentials.SignedInAtItem] =
            at.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var ticket = new Microsoft.AspNetCore.Authentication.AuthenticationTicket(
            new System.Security.Claims.ClaimsPrincipal(), properties, "test");
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Features.Set<Microsoft.AspNetCore.Authentication.IAuthenticateResultFeature>(
            new ResultFeature { AuthenticateResult = Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(ticket) });
        return http;
    }

    private sealed class ResultFeature : Microsoft.AspNetCore.Authentication.IAuthenticateResultFeature
    {
        public Microsoft.AspNetCore.Authentication.AuthenticateResult? AuthenticateResult { get; set; }
    }
}

internal static class Wait
{
    /// <summary>
    /// Polls until <paramref name="condition"/> holds, for state a background task reaches with no
    /// task to await. Fails after <paramref name="timeout"/>, ten seconds unless given.
    /// </summary>
    public static async Task UntilAsync(Func<bool> condition, string because, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(5);
        }
    }

    /// <inheritdoc cref="UntilAsync(Func{bool}, string, TimeSpan?)"/>
    public static async Task UntilAsync(Func<Task<bool>> condition, string because, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(5);
        }
    }
}

/// <summary>
/// A <see cref="NotificationService"/> that records dispatches instead of sending them — the real
/// <c>Dispatch</c> is fire-and-forget, which a test can't await.
/// </summary>
internal sealed class RecordingNotifications() : NotificationService(
    new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
    [],
    NullLogger<NotificationService>.Instance)
{
    public List<(NotificationEventType Type, NotificationMessage Message)> Sent { get; } = [];

    public override void Dispatch(NotificationEventType type, NotificationMessage message) =>
        Sent.Add((type, message));
}

/// <summary>
/// An <see cref="InboxService"/> that records raises instead of writing them — the real
/// <c>Raise</c> is fire-and-forget over its own scope, which a test can neither await nor observe.
/// </summary>
internal sealed class RecordingInbox() : InboxService(
    new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
    null!,
    null!,
    null!,
    TimeProvider.System,
    NullLogger<InboxService>.Instance)
{
    public List<(InboxEventType Type, InboxMessage Message, InboxAudience Audience)> Raised { get; } = [];

    /// <summary>Series raises land here with the audience unresolved — the resolution is a DB concern.</summary>
    public List<(InboxEventType Type, InboxMessage Message, int SeriesId)> RaisedForSeries { get; } = [];

    // Background work raises from its own thread, so the lists are locked on themselves.
    public override void Raise(InboxEventType type, InboxMessage message, InboxAudience audience)
    {
        lock (Raised)
        {
            Raised.Add((type, message, audience));
        }
    }

    public override void RaiseForSeries(InboxEventType type, InboxMessage message, int seriesId)
    {
        lock (RaisedForSeries)
        {
            RaisedForSeries.Add((type, message, seriesId));
        }
    }

    /// <summary>How many <see cref="RaiseOrThrowAsync"/> calls fail before they succeed, as a database write that errors would.</summary>
    public int DurableRaiseFailures { get; set; }

    public override Task RaiseOrThrowAsync(
        InboxEventType type, InboxMessage message, InboxAudience audience, CancellationToken ct = default,
        IReadOnlyList<PushDevice>? pushDevices = null)
    {
        if (DurableRaiseFailures-- > 0) throw new InvalidOperationException("inbox write failed");
        Raised.Add((type, message, audience));
        return Task.CompletedTask;
    }

    public override Task RaiseAsync(
        InboxEventType type, InboxMessage message, InboxAudience audience, CancellationToken ct = default,
        IReadOnlyList<PushDevice>? pushDevices = null)
    {
        Raised.Add((type, message, audience));
        return Task.CompletedTask;
    }

    /// <summary>Where <see cref="RaiseAlongsideAsync"/> saves the change it carries; nowhere when null.</summary>
    public IServiceScopeFactory? Scopes { get; set; }

    public override async Task RaiseAlongsideAsync(
        InboxEventType type, InboxMessage message, InboxAudience audience, Action<Maki.Data.MakiDbContext> alongside,
        CancellationToken ct = default)
    {
        if (DurableRaiseFailures-- > 0) throw new InvalidOperationException("inbox write failed");
        if (Scopes is not null)
        {
            using var scope = Scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<Maki.Data.MakiDbContext>();
            alongside(db);
            await db.SaveChangesAsync(ct);
        }

        lock (Raised)
        {
            Raised.Add((type, message, audience));
        }
    }
}

/// <summary>
/// An <see cref="ICurrentUser"/> for controllers that take one. Several older test files carry their
/// own private copy of this; new tests should use this one.
/// </summary>
internal sealed class TestCurrentUser(
    int userId,
    string userName = "test",
    MakiPermission permissions = MakiPermission.Admin,
    bool authenticated = true,
    bool allRootFolders = true,
    IReadOnlySet<int>? rootFolderIds = null,
    string maxContentRating = "erotica") : ICurrentUser
{
    // Defaults to true because almost every test wants a signed-in caller. Settable for the few
    // that care what happens to an anonymous request.
    public bool IsAuthenticated { get; } = authenticated;
    public int UserId { get; } = userId;
    public string UserName { get; } = userName;
    public MakiPermission Permissions { get; } = permissions;
    public bool AllRootFolders { get; } = allRootFolders;
    public IReadOnlySet<int> RootFolderIds { get; } = rootFolderIds ?? new HashSet<int>();
    public string MaxContentRating { get; } = maxContentRating;
}

/// <summary>A hand-wound clock for services that take a <see cref="TimeProvider"/>.</summary>
internal sealed class StoppedClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// <see cref="SourceAvailability"/> over a settings store with nothing disabled — the default
/// for tests that don't exercise the global source switch. Pass a seeded
/// <see cref="FakeAppSettings"/> to <c>new SourceAvailability(...)</c> to disable one.
/// </summary>
internal static class Sources
{
    // Empty registry: the language-default pass in SourceAvailability only iterates registered
    // sources, so an empty one leaves these two helpers exactly as advertised — nothing gets
    // disabled by the pass that a test didn't ask for.
    public static SourceAvailability AllEnabled => new(new FakeAppSettings(), new SourceRegistry([]));

    public static SourceAvailability Disabled(params string[] names) =>
        new(
            new FakeAppSettings().Set(SettingKeys.SourcesDisabled, string.Join(',', names)),
            new SourceRegistry([]));

    /// <summary>
    /// A resolver whose named sources all report a single chapter numbered 1 — enough for tests that
    /// only care which mapping got picked, not real per-chapter matching against a source's catalog.
    /// </summary>
    public static ChapterSourceResolver SingleChapterResolver(SourceAvailability? availability, params string[] sourceNames)
    {
        var fakes = sourceNames.Select(name => new FakeSource
        {
            Name = name,
            OnListChapters = _ => [new(name, "s", "1", "1", 1m, null, null, "en", null)]
        });
        return Resolver(new SourceRegistry(fakes), availability);
    }

    /// <summary>
    /// A resolver over the given registry, with a private chapter-list cache. Tests that count
    /// <see cref="FakeSource.ListCalls"/> need their own cache instance or one test's listing
    /// satisfies the next one's.
    /// </summary>
    public static ChapterSourceResolver Resolver(SourceRegistry registry, SourceAvailability? availability = null,
        ChapterListingSchedule? listingSchedule = null) =>
        new(registry, availability ?? AllEnabled,
            new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            new SourceOrderService(registry, TestQuality.Create(registry)), listingSchedule);
}

/// <summary>In-memory <see cref="IAppSettings"/> — a dictionary, no DB.</summary>
internal sealed class FakeAppSettings : IAppSettings
{
    private readonly Dictionary<string, string> _values = new();

    public FakeAppSettings Set(string key, string value)
    {
        _values[key] = value;
        return this;
    }

    public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(_values.GetValueOrDefault(key));

    public Task SetAsync(string key, string? value, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            _values.Remove(key);
        }
        else
        {
            _values[key] = value;
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// An <see cref="IHubContext{EventsHub}"/> that swallows every send — for services under test that take
/// an <see cref="EventBroadcaster"/> as a dependency they don't otherwise care about.
/// </summary>
internal sealed class NoopHubContext : IHubContext<EventsHub>
{
    private readonly ConcurrentQueue<object?> _sent = new();

    public NoopHubContext() => Clients = new NoopHubClients(_sent);

    /// <summary>The payloads that went nowhere, in order.</summary>
    public IEnumerable<object?> Sent => _sent;

    public IHubClients Clients { get; }
    public IGroupManager Groups => throw new NotSupportedException("Not used by EventBroadcaster");

    private sealed class NoopHubClients(ConcurrentQueue<object?> sent) : IHubClients
    {
        private readonly IClientProxy Proxy = new NoopClientProxy(sent);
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

    private sealed class NoopClientProxy(ConcurrentQueue<object?> sent) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken ct = default)
        {
            sent.Enqueue(args.FirstOrDefault());
            return Task.CompletedTask;
        }
    }
}

/// <summary>An <see cref="IHttpClientFactory"/> whose clients answer every request with one canned body.</summary>
internal sealed class StubHttpClientFactory(string body, HttpStatusCode status = HttpStatusCode.OK) : IHttpClientFactory
{
    public string? LastRequestUri { get; private set; }

    public HttpClient CreateClient(string name) => new(new Handler(this, body, status));

    private sealed class Handler(StubHttpClientFactory owner, string body, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            owner.LastRequestUri = request.RequestUri?.ToString();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}

/// <summary>Both real indexer clients over one stubbed HTTP factory.</summary>
internal static class TestIndexers
{
    public static IndexerRegistry Registry(IHttpClientFactory http) =>
        new([new ProwlarrClient(http), new JackettClient(http, NullLogger<JackettClient>.Instance)]);
}

/// <summary>An <see cref="ITorrentClient"/> that records adds and lists <see cref="Torrents"/>.</summary>
internal sealed class FakeTorrentClient : ITorrentClient
{
    public List<ClientTorrent> Torrents { get; } = [];

    public List<string> AddedLinks { get; } = [];

    public List<(byte[] File, string Hash)> AddedFiles { get; } = [];

    /// <summary>What <see cref="AddAsync"/> answers, as a client that reports the hash would.</summary>
    public string? HashToReturn { get; set; }

    public TorrentClientKind Kind => TorrentClientKind.QBittorrent;

    public bool UsesUsername => true;

    public string DefaultUrl => "http://localhost:8080";

    public Task PingAsync(TorrentClientSettings settings, CancellationToken ct = default) => Task.CompletedTask;

    public Task<string?> AddAsync(TorrentClientSettings settings, string magnetOrUrl, CancellationToken ct = default)
    {
        AddedLinks.Add(magnetOrUrl);
        return Task.FromResult(HashToReturn);
    }

    public Task AddFileAsync(TorrentClientSettings settings, byte[] torrent, string infoHash, CancellationToken ct = default)
    {
        AddedFiles.Add((torrent, infoHash));
        return Task.CompletedTask;
    }

    /// <summary>Thrown by <see cref="ListAsync"/> when set, as a client that is down would.</summary>
    public Exception? ListFailure { get; set; }

    public int ListCalls { get; private set; }

    /// <summary>Runs inside <see cref="ListAsync"/>: what changed while the poll waited on the client.</summary>
    public Action? OnList { get; set; }

    public Task<IReadOnlyList<ClientTorrent>> ListAsync(TorrentClientSettings settings, CancellationToken ct = default)
    {
        ListCalls++;
        OnList?.Invoke();
        return ListFailure is { } failure
            ? Task.FromException<IReadOnlyList<ClientTorrent>>(failure)
            : Task.FromResult<IReadOnlyList<ClientTorrent>>(Torrents.ToList());
    }

    /// <summary>What <see cref="ListFilesAsync"/> answers per hash; null for one not listed here.</summary>
    public Dictionary<string, IReadOnlyList<string>> Files { get; } = [];

    public Task<IReadOnlyList<string>?> ListFilesAsync(TorrentClientSettings settings, string hash, CancellationToken ct = default) =>
        Task.FromResult(Files.GetValueOrDefault(hash));

    public List<(string Hash, bool DeleteData)> Removed { get; } = [];

    /// <summary>Thrown by <see cref="RemoveAsync"/> when set, as a client that is down would.</summary>
    public Exception? RemoveFailure { get; set; }

    /// <summary>Hashes the user moved to another category: <see cref="RemoveAsync"/> leaves them alone.</summary>
    public HashSet<string> OutsideLabel { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<TorrentRemoval> RemoveAsync(
        TorrentClientSettings settings, string hash, bool deleteData, CancellationToken ct = default)
    {
        if (RemoveFailure is { } failure)
        {
            return Task.FromException<TorrentRemoval>(failure);
        }

        if (OutsideLabel.Contains(hash))
        {
            return Task.FromResult(TorrentRemoval.HeldOutsideLabel);
        }

        if (Torrents.RemoveAll(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)) == 0)
        {
            return Task.FromResult(TorrentRemoval.Absent);
        }

        Removed.Add((hash, deleteData));
        return Task.FromResult(TorrentRemoval.Removed);
    }

    /// <summary>What <see cref="GetSeedLimitsAsync"/> answers; null throws as an unreachable client would.</summary>
    public TorrentSeedLimits? SeedLimits { get; set; } = TorrentSeedLimits.None;

    public Task<TorrentSeedLimits> GetSeedLimitsAsync(TorrentClientSettings settings, CancellationToken ct = default) =>
        SeedLimits is { } limits
            ? Task.FromResult(limits)
            : Task.FromException<TorrentSeedLimits>(new TorrentClientException(TorrentClientFailure.Unreachable, "down"));

    public TorrentClientRegistry Registry() => new([this]);
}

/// <summary>A <see cref="RecycleBinService"/> over <paramref name="db"/> for services under test that bin files.</summary>
internal static class TestRecycleBin
{
    public static RecycleBinService For(
        Maki.Data.MakiDbContext db, IAppSettings? settings = null, RecycleBinMover? mover = null, ICurrentUser? user = null) =>
        new(db, settings ?? new FakeAppSettings(), user ?? new TestCurrentUser(1), mover ?? new RecycleBinMover(),
            TimeProvider.System, NullLogger<RecycleBinService>.Instance);
}

internal static class TestDeletion
{
    public static ChapterFileDeletion For(Maki.Data.MakiDbContext db, RecycleBinService? bin = null) =>
        new(db, new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance), TimeProvider.System,
            bin ?? TestRecycleBin.For(db), NullLogger<ChapterFileDeletion>.Instance);
}
