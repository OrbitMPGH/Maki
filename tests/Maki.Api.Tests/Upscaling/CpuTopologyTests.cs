using Maki.Api.Services.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public class CpuTopologyTests
{
    /// <summary>
    /// An i5-14500 as sysfs shows it: six P-cores with two threads each (CPUs 0 to 11, core ids 0, 8, ... 40)
    /// and eight E-cores of one thread (CPUs 12 to 19, core ids 48 to 55), one package.
    /// </summary>
    private static readonly Dictionary<int, (int Package, int Core)> I5_14500 =
        Enumerable.Range(0, 20).ToDictionary(cpu => cpu, cpu => (0, cpu < 12 ? cpu / 2 * 8 : 48 + cpu - 12));

    [Theory]
    [InlineData("0-19", new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19 })]
    [InlineData("0,2,4,6", new[] { 0, 2, 4, 6 })]
    [InlineData("0-3,8-11\n", new[] { 0, 1, 2, 3, 8, 9, 10, 11 })]
    [InlineData("5", new[] { 5 })]
    public void Cpu_lists_parse_in_every_kernel_form(string text, int[] cpus)
    {
        Assert.Equal(cpus, CpuTopology.ParseCpuList(text));
    }

    [Fact]
    public void The_allowed_list_is_read_from_proc_self_status()
    {
        const string status = "Name:\tdotnet\nCpus_allowed:\tfffff\nCpus_allowed_list:\t0-3,8-11\nMems_allowed:\t1\n";

        Assert.Equal([0, 1, 2, 3, 8, 9, 10, 11], CpuTopology.ParseAllowedFromStatus(status)!);
        Assert.Null(CpuTopology.ParseAllowedFromStatus("Name:\tdotnet\n"));
    }

    [Theory]
    [InlineData("max 100000\n", null)]
    [InlineData("400000 100000\n", 4.0)]
    [InlineData("150000 100000", 1.5)]
    public void Cgroup_v2_cpu_max_gives_the_quota_in_cpus(string text, double? quota)
    {
        Assert.Equal(quota, CpuTopology.ParseCpuMax(text));
    }

    [Theory]
    [InlineData("-1\n", "100000\n", null)]
    [InlineData("200000\n", "100000\n", 2.0)]
    public void Cgroup_v1_quota_of_minus_one_is_no_quota(string quota, string period, double? cpus)
    {
        Assert.Equal(cpus, CpuTopology.ParseCfsQuota(quota, period));
    }

    [Fact]
    public void A_hybrid_cpu_with_smt_counts_each_core_once()
    {
        Assert.Equal(14, CpuTopology.PhysicalCores(CpuTopology.ParseCpuList("0-19"), I5_14500, quota: null));
    }

    [Fact]
    public void A_sparse_mask_counts_only_the_cores_it_touches()
    {
        Assert.Equal(4, CpuTopology.PhysicalCores(CpuTopology.ParseCpuList("0,2,4,6"), I5_14500, quota: null));
        Assert.Equal(2, CpuTopology.PhysicalCores(CpuTopology.ParseCpuList("0,1,2,3"), I5_14500, quota: null));
    }

    [Theory]
    [InlineData(4.0, 4)]
    [InlineData(1.5, 2)]
    [InlineData(32.0, 14)]
    public void A_quota_caps_the_cores_rounded_up(double quota, int cores)
    {
        Assert.Equal(cores, CpuTopology.PhysicalCores(CpuTopology.ParseCpuList("0-19"), I5_14500, quota));
    }

    [Fact]
    public void Pinning_is_allowed_only_on_the_whole_machine_without_a_quota()
    {
        var all = CpuTopology.ParseCpuList("0-19");

        Assert.True(CpuTopology.CanPin(all, CpuTopology.ParseCpuList("0-19"), quota: null));
        Assert.False(CpuTopology.CanPin(all, CpuTopology.ParseCpuList("0-19"), quota: 4.0));
        Assert.False(CpuTopology.CanPin(CpuTopology.ParseCpuList("0,2,4,6"), all, quota: null));
        Assert.True(CpuTopology.CanPin(CpuTopology.ParseCpuList("0-63"), all, quota: null));
    }

    private const string V2Mount = "35 24 0:30 / /sys/fs/cgroup rw,nosuid,nodev,noexec,relatime shared:9 - cgroup2 cgroup2 rw,nsdelegate\n";

    private static Func<string, string?> Files(params (string Path, string Text)[] files) =>
        path => files.FirstOrDefault(f => f.Path == path).Text;

    [Fact]
    public void A_systemd_service_quota_is_found_below_a_parent_without_one()
    {
        var quota = CpuTopology.ReadCgroupQuota("0::/system.slice/maki.service\n",
            "22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n" + V2Mount,
            Files(
                ("/sys/fs/cgroup/system.slice/maki.service/cgroup.controllers", "cpu memory pids\n"),
                ("/sys/fs/cgroup/system.slice/maki.service/cpu.max", "200000 100000\n"),
                ("/sys/fs/cgroup/system.slice/cpu.max", "max 100000\n")));

        Assert.Equal(new CpuTopology.CgroupQuota(true, 2.0), quota);
    }

    [Fact]
    public void The_tightest_quota_on_the_way_up_wins()
    {
        var quota = CpuTopology.ReadCgroupQuota("0::/system.slice/docker-abc.scope\n", V2Mount,
            Files(
                ("/sys/fs/cgroup/system.slice/docker-abc.scope/cgroup.controllers", "cpu\n"),
                ("/sys/fs/cgroup/system.slice/docker-abc.scope/cpu.max", "400000 100000\n"),
                ("/sys/fs/cgroup/system.slice/cpu.max", "150000 100000\n"),
                ("/sys/fs/cgroup/cpu.max", "max 100000\n")));

        Assert.Equal(new CpuTopology.CgroupQuota(true, 1.5), quota);
    }

    [Fact]
    public void A_container_at_its_own_cgroup_root_reads_the_mount_point()
    {
        var quota = CpuTopology.ReadCgroupQuota("0::/\n", V2Mount,
            Files(("/sys/fs/cgroup/cgroup.controllers", "cpu\n"), ("/sys/fs/cgroup/cpu.max", "400000 100000\n")));
        var none = CpuTopology.ReadCgroupQuota("0::/\n", V2Mount, Files(("/sys/fs/cgroup/cgroup.controllers", "cpu\n")));

        Assert.Equal(new CpuTopology.CgroupQuota(true, 4.0), quota);
        Assert.Equal(new CpuTopology.CgroupQuota(true, null), none);
    }

    [Fact]
    public void Cgroup_v1_reads_the_cpu_hierarchy_under_its_mount_root()
    {
        const string cgroup = "12:memory:/docker/abc\n4:cpu,cpuacct:/docker/abc\n1:name=systemd:/docker/abc\n0::/\n";
        const string mountinfo =
            "40 30 0:35 /docker/abc /sys/fs/cgroup/memory ro,nosuid master:15 - cgroup cgroup rw,memory\n" +
            "41 30 0:36 /docker/abc /sys/fs/cgroup/cpu,cpuacct ro,nosuid master:16 - cgroup cgroup rw,cpu,cpuacct\n";

        var quota = CpuTopology.ReadCgroupQuota(cgroup, mountinfo,
            Files(
                ("/sys/fs/cgroup/cpu,cpuacct/cpu.cfs_quota_us", "150000\n"),
                ("/sys/fs/cgroup/cpu,cpuacct/cpu.cfs_period_us", "100000\n")));

        Assert.Equal((1, "/docker/abc"), CpuTopology.ParseProcCgroup(cgroup));
        Assert.Equal(new CpuTopology.CgroupQuota(true, 1.5), quota);
    }

    [Fact]
    public void Cgroup_v1_on_a_host_walks_up_from_the_process_cgroup()
    {
        var quota = CpuTopology.ReadCgroupQuota("3:cpu,cpuacct:/system.slice/maki.service\n",
            "41 30 0:36 / /sys/fs/cgroup/cpu,cpuacct rw,nosuid shared:16 - cgroup cgroup rw,cpu,cpuacct\n",
            Files(
                ("/sys/fs/cgroup/cpu,cpuacct/system.slice/maki.service/cpu.cfs_quota_us", "-1\n"),
                ("/sys/fs/cgroup/cpu,cpuacct/system.slice/maki.service/cpu.cfs_period_us", "100000\n"),
                ("/sys/fs/cgroup/cpu,cpuacct/system.slice/cpu.cfs_quota_us", "300000\n"),
                ("/sys/fs/cgroup/cpu,cpuacct/system.slice/cpu.cfs_period_us", "100000\n")));

        Assert.Equal(new CpuTopology.CgroupQuota(true, 3.0), quota);
    }

    [Fact]
    public void An_unreadable_or_unmapped_cgroup_is_unknown()
    {
        var readable = Files(("/sys/fs/cgroup/cgroup.controllers", "cpu\n"));

        Assert.Equal(CpuTopology.CgroupQuota.Unknown, CpuTopology.ReadCgroupQuota(null, V2Mount, readable));
        Assert.Equal(CpuTopology.CgroupQuota.Unknown, CpuTopology.ReadCgroupQuota("0::/\n", null, readable));
        Assert.Equal(CpuTopology.CgroupQuota.Unknown,
            CpuTopology.ReadCgroupQuota("0::/\n", V2Mount, _ => throw new UnauthorizedAccessException()));
        // No cgroup2 mount, a cgroup outside the mount's root, and a folder that is not there.
        Assert.Equal(CpuTopology.CgroupQuota.Unknown,
            CpuTopology.ReadCgroupQuota("0::/\n", "22 1 8:1 / / rw - ext4 /dev/sda1 rw\n", readable));
        Assert.Equal(CpuTopology.CgroupQuota.Unknown,
            CpuTopology.ReadCgroupQuota("0::/a\n", "35 24 0:30 /b /sys/fs/cgroup rw - cgroup2 cgroup2 rw\n", readable));
        Assert.Equal(CpuTopology.CgroupQuota.Unknown, CpuTopology.ReadCgroupQuota("0::/gone.scope\n", V2Mount, readable));
    }

    [Fact]
    public void Cgroup_folders_run_from_the_process_up_to_the_mount_point()
    {
        Assert.Equal(["/sys/fs/cgroup/a/b", "/sys/fs/cgroup/a", "/sys/fs/cgroup"], CpuTopology.CgroupFolders("/a/b", "/", "/sys/fs/cgroup")!);
        Assert.Equal(["/sys/fs/cgroup/c", "/sys/fs/cgroup"], CpuTopology.CgroupFolders("/a/b/c", "/a/b", "/sys/fs/cgroup")!);
        Assert.Equal(["/sys/fs/cgroup"], CpuTopology.CgroupFolders("/", "/", "/sys/fs/cgroup")!);
        Assert.Null(CpuTopology.CgroupFolders("/a/../b", "/", "/sys/fs/cgroup"));
    }

    [Fact]
    public void Mountinfo_paths_are_unescaped()
    {
        var mount = CpuTopology.ParseCgroupMount(@"35 24 0:30 / /mnt/cgroup\040root rw - cgroup2 cgroup2 rw", 2);

        Assert.Equal(("/", "/mnt/cgroup root"), mount);
    }

    private static (int, int)? SmtPairs(int cpu) =>
        cpu < 4 ? (0, cpu / 2) : throw new IOException($"cpu{cpu} is offline and has no topology");

    [Fact]
    public void Allowed_cpus_that_are_offline_are_not_looked_up()
    {
        var snapshot = CpuTopology.Compute(CpuTopology.ParseCpuList("0-7"), CpuTopology.ParseCpuList("0-3"), SmtPairs,
            new CpuTopology.CgroupQuota(true, null));

        Assert.Equal((2, true), (snapshot.PhysicalCores, snapshot.MayPin));
    }

    [Fact]
    public void A_cpu_reporting_minus_one_counts_as_its_own_core()
    {
        var all = CpuTopology.ParseCpuList("0-7");
        var known = new CpuTopology.CgroupQuota(true, null);

        var vm = CpuTopology.Compute(all, all, _ => (-1, -1), known);
        var noCore = CpuTopology.Compute(all, all, _ => (0, -1), known);
        var unreadable = CpuTopology.Compute(all, all, _ => null, known);

        Assert.Equal((8, 8, 8), (vm.PhysicalCores, noCore.PhysicalCores, unreadable.PhysicalCores));
    }

    [Fact]
    public void Only_the_whole_machine_with_a_known_quota_may_pin()
    {
        var all = CpuTopology.ParseCpuList("0-3");
        static (int, int)? Cores(int cpu) => (0, cpu);

        var whole = CpuTopology.Compute(all, all, Cores, new CpuTopology.CgroupQuota(true, null));
        var quota = CpuTopology.Compute(all, all, Cores, new CpuTopology.CgroupQuota(true, 2.0));
        var unknown = CpuTopology.Compute(all, all, Cores, CpuTopology.CgroupQuota.Unknown);
        var sparse = CpuTopology.Compute(CpuTopology.ParseCpuList("0,2"), all, Cores, new CpuTopology.CgroupQuota(true, null));

        Assert.Equal((4, true, "the whole machine"), (whole.PhysicalCores, whole.MayPin, whole.Detail));
        Assert.Equal((2, false, "a CPU quota of 2 CPUs"), (quota.PhysicalCores, quota.MayPin, quota.Detail));
        Assert.Equal((4, false), (unknown.PhysicalCores, unknown.MayPin));
        Assert.Equal((2, false, "2 of 4 online CPUs allowed"), (sparse.PhysicalCores, sparse.MayPin, sparse.Detail));
    }

    [Fact]
    public void The_snapshot_is_reused_within_its_max_age()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), CpuTopology.MaxAge);
        Assert.Equal(CpuTopology.Current, CpuTopology.Current);
    }

    [Fact]
    public void This_machine_reads_at_least_one_core()
    {
        Assert.InRange(CpuTopology.PhysicalCoresAvailable, 1, Environment.ProcessorCount);
    }

    [Fact]
    public void The_signature_names_the_cpu_the_usable_cpus_and_the_quota()
    {
        var all = CpuTopology.ParseCpuList("0-19");
        const string cpuinfo = "processor\t: 0\nvendor_id\t: GenuineIntel\nmodel name\t: 13th Gen Intel(R) Core(TM) i5-14500\nflags\t: fpu\n";
        var model = CpuTopology.ParseModelName(cpuinfo);

        var whole = CpuTopology.Compute(all, all, cpu => I5_14500[cpu], new CpuTopology.CgroupQuota(true, null), model);
        var sparse = CpuTopology.Compute(CpuTopology.ParseCpuList("0,2,4,6,8,10,12,14"), all, cpu => I5_14500[cpu],
            new CpuTopology.CgroupQuota(true, null), model);
        var quota = CpuTopology.Compute(all, all, cpu => I5_14500[cpu], new CpuTopology.CgroupQuota(true, 4), model);

        Assert.Equal("13th Gen Intel(R) Core(TM) i5-14500 | 0-19 | max", whole.Signature);
        Assert.Equal("13th Gen Intel(R) Core(TM) i5-14500 | 0,2,4,6,8,10,12,14 | max", sparse.Signature);
        Assert.Equal("13th Gen Intel(R) Core(TM) i5-14500 | 0-19 | 4", quota.Signature);
        Assert.Null(CpuTopology.ParseModelName("processor\t: 0\n"));
        Assert.Equal("0-3,8,10-11", CpuTopology.FormatCpuList([11, 0, 1, 2, 3, 8, 10]));
        Assert.NotEmpty(CpuTopology.Current.Signature);
    }
}
