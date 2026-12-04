using System.Reflection;
using System.Text;
using Maki.Api.Services.Upscaling;
using Maki.Core.Images;
using Maki.Core.Import;
using Maki.Core.Io;
using Maki.Core.Reading;
using Microsoft.Data.Sqlite;

namespace Maki.Api;

/// <summary>
/// <c>Maki.Api --selftest</c>: loads every native library Maki ships and exits non-zero if one does
/// not. The release smoke tests run it against each archive, because pdfium and libvips load lazily:
/// a build missing them still starts and serves pages, and only fails on the first PDF or image.
/// </summary>
public static class SelfTest
{
    public static int Run(TextWriter output)
    {
        var failures = 0;
        void Check(string name, Func<string> probe)
        {
            try
            {
                output.WriteLine($"ok    {name}: {probe()}");
            }
            catch (Exception ex)
            {
                failures++;
                output.WriteLine($"FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Check("sqlite", () =>
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "select sqlite_version()";
            return $"version {command.ExecuteScalar()}";
        });

        Check("native allocator", NativeAllocator);

        Check("pdfium + libvips", () =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"maki-selftest-{Guid.NewGuid():N}.pdf");
            File.WriteAllBytes(path, OnePagePdf());
            try
            {
                if (PdfReader.PageCount(path) != 1)
                    throw new InvalidOperationException("pdfium did not read the one-page test document");

                using var jpeg = PdfReader.RenderPage(path, 0, 64);
                var raster = Raster.Decode(jpeg.ToArray());
                return $"rendered {raster.Width}x{raster.Height}";
            }
            finally
            {
                File.Delete(path);
            }
        });

        // Optional: without it upscaled colour pages are WebP. A copy that is there but does not load is a
        // broken package, which is what this is for.
        Check("libjxl", () =>
        {
            if (JpegXl.LibraryFile is null) return "not installed, upscaled colour pages will be WebP";
            var pixels = new byte[16 * 16 * 3];
            var (_, width, _, _) = JpegXl.Decode(JpegXl.Encode(pixels, 16, 16, 3, 1.5f, 3), 256);
            return width == 16 ? $"version {JpegXl.Version}" : throw new InvalidOperationException("the round trip changed the size");
        });

        Check("onnxruntime", () =>
        {
            var providers = Microsoft.ML.OnnxRuntime.OrtEnv.Instance().GetAvailableProviders();
            return string.Join(", ", providers);
        });

        Check("openvino", OpenVino);

        Check("7zip", SevenZip);

        // The browser itself is downloaded on first use, so all a package has to carry is the
        // DevTools client and a build to fetch for this platform.
        Check("headless browser", () =>
        {
            var client = typeof(PuppeteerSharp.Puppeteer).Assembly.GetName().Version;
            return Maki.Sources.Common.BrowserInstaller.DownloadUrl() is { } url
                ? $"PuppeteerSharp {client}, installs from {url}"
                : throw new PlatformNotSupportedException("no headless browser build for this platform");
        });

        // Where the browser is already on disk (the Docker image installs it at build time) it has to
        // start, not just exist: a missing system library only shows once Chromium loads.
        if (Maki.Sources.Common.BrowserInstaller.ExecutablePath() is { } shell && File.Exists(shell))
        {
            Check("headless browser launch", () => LaunchBrowserAsync().WaitAsync(TimeSpan.FromMinutes(2)).GetAwaiter().GetResult());
        }

        Check("web ui", () => File.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html"))
            ? "wwwroot/index.html present"
            : throw new FileNotFoundException("wwwroot/index.html is missing"));

        output.WriteLine(failures == 0 ? "selftest passed" : $"selftest failed: {failures} check(s)");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// A build that bundles OpenVINO (<c>MakiOpenVinoBundled</c>) and lacks it would quietly run ONNX Runtime only.
    /// Runs half the sample page through Maki 2x on OpenVINO's CPU plugin in a child process, as the server's probe
    /// does. A child that crashes or times out is reported, not failed: the server then uses ONNX Runtime and works,
    /// unless <c>MAKI_REQUIRE_OPENVINO=1</c>. Never touches a GPU.
    /// </summary>
    private static string OpenVino()
    {
        if (!OpenVinoRuntime.Shipped)
        {
            return "not shipped for this architecture; upscaling uses ONNX Runtime";
        }

        var required = Environment.GetEnvironmentVariable("MAKI_REQUIRE_OPENVINO") == "1";
        var folder = Path.Combine(AppContext.BaseDirectory, OpenVinoRuntime.FolderName);
        if (!File.Exists(Path.Combine(folder, OpenVinoNative.FileName)))
        {
            return Bundled || required
                ? throw new FileNotFoundException($"{OpenVinoRuntime.FolderName}/{OpenVinoNative.FileName} is missing")
                : "not bundled with this build; upscaling uses ONNX Runtime";
        }

        var info = new UpscaleModelCatalog().Get(UpscaleModelId.Maki2x);
        var model = Path.Combine(AppContext.BaseDirectory, UpscaleModelStore.BundledFolder, info.FileName);
        var threads = Math.Clamp(Environment.ProcessorCount, 1, 4);
        var choice = UpscaleEngines.OpenVinoCpu(info, threads, CpuTopology.PhysicalCoresAvailable, pinned: false);
        using var probe = new UpscaleProbe(Microsoft.Extensions.Logging.Abstractions.NullLogger<UpscaleProbe>.Instance);
        var result = probe.RunAsync(new UpscaleProbeRequest(UpscaleOptions.OpenVinoEngine, info.Id.Value, model, threads,
            choice.TileSize, Square: true, Streams: choice.Streams, Half: true, OpenVinoFolder: folder,
            ExpectedSeconds: SlowHalfPageThreadSeconds / threads), CancellationToken.None)
            .GetAwaiter().GetResult();
        if (result.Passed)
        {
            return $"version {result.Output?.OpenVino}, ran Maki 2x on the CPU ({choice.Streams} streams, {result.Output?.MaxDifference} levels from ONNX Runtime)";
        }

        if (!required && result.Reason is UpscaleProbe.Crashed or UpscaleProbe.TimedOut)
        {
            var what = result.Reason == UpscaleProbe.Crashed ? "crashed" : "timed out";
            return $"OpenVINO {what} on this machine ({result.Detail}); the server will use ONNX Runtime";
        }

        throw new InvalidOperationException($"the probe child {result.Reason}: {result.Detail}");
    }

