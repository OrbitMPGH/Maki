using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Maki.Api.Services.Upscaling;

/// <summary>
/// The CPUs this process may run on, the physical cores among them and any CPU quota, read once per
/// process. OpenVINO's CPU engine sizes its streams from <see cref="PhysicalCoresAvailable"/> and pins
/// them only when <see cref="MayPin"/>: pinning under a partial cpuset is what crashed OpenVINO 2026.4.1
/// in a container. The parsers take text, so tests feed them fixtures.
/// </summary>
internal static class CpuTopology
{
    private static readonly Lazy<Snapshot> Current = new(Read);

    /// <summary>Physical cores among the CPUs this process may use, capped by a CPU quota.</summary>
    public static int PhysicalCoresAvailable => Current.Value.PhysicalCores;

    /// <summary>The process may use the whole machine: every online CPU and no quota.</summary>
    public static bool MayPin => Current.Value.MayPin;

    internal readonly record struct Snapshot(int PhysicalCores, bool MayPin);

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

    /// <summary>Distinct <c>(physical_package_id, core_id)</c> pairs over <paramref name="allowed"/>, capped by the quota rounded up.</summary>
    public static int PhysicalCores(
        IEnumerable<int> allowed, IReadOnlyDictionary<int, (int Package, int Core)> topology, double? quota)
    {
        var cores = allowed.Select(cpu => topology.TryGetValue(cpu, out var at) ? at : (-1, cpu)).Distinct().Count();
        return quota is { } q ? Math.Max(1, Math.Min(cores, (int)Math.Ceiling(q))) : Math.Max(1, cores);
    }

    public static bool CanPin(IReadOnlySet<int> allowed, IReadOnlySet<int> online, double? quota) =>
        quota is null && allowed.SetEquals(online);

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
        return new Snapshot(Environment.ProcessorCount, false);
    }

    private static Snapshot ReadLinux()
    {
        var allowed = ParseAllowedFromStatus(File.ReadAllText("/proc/self/status"))
            ?? throw new InvalidOperationException("No Cpus_allowed_list.");
        var online = ParseCpuList(File.ReadAllText("/sys/devices/system/cpu/online"));
        var quota = ReadQuota();
        var topology = new Dictionary<int, (int, int)>();
        foreach (var cpu in allowed)
        {
            var folder = $"/sys/devices/system/cpu/cpu{cpu}/topology";
            topology[cpu] = (ReadInt(Path.Combine(folder, "physical_package_id")), ReadInt(Path.Combine(folder, "core_id")));
        }

        return new Snapshot(PhysicalCores(allowed, topology, quota), CanPin(allowed, online, quota));

        static int ReadInt(string path) => int.Parse(File.ReadAllText(path).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    private static double? ReadQuota()
    {
        if (File.Exists("/sys/fs/cgroup/cpu.max"))
        {
            return ParseCpuMax(File.ReadAllText("/sys/fs/cgroup/cpu.max"));
        }

        foreach (var folder in new[] { "/sys/fs/cgroup/cpu", "/sys/fs/cgroup/cpu,cpuacct" })
        {
            var quota = Path.Combine(folder, "cpu.cfs_quota_us");
            var period = Path.Combine(folder, "cpu.cfs_period_us");
            if (File.Exists(quota) && File.Exists(period))
            {
                return ParseCfsQuota(File.ReadAllText(quota), File.ReadAllText(period));
            }
        }

        return null;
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

            return new Snapshot(Math.Max(1, cores), CanPin(allowed, online, quota: null));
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
