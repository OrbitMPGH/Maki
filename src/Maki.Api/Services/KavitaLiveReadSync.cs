using Microsoft.AspNetCore.SignalR.Client;

namespace Maki.Api.Services;

public enum KavitaLiveStatus { Off, Connecting, Connected, NotAdmin, Unreachable }
public class KavitaLiveReadSync(
    SettingsService settings, IUserSettingsStore userSettings, KavitaUserResolver kavitaUser, KavitaClient kavita,
    KavitaReadImportService readImport, EventBroadcaster events, ILogger<KavitaLiveReadSync> logger,
    KavitaLiveCoverage? coverage = null) : BackgroundService {
    static readonly TimeSpan CheckInterval = Secs(15);
    static readonly TimeSpan RetryAfter = Mins(1);
    static readonly TimeSpan NotAdminRetryAfter = Mins(10);
    static readonly TimeSpan Quiet = Secs(3);
    static readonly TimeSpan MaxWait = Secs(15);
    static readonly TimeSpan FailureBackoff = Secs(10);
    const int MaxAttempts = 3;
    internal record Target(string Url, string ApiKey, int UserId);
    readonly record struct Pending(DateTime First, DateTime Last, int Attempts = 0, DateTime NotBefore = default);
    readonly ConcurrentDictionary<int, Pending> _pending = new();
    readonly SemaphoreSlim _wake = new(0);
    HubConnection? _connection;
    DateTime _retryAt;
    DateTime _reconcileAt;
    internal Target? Active { get; set; }
    public KavitaLiveStatus Status { get; internal set; }
    internal int PendingCount => _pending.Count;
    public void Nudge() {
        _retryAt = DateTime.MinValue;
        _reconcileAt = DateTime.MinValue;
        Wake();
    }

    internal void Enqueue(int kavitaSeriesId, DateTime now) =>
        _pending.AddOrUpdate(kavitaSeriesId, new Pending(now, now), (_, prev) => prev with { Last = now });
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            while (!stoppingToken.IsCancellationRequested) {
                try {
                    if (UtcNow >= _reconcileAt) {
                        _reconcileAt = UtcNow + CheckInterval;
                        await ReconcileAsync(stoppingToken);
                    }
                    await FlushAsync(stoppingToken);
                } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; } catch (Exception e) { logger.LogWarning(e, "Kavita live read sync failed"); }
                var busy = !_pending.IsEmpty && Status == KavitaLiveStatus.Connected;
                await _wake.WaitAsync(busy ? Secs(1) : CheckInterval, stoppingToken);
            }
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { } finally { await DisconnectAsync(); }
    }

    async Task ReconcileAsync(CancellationToken ct) {
        var desired = await DesiredAsync(ct);
        if (desired is null) {
            await DisconnectAsync();
            Active = null;
            _pending.Clear();
            Status = KavitaLiveStatus.Off;
            return;
        }
        if (desired != Active) {
            await DisconnectAsync();
            Active = desired;
            _pending.Clear();
            _retryAt = DateTime.MinValue;
        }
        if (_connection is { State: not HubConnectionState.Disconnected } || UtcNow < _retryAt) return;
        await ConnectAsync(desired, ct);
    }

    async Task<Target?> DesiredAsync(CancellationToken ct) {
        var url = await settings.GetAsync(KavitaUrl, ct);
        var apiKey = await settings.GetAsync(KavitaApiKey, ct);
        if (Blank(url) || Blank(apiKey)) return null;
        if (await kavitaUser.ResolveAsync(ct) is not { } userId ||
            await userSettings.GetAsync(userId, ReaderPullFromKavita, ct) != "true")
            return null;
        return new Target(url, apiKey, userId);
    }

    async Task ConnectAsync(Target target, CancellationToken ct) {
        await DisconnectAsync();
        Status = KavitaLiveStatus.Connecting;
        KavitaLiveEvents.TokenIdentity? identity;
        try {
            identity = KavitaLiveEvents.ReadToken(await kavita.GetAccessTokenAsync(target.Url, target.ApiKey, force: true, ct));
        } catch (Exception e) when (e is not OperationCanceledException) {
            logger.LogWarning("Kavita live read sync could not authenticate: {Error}", e.Message);
            Status = KavitaLiveStatus.Unreachable;
            _retryAt = UtcNow + RetryAfter;
            return;
        }
        if (identity is null) {
            Status = KavitaLiveStatus.Unreachable;
            _retryAt = UtcNow + RetryAfter;
            return;
        }
        if (!identity.Value.IsAdmin) {
            Status = KavitaLiveStatus.NotAdmin;
            _retryAt = UtcNow + NotAdminRetryAfter;
            return;
        }
        var kavitaUserId = identity.Value.UserId;
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(new Uri(target.Url.TrimEnd('/') + "/"), "hubs/messages"), o =>
                o.AccessTokenProvider = async () =>
                    await kavita.GetAccessTokenAsync(target.Url, target.ApiKey, force: false, CancellationToken.None))
            .WithAutomaticReconnect()
            .Build();
        connection.On<JsonElement>(KavitaLiveEvents.ProgressEvent, message => {
            if (KavitaLiveEvents.SeriesIdFor(message, kavitaUserId) is { } seriesId) {
                coverage?.Saw(seriesId);
                Enqueue(seriesId, UtcNow);
                Wake();
            }
        });

        connection.Reconnecting += _ => {
            if (ReferenceEquals(_connection, connection)) {
                Status = KavitaLiveStatus.Connecting;
                coverage?.Disconnected();
            }
            return Task.CompletedTask;
        };
        connection.Reconnected += _ => {
            if (ReferenceEquals(_connection, connection)) {
                Status = KavitaLiveStatus.Connected;
                coverage?.Connected();
            }
            return Task.CompletedTask;
        };
        connection.Closed += _ => {
            if (ReferenceEquals(_connection, connection)) {
                Status = KavitaLiveStatus.Unreachable;
                coverage?.Disconnected();
                _retryAt = UtcNow + RetryAfter;
                Wake();
            }
            return Task.CompletedTask;
        };
        _connection = connection;
        try {
            await connection.StartAsync(ct);
            Status = KavitaLiveStatus.Connected;
            coverage?.Connected();
            logger.LogInformation("Listening to Kavita for reading progress");
        } catch (Exception e) when (e is not OperationCanceledException) {
            logger.LogWarning("Kavita live read sync could not connect: {Error}", e.Message);
            Status = KavitaLiveStatus.Unreachable;
            _retryAt = UtcNow + RetryAfter;
        }
    }

    internal async Task FlushAsync(CancellationToken ct, DateTime? at = null) {

        if (Active is not { } target || Status != KavitaLiveStatus.Connected) return;
        var now = at ?? UtcNow;
        foreach (var entry in _pending) {
            var pending = entry.Value;
            if (now < pending.NotBefore || (now - pending.Last < Quiet && now - pending.First < MaxWait)) continue;

            if (!_pending.TryRemove(entry)) continue;
            try {
                var result = await readImport.MarkSeriesAsync(target.UserId, target.Url, target.ApiKey, entry.Key, ct);
                if (result is { Marked: > 0 } r) {
                    logger.LogInformation("Marked {Count} chapter(s) read from Kavita for series {SeriesId}", r.Marked, r.SeriesId);
                    await events.ReadProgressChanged(target.UserId, r.SeriesId);
                }
            } catch (Exception e) when (e is not OperationCanceledException) {
                var attempts = pending.Attempts + 1;
                logger.LogWarning(
                    "Could not record Kavita read state for Kavita series {KavitaSeriesId} (attempt {Attempt} of {Max}): {Error}",
                    entry.Key, attempts, MaxAttempts, e.Message);
                if (attempts < MaxAttempts) {
                    var retry = new Pending(pending.First, pending.Last, attempts, now + FailureBackoff);
                    _pending.AddOrUpdate(entry.Key, retry, (_, newer) => newer);
                }
            }
        }
    }

    void Wake() {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    async Task DisconnectAsync() {
        if (_connection is not { } connection) return;
        _connection = null;
        coverage?.Disconnected();
        try { await connection.DisposeAsync(); } catch (Exception e) { logger.LogDebug("Closing the Kavita hub connection failed: {Error}", e.Message); }
    }
}
