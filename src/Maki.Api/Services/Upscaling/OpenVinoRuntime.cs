using System.Runtime.InteropServices;
using static Maki.Api.Services.Upscaling.OpenVinoNative;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// The OpenVINO libraries in <c>openvino/</c> beside the app and the one <c>ov_core_t</c> the server's
/// models share. Nothing loads until the first model asks for the core, so startup stays silent with
/// or without the folder. The core is freed by <see cref="ReleaseCoreIfUnused"/> once no model holds
/// it; the library itself stays loaded and is used again (never <c>ov_shutdown</c>).
/// </summary>
public sealed class OpenVinoRuntime : IDisposable
{
    public const string FolderName = "openvino";

    private readonly ILogger<OpenVinoRuntime> _logger;
    private readonly Lock _gate = new();
    private IntPtr _core;
    private int _users;
    private int _coreRequests;

    public OpenVinoRuntime(ILogger<OpenVinoRuntime> logger)
        : this(logger, Path.Combine(AppContext.BaseDirectory, FolderName))
    {
    }

    internal OpenVinoRuntime(ILogger<OpenVinoRuntime> logger, string folder)
    {
        _logger = logger;
        Folder = folder;
    }

    internal string Folder { get; }

    /// <summary>Whether OpenVINO ships for this process: x64 Windows or Linux.</summary>
    internal static bool Shipped =>
        RuntimeInformation.ProcessArchitecture == Architecture.X64 && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux());

    /// <summary>Shipped and its C library is in <see cref="Folder"/>. Loads nothing.</summary>
    internal bool Available => Shipped && File.Exists(Path.Combine(Folder, FileName));

    /// <summary>
    /// The shipped libraries' names and sizes, hashed, or <c>none</c>. Stored measurements are only valid for the
    /// libraries they were taken with. Read from the folder, never by loading OpenVINO: the server does not load it
    /// before a child process has run the configuration.
    /// </summary>
    internal string Identity => _identity ??= ReadIdentity();

    private string? _identity;

    private string ReadIdentity()
    {
        if (!Available)
        {
            return "none";
        }

        try
        {
            var files = Directory.GetFiles(Folder)
                .Select(f => new FileInfo(f))
                .OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => $"{f.Name}:{f.Length}");
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', files)));
            return $"{FileName}#{Convert.ToHexStringLower(hash)[..16]}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{FileName}#unreadable";
        }
    }

    /// <summary>Whether a core exists now. Tests only.</summary>
    internal bool HasCore
    {
        get
        {
            lock (_gate)
            {
                return _core != IntPtr.Zero;
            }
        }
    }

    /// <summary>How many times a model asked for the core. Tests only.</summary>
    internal int CoreRequests => Volatile.Read(ref _coreRequests);

    /// <summary>The shared core, loading the library and creating the core first if need be. Pair with <see cref="ReleaseCore"/>.</summary>
    internal IntPtr AcquireCore()
    {
        Interlocked.Increment(ref _coreRequests);
        lock (_gate)
        {
            if (_core == IntPtr.Zero)
            {
                OpenVinoNative.Load(Folder);
                Check(ov_core_create(out var core), "creating its core");
                _core = core;
                _logger.LogDebug("OpenVINO {Version} loaded from {Folder}", OpenVinoNative.Version(), Folder);
            }

            _users++;
            return _core;
        }
    }

    /// <summary>A model is done with the core. It stays until <see cref="ReleaseCoreIfUnused"/>.</summary>
    internal void ReleaseCore()
    {
        lock (_gate)
        {
            _users = Math.Max(0, _users - 1);
        }
    }

    /// <summary>Frees the core when no model holds it. Called after the upscaler unloads models.</summary>
    public void ReleaseCoreIfUnused()
    {
        lock (_gate)
        {
            if (_users == 0 && _core != IntPtr.Zero)
            {
                ov_core_free(_core);
                _core = IntPtr.Zero;
            }
        }
    }

    public void Dispose() => ReleaseCoreIfUnused();
}
