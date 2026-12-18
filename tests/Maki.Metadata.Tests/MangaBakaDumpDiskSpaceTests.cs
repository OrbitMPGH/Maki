using System.Net;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Metadata.Tests;

public sealed class MangaBakaDumpDiskSpaceTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "maki-dump-disk-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // On a nearly full volume the staging file filled the disk, failed and was deleted, and every scheduled run
    // downloaded it again (bug hunt L20-02).
    [Fact]
    public async Task A_new_dump_is_not_downloaded_without_room_to_stage_it()
    {
        var http = new ChecksumOnlyHttp();
        var service = new MangaBakaDumpService(
            http, new MangaBakaDumpOptions(Path.Combine(_dir, "mangabaka.db"), _dir), new FakeAppSettings(),
            new MangaBakaDumpStatus(), NullLogger<MangaBakaDumpService>.Instance)
        {
            FreeSpace = _ => MangaBakaDumpService.RequiredFreeBytes - 1,
        };

        await Assert.ThrowsAsync<IOException>(() => service.RefreshAsync());

        Assert.Equal(["/v1/database/series.sqlite.zst.sha1"], http.Paths);
    }

    private sealed class ChecksumOnlyHttp : IHttpClientFactory
    {
        public List<string> Paths { get; } = [];

        public HttpClient CreateClient(string name) =>
            new(new Handler(this)) { BaseAddress = new Uri("https://fixture.test/") };

        private sealed class Handler(ChecksumOnlyHttp owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                owner.Paths.Add(request.RequestUri!.AbsolutePath);
                return Task.FromResult(request.RequestUri.AbsolutePath.EndsWith(".sha1", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("abc123  series.sqlite.zst") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[16]) });
            }
        }
    }
}
