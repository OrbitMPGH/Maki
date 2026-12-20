namespace Maki.Core.Http;

public interface IDownloadCooldown {
    TimeSpan Remaining(string sourceName);
    Task WaitAsync(string sourceName, CancellationToken ct = default);
}