    /// <summary>
    /// Seconds one thread of a slow two-core NAS might take for half the sample page on Maki 2x (about 80 inferred
    /// tiles at 0.25 s), so the child's timeout covers both passes and the compile there.
    /// </summary>
    private const double SlowHalfPageThreadSeconds = 20;

    private static string NativeAllocator()
    {
        if (!OperatingSystem.IsLinux())
        {
            return "system default";
        }

        NativeHeap.Trim();
        var allocator = NativeHeap.Allocator ?? "unknown";
        var info = NativeHeap.Read();
        var preload = Environment.GetEnvironmentVariable("LD_PRELOAD");
        var expectsJemalloc = !string.IsNullOrWhiteSpace(preload) && preload
            .Split([':', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Path.GetFileName)
            .Any(name => name is not null
                && (name.Equals("libjemalloc.so", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("libjemalloc.so.", StringComparison.OrdinalIgnoreCase)));

        if (expectsJemalloc && allocator != "jemalloc")
        {
            throw new InvalidOperationException($"LD_PRELOAD requests jemalloc, but active allocator detected as '{allocator}'");
        }

        if (expectsJemalloc && info is null)
        {
            throw new InvalidOperationException("jemalloc is active, but NativeHeap.Read() returned null");
        }

        return info is null
            ? allocator
            : $"{allocator} (inUse {info.InUseBytes / 1048576.0:F1} MiB, arena {info.ArenaBytes / 1048576.0:F1} MiB, trimmable {info.TrimmableBytes / 1048576.0:F1} MiB)";
    }

    private static bool Bundled =>
        typeof(SelfTest).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(a => a.Key == "MakiOpenVinoBundled" && a.Value == "true");

    private static bool SevenZipBundled =>
        typeof(SelfTest).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(a => a.Key == "MakiSevenZipBundled" && a.Value == "true");

    /// <summary>
    /// Verifies the bundled 7-Zip binary executes, meets the minimum version, supports 7z/RAR/RAR5,
    /// and passes a real extraction round-trip. A build that declares <c>MakiSevenZipBundled</c> (or
    /// runs with <c>MAKI_REQUIRE_7ZIP=1</c>) fails when the bundled executable is missing or broken;
    /// plain dev builds report that repacking uses SharpCompress.
    /// </summary>
    private static string SevenZip()
    {
        var required = Environment.GetEnvironmentVariable("MAKI_REQUIRE_7ZIP") == "1";
        var bundledPath = SevenZipExtractor.BundledExecutablePath();

        if (bundledPath is null)
        {
            if (SevenZipBundled || required)
            {
                throw new FileNotFoundException($"{SevenZipExtractor.FolderName} executable is missing");
            }

            return "not bundled; archive repacking uses SharpCompress";
        }

        var info = SevenZipExtractor.ProbeExecutable(bundledPath, bundled: true)
            ?? throw new InvalidOperationException($"bundled {bundledPath} did not answer `i` or is below minimum version");
        if (!info.SupportsSevenZip || !info.SupportsRar || !info.SupportsRar5)
        {
            throw new InvalidOperationException(
                $"bundled {bundledPath} lacks expected formats (7z={info.SupportsSevenZip}, Rar={info.SupportsRar}, Rar5={info.SupportsRar5})");
        }

        if (!SevenZipExtractor.VerifySelfTestExtraction(bundledPath, out var error))
        {
            throw new InvalidOperationException($"bundled {bundledPath} failed extraction probe: {error}");
        }

        return $"{info.VersionLine ?? Path.GetFileName(bundledPath)} (7z, Rar, Rar5, extract ok)";
    }

    private static async Task<string> LaunchBrowserAsync()
    {
        var launcher = new Maki.Sources.Common.HeadlessBrowserLauncher();
        var browser = await launcher.LaunchAsync();
        try
        {
            var context = await browser.CreateBrowserContextAsync();
            var page = await context.NewPageAsync();
            await page.GoToAsync("about:blank");
            if (await page.EvaluateExpressionAsync<int>("6 * 7") != 42)
                throw new InvalidOperationException("the page did not run script");
            return $"{await browser.GetVersionAsync()} ran a page";
        }
        finally
        {
            await launcher.CloseAsync(browser);
        }
    }

    /// <summary>The smallest PDF pdfium accepts without repairing it: one blank page, with a real
    /// cross-reference table so the parse takes the normal path rather than the recovery one.</summary>
    private static byte[] OnePagePdf()
    {
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 300] >>",
        ];

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
