using Maki.Core.Io;
using Xunit;

namespace Maki.Core.Tests;

public class NativeHeapTests
{
    [Fact]
    public void Jemalloc_info_maps_resident_allocated_metadata_and_exact_dirty_muzzy_pages()
    {
        var info = NativeHeap.BuildJemallocInfo(
            allocated: 20_000_000,
            metadata: 8_000_000,
            resident: 35_000_000,
            mapped: 50_000_000,
            dirtyPages: 12,
            muzzyPages: 3,
            pageSize: 4096,
            retained: 12_000_000);

        Assert.Equal(35_000_000, info.ArenaBytes);
        Assert.Equal(20_000_000, info.InUseBytes);
        Assert.Equal(15_000_000, info.FreeBytes);
        Assert.Equal(50_000_000, info.MappedBytes);
        Assert.Equal(15 * 4096, info.TrimmableBytes);
        Assert.Equal(8_000_000, info.MetadataBytes);
        Assert.Equal(12_000_000, info.RetainedBytes);
    }

    [Fact]
    public void Jemalloc_info_clamps_derived_free_and_trimmable_bytes_at_zero()
    {
        var info = NativeHeap.BuildJemallocInfo(
            allocated: 25_000_000,
            metadata: 8_000_000,
            resident: 24_000_000,
            mapped: 30_000_000,
            dirtyPages: 0,
            muzzyPages: 0,
            pageSize: 4096,
            retained: null);

        Assert.Equal(0, info.FreeBytes);
        Assert.Equal(0, info.TrimmableBytes);
        Assert.Null(info.RetainedBytes);
    }

    /// <summary>The one parse of <c>LD_PRELOAD</c> that the self-test, this test and the browser launcher share.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("/usr/lib/x86_64-linux-gnu/libjemalloc.so.2", true)]
    [InlineData("/opt/libfoo.so libjemalloc.so", true)]
    [InlineData("/opt/libfoo.so:/opt/libjemalloc_extra.so", false)]
    public void Preloads_jemalloc_reads_every_preload_entry(string? preload, bool expected) =>
        Assert.Equal(expected, NativeHeap.PreloadsJemalloc(preload));

    [Fact]
    public void Read_and_trim_match_platform_behaviour()
    {
        var beforeTrims = NativeHeap.Trims;
        NativeHeap.Trim();

        if (OperatingSystem.IsLinux())
        {
            var allocator = NativeHeap.Allocator;
            Assert.NotNull(allocator);
            Assert.Contains(allocator, new[] { "glibc", "jemalloc", "unknown" });

            var preload = Environment.GetEnvironmentVariable("LD_PRELOAD");
            var expectsJemalloc = NativeHeap.PreloadsJemalloc(preload);

            if (expectsJemalloc)
            {
                Assert.Equal("jemalloc", allocator);
            }

            if (allocator is "glibc" or "jemalloc")
            {
                Assert.True(NativeHeap.Trims > beforeTrims);
                var info = NativeHeap.Read();
                Assert.NotNull(info);
                Assert.True(info.ArenaBytes > 0);
                Assert.True(info.InUseBytes >= 0);
                Assert.True(info.FreeBytes >= 0);
                Assert.True(info.TrimmableBytes >= 0);
            }
        }
        else
        {
            Assert.Null(NativeHeap.Allocator);
            Assert.Null(NativeHeap.Read());
            Assert.Equal(beforeTrims, NativeHeap.Trims);
        }
    }
}
