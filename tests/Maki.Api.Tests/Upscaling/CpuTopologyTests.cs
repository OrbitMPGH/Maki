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
    }

    [Fact]
    public void This_machine_reads_at_least_one_core()
    {
        Assert.InRange(CpuTopology.PhysicalCoresAvailable, 1, Environment.ProcessorCount);
    }
}
