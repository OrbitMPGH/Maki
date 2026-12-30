using System.Security.Cryptography;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging;

namespace Maki.Metadata.Embedding;

/// <summary>One file of a downloaded model.</summary>
/// <param name="Sha256">What the file hashes to, or null where that is not known: another model, or a URL someone set.</param>
internal sealed record ModelFile(string Path, string Url, long MinBytes, string Label, string? Sha256 = null)
{
    public bool IsPresent => ModelDownload.FileAtLeast(Path, MinBytes);
}

/// <summary>Fetches the files of the local models, for the embedder and the reranker alike.</summary>
internal static class ModelDownload
{
    /// <summary>Downloads the file beside its place, checks it, and moves it there. Nothing is changed when that fails.</summary>
    public static async Task DownloadAsync(HttpClient client, ModelFile file, ILogger logger, CancellationToken ct)
    {
        logger.LogInformation("Downloading {Label}…", file.Label);
        var staging = file.Path + ".partial";
        try
        {
            using (var response = await client.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var source = new StallTimeoutStream(await response.Content.ReadAsStreamAsync(ct));
                await using var output = File.Create(staging);
                await source.CopyToAsync(output, ct);

                // On disk before it gets its name: after a power cut the name can be there and the contents not.
                output.Flush(flushToDisk: true);
            }

            var size = new FileInfo(staging).Length;
            if (size < file.MinBytes)
            {
                throw new InvalidOperationException(
                    $"Downloaded {file.Label} is too small ({size} bytes), expected at least {file.MinBytes}");
            }

            if (file.Sha256 is { } expected && await HashAsync(staging, ct) is var actual && actual != expected)
            {
                throw new InvalidOperationException($"Downloaded {file.Label} is damaged (expected {expected}, got {actual})");
            }

            File.Move(staging, file.Path, overwrite: true);
            logger.LogInformation("Installed {Label} at {Path} ({Size} bytes)", file.Label, file.Path, size);
        }
        catch
        {
            TryDelete(staging);
            throw;
        }
    }

    /// <summary>
    /// Fetches a file again whose contents are not the published ones. A word list cut short can still load, and
    /// then turns words into the wrong tokens without an error. The old file stays in use when the download fails.
    /// </summary>
    public static async Task RepairAsync(Func<HttpClient> client, ModelFile file, ILogger logger, CancellationToken ct)
    {
        try
        {
            if (file.Sha256 is null || !file.IsPresent || await HashAsync(file.Path, ct) == file.Sha256)
            {
                return;
            }

            logger.LogWarning("The {Label} at {Path} is damaged; downloading it again", file.Label, file.Path);
            await DownloadAsync(client(), file, logger, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not replace the {Label}; the file at {Path} stays in use", file.Label, file.Path);
        }
    }

    /// <summary>Whether a tokenizer failed on what its files hold, rather than on reading them.</summary>
    public static bool IsBadContent(Exception ex) => ex is not (IOException or UnauthorizedAccessException or OutOfMemoryException);

    public static bool FileAtLeast(string path, long bytes) => File.Exists(path) && new FileInfo(path).Length >= bytes;

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }
}
