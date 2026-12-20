using System.Security.Cryptography;
namespace Maki.Sources.Tests.Browser;
public class BrowserInstallerDownloadTests : IDisposable {
    private readonly string _root = Directory.CreateTempSubdirectory("maki-install-").FullName;
    private readonly byte[] _zip = ShellZip();
    private readonly MirrorHandler _mirrors;
    public BrowserInstallerDownloadTests() { _mirrors = new MirrorHandler(_zip); }
    public void Dispose() {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
    private string Target => Combine(_root, "chromium_headless_shell-test");
    private BrowserInstaller Installer(params string[] mirrors) => Installer(Ms(300), mirrors);
    private BrowserInstaller Installer(TimeSpan stallTimeout, params string[] mirrors) => new(new Factory(_mirrors), NullLogger.Instance, Target, new BrowserInstaller.BrowserBuild(mirrors.Select(m => $"https://{m}.test/shell.zip").ToArray(), Combine("shell", "headless_shell"), Convert.ToHexStringLower(SHA256.HashData(_zip))), stallTimeout);
    [Fact] public async Task Each_mirror_that_fails_stalls_truncates_or_sends_other_bytes_gives_way_to_the_next() {
        using var installer = Installer("broken", "stalled", "truncated", "tampered", "good");
        await installer.EnsureInstalledAsync();
        True(installer.IsInstalled());
        True(File.Exists(Combine(Target, "INSTALLATION_COMPLETE")));
        True(File.Exists(installer.Executable));
        Equal(["broken", "stalled", "truncated", "tampered", "good"], _mirrors.Requests);
        DoesNotContain(Directory.EnumerateFileSystemEntries(_root), p => p.EndsWith(".zip") || p.EndsWith(".tmp"));
    }
    [Fact] public async Task No_mirror_delivering_leaves_no_browser_behind() {
        using var installer = Installer("broken", "truncated", "tampered");
        var ex = await ThrowsAsync<BrowserUnavailableException>(() => installer.EnsureInstalledAsync());
        Contains("SHA-256", ex.Message);
        Equal(BrowserInstallState.Failed, installer.State);
        False(Directory.Exists(Target));
        False(installer.IsInstalled());
    }
    [Fact] public async Task An_unfinished_install_without_its_marker_is_replaced() {
        Directory.CreateDirectory(Combine(Target, "shell"));
        File.WriteAllText(Combine(Target, "leftover"), "half an unzip");
        using var installer = Installer("good");
        await installer.EnsureInstalledAsync();
        True(installer.IsInstalled());
        False(File.Exists(Combine(Target, "leftover")));
    }
    [Fact] public async Task A_second_installer_on_the_same_folder_waits_and_reuses_the_first_ones_install() {
        _mirrors.Delay = Ms(500);
        using var first = Installer(Secs(30), "good");
        using var second = Installer(Secs(30), "good");
        await WhenAll(first.EnsureInstalledAsync(), second.EnsureInstalledAsync());
        True(first.IsInstalled());
        True(second.IsInstalled());
        Single(_mirrors.Requests);
    }
    private static byte[] ShellZip() {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true)) {
            foreach (var name in new[] { "shell/headless_shell", "shell/locales/en-US.pak", "shell/locales/de.pak" }) { using var writer = new StreamWriter(archive.CreateEntry(name).Open()); writer.Write(name); }
        }
        return memory.ToArray();
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class MirrorHandler(byte[] zip) : HttpMessageHandler {
        public List<string> Requests { get; } = [];
        public TimeSpan Delay { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var mirror = request.RequestUri!.Host.Split('.')[0];
            lock (Requests) { Requests.Add(mirror); }
            await Task.Delay(Delay, ct);
            return mirror switch {
                "broken" => new HttpResponseMessage(InternalServerError),
                "stalled" => Body(new StallingStream(zip[..100]), zip.Length),
                "truncated" => Body(new MemoryStream(zip[..(zip.Length / 2)]), zip.Length),
                "tampered" => Body(new MemoryStream(zip.Reverse().ToArray()), zip.Length),
                _ => Body(new MemoryStream(zip), zip.Length),
            };
        }
        private static HttpResponseMessage Body(Stream stream, long length) {
            var content = new StreamContent(stream);
            content.Headers.ContentLength = length;
            return new HttpResponseMessage(OK) { Content = content };
        }
    }
    private sealed class StallingStream(byte[] head) : MemoryStream(head) {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) {
            var n = await base.ReadAsync(buffer, ct);
            if (n > 0) { return n; }
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    }
}
