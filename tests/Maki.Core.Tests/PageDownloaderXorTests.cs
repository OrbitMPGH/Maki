using System.Net;
using Maki.Core.Download;
using Maki.Core.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Core.Tests;

public sealed class PageDownloaderXorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maki-pd-xor-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class ChunkedStream(byte[] data, int chunkSize) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, chunkSize), data.Length - _pos);
            if (n <= 0) return 0;
            data.AsSpan(_pos, n).CopyTo(buffer.AsSpan(offset, n));
            _pos += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _pos);
            if (n <= 0) return ValueTask.FromResult(0);
            data.AsSpan(_pos, n).CopyTo(buffer.Span);
            _pos += n;
            return ValueTask.FromResult(n);
        }
    }

    private sealed class StubFactory(Func<HttpResponseMessage> factory) : IHttpClientFactory
    {
        private sealed class Handler(Func<HttpResponseMessage> factory) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(factory());
        }

        public HttpClient CreateClient(string name) => new(new Handler(factory));
    }

    private static byte[] Xor(byte[] plain, byte[] key)
    {
        var encoded = new byte[plain.Length];
        for (var i = 0; i < plain.Length; i++) encoded[i] = (byte)(plain[i] ^ key[i % key.Length]);
        return encoded;
    }

    [Fact]
    public async Task Streaming_http_xor_decryption_matches_across_multiple_chunks_and_odd_key_length()
    {
        var keyHex = "A55A3C7E112233"; // 7 bytes: wraps unevenly across 64 KB buffer boundaries
        var key = Convert.FromHexString(keyHex);
        var plain = new byte[150_000];
        new Random(123).NextBytes(plain);
        var encrypted = Xor(plain, key);

        var downloader = new PageDownloader(
            new StubFactory(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ChunkedStream(encrypted, chunkSize: 13_337))
            }),
            new FakeCooldown(),
            TimeProvider.System,
            NullLogger<PageDownloader>.Instance);

        var page = new PageRequest("https://example.test/page/1.jpg", XorKeyHex: keyHex);
        var files = await downloader.DownloadAsync(new ChapterPages([page]), "fake", _dir);

        Assert.Equal(plain, await File.ReadAllBytesAsync(files[0]));
    }

    [Fact]
    public async Task Data_and_fetch_pages_with_xor_key_decrypt_without_mutating_caller_buffers()
    {
        var keyHex = "DEADBEEF01";
        var key = Convert.FromHexString(keyHex);
        var plain = new byte[70_000];
        new Random(456).NextBytes(plain);
        var encryptedForData = Xor(plain, key);
        var encryptedForFetch = Xor(plain, key);
        var dataSnapshot = (byte[])encryptedForData.Clone();
        var fetchSnapshot = (byte[])encryptedForFetch.Clone();

        var downloader = new PageDownloader(
            new StubFactory(() => throw new InvalidOperationException("must not use HTTP")),
            new FakeCooldown(),
            TimeProvider.System,
            NullLogger<PageDownloader>.Instance);

        var pages = new ChapterPages([
            new PageRequest("https://example.test/page/1.jpg", Data: encryptedForData, XorKeyHex: keyHex),
            new PageRequest("https://example.test/page/2.jpg", Fetch: _ => Task.FromResult(encryptedForFetch), XorKeyHex: keyHex),
        ]);

        var files = await downloader.DownloadAsync(pages, "fake", _dir);

        Assert.Equal(plain, await File.ReadAllBytesAsync(files[0]));
        Assert.Equal(plain, await File.ReadAllBytesAsync(files[1]));
        Assert.Equal(dataSnapshot, encryptedForData);
        Assert.Equal(fetchSnapshot, encryptedForFetch);
    }

    private sealed class FailingAfterBytesStream : Stream
    {
        private bool _sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("boom");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                buffer.Span[0] = 0xAA;
                return ValueTask.FromResult(1);
            }

            throw new IOException("mid-stream failure");
        }
    }

    [Fact]
    public async Task Failed_page_download_deletes_tmp_file()
    {
        var downloader = new PageDownloader(
            new StubFactory(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FailingAfterBytesStream())
            }),
            new FakeCooldown(),
            TimeProvider.System,
            NullLogger<PageDownloader>.Instance);

        var page = new PageRequest("https://example.test/page/1.jpg");
        await Assert.ThrowsAsync<IOException>(() => downloader.DownloadAsync(new ChapterPages([page]), "fake", _dir));

        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Empty(Directory.GetFiles(_dir));
    }
}
