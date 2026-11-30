using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// The CPUs this process may run on, the physical cores among them and any CPU quota, read again once
/// <see cref="MaxAge"/> has passed so a live cpuset or quota change is seen. OpenVINO's CPU engine sizes
/// its streams from <see cref="PhysicalCoresAvailable"/> and runs only when <see cref="MayPin"/>: a partial
/// cpuset is what crashed OpenVINO 2026.4.1 in a container. The parsers take text, so tests feed them fixtures.
/// </summary>
internal static class CpuTopology
{
    internal static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);

    private static Cached? _cached;

    /// <summary>Physical cores among the CPUs this process may use, capped by a CPU quota.</summary>
    public static int PhysicalCoresAvailable => Current.PhysicalCores;

    /// <summary>The process may use the whole machine: every online CPU and no quota, both known.</summary>
    public static bool MayPin => Current.MayPin;

    /// <summary>The last reading, taken again when it is older than <see cref="MaxAge"/>.</summary>
    public static Snapshot Current
    {
        get
        {
            var cached = Volatile.Read(ref _cached);
            var now = Stopwatch.GetTimestamp();
            if (cached is null || Stopwatch.GetElapsedTime(cached.At, now) >= MaxAge)
            {
                cached = new Cached(Read(), now);
                Volatile.Write(ref _cached, cached);
            }

            return cached.Value;
        }
    }

    /// <summary>A new reading, which <see cref="Current"/> then returns. For a decision the cached one may not make.</summary>
    public static Snapshot Refresh()
    {
        var cached = new Cached(Read(), Stopwatch.GetTimestamp());
        Volatile.Write(ref _cached, cached);
        return cached.Value;
    }

    /// <param name="PhysicalCores">Physical cores among the usable CPUs, capped by the quota.</param>
    /// <param name="MayPin">Every online CPU is allowed and there is no quota, both read.</param>
    /// <param name="Detail">What limits the process, for a log line.</param>
    /// <param name="Signature">
    /// The CPU model, the CPUs this process may use and its quota. Stored engine measurements are only valid
    /// for the signature they were taken under.
    /// </param>
    internal readonly record struct Snapshot(int PhysicalCores, bool MayPin, string Detail, string Signature = "");

    /// <summary>A CPU quota in CPUs (null for none), or <see cref="Known"/> false when it could not be read.</summary>
    internal readonly record struct CgroupQuota(bool Known, double? Cpus)
    {
        public static readonly CgroupQuota Unknown = new(false, null);
    }

    private sealed record Cached(Snapshot Value, long At);

    /// <summary>A kernel CPU list such as <c>0-3,8-11</c> or <c>0,2,4,6</c>.</summary>
    public static SortedSet<int> ParseCpuList(string text)
    {
        var cpus = new SortedSet<int>();
        foreach (var part in text.Trim().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-', StringComparison.Ordinal);
            var from = int.Parse(dash < 0 ? part : part[..dash], NumberStyles.None, CultureInfo.InvariantCulture);
            var to = dash < 0 ? from : int.Parse(part[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture);
            for (var cpu = from; cpu <= to; cpu++)
            {
                cpus.Add(cpu);
            }
        }

        return cpus;
    }

    /// <summary>The <c>Cpus_allowed_list</c> line of <c>/proc/self/status</c>, or null when it is missing.</summary>
    public static SortedSet<int>? ParseAllowedFromStatus(string status)
    {
        foreach (var line in status.Split('\n'))
        {
            if (line.StartsWith("Cpus_allowed_list:", StringComparison.Ordinal))
            {
                return ParseCpuList(line["Cpus_allowed_list:".Length..]);
            }
        }

        return null;
    }

    /// <summary>cgroup v2 <c>cpu.max</c> (<c>max 100000</c> or <c>400000 100000</c>) as CPUs, or null for no quota.</summary>
    public static double? ParseCpuMax(string text)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 2 && parts[0] != "max" ? Quota(parts[0], parts[1]) : null;
    }

    /// <summary>cgroup v1 <c>cpu.cfs_quota_us</c> and <c>cpu.cfs_period_us</c> as CPUs, or null for no quota (-1).</summary>
    public static double? ParseCfsQuota(string quota, string period) => Quota(quota.Trim(), period.Trim());

    private static double? Quota(string quota, string period) =>
        long.TryParse(quota, NumberStyles.Integer, CultureInfo.InvariantCulture, out var q) && q > 0
        && long.TryParse(period, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p > 0
            ? (double)q / p
            : null;

    /// <summary>
    /// The process's cgroup from <c>/proc/self/cgroup</c>: the v1 hierarchy whose controllers include
    /// <c>cpu</c> when there is one (a hybrid host keeps the CPU controller there), else the v2 <c>0::</c> line.
    /// </summary>
    public static (int Version, string Path)? ParseProcCgroup(string text)
    {
        string? unified = null;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(':', 3);
            if (parts.Length != 3)
            {
                continue;
            }

            if (parts[0] == "0" && parts[1].Length == 0)
            {
                unified = parts[2];
            }
            else if (parts[1].Split(',').Contains("cpu"))
            {
                return (1, parts[2]);
            }
        }

        return unified is null ? null : (2, unified);
    }

    /// <summary>
    /// The cgroup mount for <paramref name="version"/> in <c>/proc/self/mountinfo</c>: the root of the hierarchy it
    /// shows and where it is mounted. v1 takes the <c>cgroup</c> mount whose options include <c>cpu</c>.
    /// </summary>
    public static (string Root, string MountPoint)? ParseCgroupMount(string mountinfo, int version)
    {
        foreach (var line in mountinfo.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split(' ');
            var dash = Array.IndexOf(fields, "-");
            if (dash < 6 || fields.Length < dash + 4)
            {
                continue;
            }

            var type = fields[dash + 1];
            var matches = version == 2
                ? type == "cgroup2"
                : type == "cgroup" && fields[dash + 3].Split(',').Contains("cpu");
            if (matches)
            {
                return (Unescape(fields[3]), Unescape(fields[4]));
            }
        }

        return null;
    }

    // mountinfo writes a space, tab, newline or backslash in a path as a backslash and three octal digits.
    private static string Unescape(string field)
    {
        if (!field.Contains('\\', StringComparison.Ordinal))
        {
            return field;
        }

        var text = new StringBuilder(field.Length);
        for (var i = 0; i < field.Length; i++)
        {
            if (field[i] == '\\' && i + 4 <= field.Length &&field.AsSpan(i + 1, 3).IndexOfAnyExceptInRange('0', '7') < 0)
            {
                text.Append((char)Convert.ToInt32(field.Substring(i + 1, 3), 8));
                i += 3;
            }
            else
            {
                text.Append(field[i]);
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// The folders from the process's cgroup up to the mount point, deepest first, or null when the cgroup is
    /// not under the mount's root (a view from another cgroup namespace).
    /// </summary>
    public static IReadOnlyList<string>? CgroupFolders(string cgroupPath, string mountRoot, string mountPoint)
    {
        var root = mountRoot.TrimEnd('/');
        string relative;
        if (root.Length == 0)
        {
            relative = cgroupPath;
        }
        else if (cgroupPath == root || cgroupPath.StartsWith(root + "/", StringComparison.Ordinal))
        {
            relative = cgroupPath[root.Length..];
        }
        else
        {
            return null;
        }

        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (!cgroupPath.StartsWith('/') || parts.Contains("..") || parts.Contains("."))
        {
            return null;
        }

        var mount = mountPoint.TrimEnd('/');
        var folders = new List<string>(parts.Length + 1);
        for (var n = parts.Length; n > 0; n--)
        {
            folders.Add(mount + "/" + string.Join('/', parts.Take(n)));
        }

        folders.Add(mount.Length == 0 ? "/" : mount);
        return folders;
    }

    /// <summary>
    /// The tightest CPU quota (smallest quota over period) from the process's cgroup up to the mount root.
    /// <paramref name="read"/> returns a file's text, or null when the file is missing, and may throw when it
    /// cannot be read. Unknown when the cgroup cannot be found or read.
    /// </summary>
    public static CgroupQuota ReadCgroupQuota(string? procSelfCgroup, string? mountinfo, Func<string, string?> read)
    {
        try
        {
            if (procSelfCgroup is null || mountinfo is null || ParseProcCgroup(procSelfCgroup) is not { } cgroup
                || ParseCgroupMount(mountinfo, cgroup.Version) is not { } mount
                || CgroupFolders(cgroup.Path, mount.Root, mount.MountPoint) is not { } folders)
            {
                return CgroupQuota.Unknown;
            }

            // Every cgroup folder has this file, so without it the path did not map onto the mount.
            if (read(folders[0] + (cgroup.Version == 2 ? "/cgroup.controllers" : "/cpu.cfs_period_us")) is null)
            {
                return CgroupQuota.Unknown;
            }

            double? tightest = null;
            foreach (var folder in folders)
            {
                var quota = cgroup.Version == 2
                    ? read(folder + "/cpu.max") is { } max ? ParseCpuMax(max) : null
                    : read(folder + "/cpu.cfs_quota_us") is { } q && read(folder + "/cpu.cfs_period_us") is { } p
                        ? ParseCfsQuota(q, p)
                        : null;
                if (quota is { } cpus && (tightest is null || cpus < tightest))
                {
                    tightest = cpus;
                }
            }

            return new CgroupQuota(true, tightest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException)
        {
            return CgroupQuota.Unknown;
        }
    }

    /// <summary>
    /// Distinct <c>(physical_package_id, core_id)</c> pairs over <paramref name="cpus"/>, capped by the quota rounded
    /// up. A CPU with no topology, or one reporting -1 for either id (some VMs do on every vCPU), is its own core.
    /// </summary>
    public static int PhysicalCores(
        IEnumerable<int> cpus, IReadOnlyDictionary<int, (int Package, int Core)> topology, double? quota)
    {
        var cores = cpus
            .Select(cpu => topology.TryGetValue(cpu, out var at) && at.Package >= 0 && at.Core >= 0 ? at : (-1, cpu))
            .Distinct()
            .Count();
        return quota is { } q ? Math.Max(1, Math.Min(cores, (int)Math.Ceiling(q))) : Math.Max(1, cores);
    }

    /// <summary>Every online CPU is allowed (an allowed CPU that is offline does not matter) and there is no quota.</summary>
    public static bool CanPin(IReadOnlySet<int> allowed, IReadOnlySet<int> online, double? quota) =>
        quota is null && online.IsSubsetOf(allowed);

    /// <summary>
    /// A snapshot from the allowed and online CPUs, each usable CPU's topology (null when unreadable) and the quota.
    /// Only CPUs both allowed and online are looked up, since an offline CPU has no topology to read.
    /// </summary>
    public static Snapshot Compute(
        IReadOnlySet<int> allowed, IReadOnlySet<int> online, Func<int, (int Package, int Core)?> topologyOf, CgroupQuota quota,
        string? modelName = null)
    {
        var usable = allowed.Where(online.Contains).ToList();
        var topology = new Dictionary<int, (int, int)>();
        foreach (var cpu in usable)
        {
            if (topologyOf(cpu) is { } at)
            {
                topology[cpu] = at;
            }
        }

        var whole = online.IsSubsetOf(allowed);
        var detail = !quota.Known ? "its cgroup CPU quota could not be read"
            : quota.Cpus is { } cpus ? string.Create(CultureInfo.InvariantCulture, $"a CPU quota of {cpus:0.##} CPUs")
            : !whole ? string.Create(CultureInfo.InvariantCulture, $"{usable.Count} of {online.Count} online CPUs allowed")
            : "the whole machine";
        return new Snapshot(PhysicalCores(usable, topology, quota.Cpus), quota.Known && CanPin(allowed, online, quota.Cpus), detail,
            Signature(modelName, usable, quota));
    }

    /// <summary><c>model | cpus | quota</c>, such as <c>13th Gen Intel(R) Core(TM) i5-14500 | 0-19 | max</c>.</summary>
    public static string Signature(string? modelName, IEnumerable<int> cpus, CgroupQuota quota) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{(string.IsNullOrWhiteSpace(modelName) ? "unknown" : modelName.Trim())} | {FormatCpuList(cpus)} | {(!quota.Known ? "unknown" : quota.Cpus is { } q ? q.ToString("0.##", CultureInfo.InvariantCulture) : "max")}");

    /// <summary>The kernel's list form: <c>0-3,8,10-11</c>.</summary>
    public static string FormatCpuList(IEnumerable<int> cpus)
    {
        var sorted = cpus.Distinct().Order().ToList();
        var parts = new List<string>();
        for (var i = 0; i < sorted.Count;)
        {
            var j = i;
            while (j + 1 < sorted.Count && sorted[j + 1] == sorted[j] + 1)
            {
                j++;
            }

            parts.Add(i == j
                ? sorted[i].ToString(CultureInfo.InvariantCulture)
                : string.Create(CultureInfo.InvariantCulture, $"{sorted[i]}-{sorted[j]}"));
            i = j + 1;
        }

        return string.Join(',', parts);
    }

    /// <summary>The first <c>model name</c> line of <c>/proc/cpuinfo</c>, or null.</summary>
    public static string? ParseModelName(string cpuinfo)
    {
        foreach (var line in cpuinfo.Split('\n'))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && line[..colon].Trim() == "model name")
            {
                return line[(colon + 1)..].Trim();
            }
        }

        return null;
    }

    private static Snapshot Read()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return ReadLinux();
            }

            if (OperatingSystem.IsWindows())
            {
                return ReadWindows();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException
                                       or InvalidOperationException or Win32Exception or EntryPointNotFoundException)
        {
        }

        // OpenVINO trims the stream count itself with hyperthreading off, and Maki uses the effective value.
        return new Snapshot(Environment.ProcessorCount, false, "its CPU topology could not be read",
            Signature(null, Enumerable.Range(0, Environment.ProcessorCount), CgroupQuota.Unknown));
    }

    private static Snapshot ReadLinux()
    {
        var allowed = ParseAllowedFromStatus(File.ReadAllText("/proc/self/status"))
            ?? throw new InvalidOperationException("No Cpus_allowed_list.");
        var online = ParseCpuList(File.ReadAllText("/sys/devices/system/cpu/online"));
        var quota = ReadCgroupQuota(ReadIfThere("/proc/self/cgroup"), ReadIfThere("/proc/self/mountinfo"), ReadIfThere);
        var model = ReadIfThere("/proc/cpuinfo") is { } cpuinfo ? ParseModelName(cpuinfo) : null;
        return Compute(allowed, online, TopologyOf, quota, model);

        static string? ReadIfThere(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

        static (int, int)? TopologyOf(int cpu)
        {
            var folder = $"/sys/devices/system/cpu/cpu{cpu}/topology/";
            try
            {
                return (ReadInt(folder + "physical_package_id"), ReadInt(folder + "core_id"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException)
            {
                return null;
            }
        }

        static int ReadInt(string path) => int.Parse(File.ReadAllText(path).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    [SupportedOSPlatform("windows")]
    private static Snapshot ReadWindows()
    {
        var affinity = (ulong)(long)Process.GetCurrentProcess().ProcessorAffinity;
        var allowed = new SortedSet<int>(Enumerable.Range(0, 64).Where(i => (affinity >> i & 1) != 0));
        var online = new SortedSet<int>(Enumerable.Range(0, (int)GetActiveProcessorCount(AllProcessorGroups)));
        uint length = 0;
        GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref length);
        var buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            var cores = 0;
            for (var offset = 0; offset < length;)
            {
                var entry = buffer + offset;
                // PROCESSOR_RELATIONSHIP: GroupCount at 30, then GROUP_AFFINITY { KAFFINITY Mask; WORD Group; ... } at 32.
                var group = (ushort)Marshal.ReadInt16(entry, 40);
                var mask = (ulong)Marshal.ReadInt64(entry, 32);
                if (group == 0 && (mask & affinity) != 0)
                {
                    cores++;
                }

                offset += Marshal.ReadInt32(entry, 4);
            }

            var whole = CanPin(allowed, online, quota: null);
            var model = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string
                ?? Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
            return new Snapshot(Math.Max(1, cores), whole, whole
                ? "the whole machine"
                : string.Create(CultureInfo.InvariantCulture, $"{allowed.Count} of {online.Count} CPUs in its affinity"),
                Signature(model, allowed.Where(online.Contains), new CgroupQuota(true, null)));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const int RelationProcessorCore = 0;
    private const ushort AllProcessorGroups = 0xFFFF;

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint length);

    [DllImport("kernel32")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);
}
