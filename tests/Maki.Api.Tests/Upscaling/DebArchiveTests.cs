using System.Formats.Tar;
using Maki.Api.Services.Upscaling;
using static Maki.Api.Tests.Upscaling.GpuRuntimeTests;

namespace Maki.Api.Tests.Upscaling;

public sealed class DebArchiveTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("maki-deb-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Write(byte[] deb)
    {
        var path = Path.Combine(_temp, Guid.NewGuid().ToString("N") + ".deb");
        File.WriteAllBytes(path, deb);
        return path;
    }

    private List<string> ExtractAll(string package)
    {
        var offered = new List<string>();
        var output = Path.Combine(_temp, "out");
        Directory.CreateDirectory(output);
        DebArchive.Extract(package, name =>
        {
            offered.Add(name);
            return Path.Combine(output, offered.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        });
        return offered;
    }

    [Theory]
    [InlineData("data.tar.zst")]
    [InlineData("data.tar.gz")]
    [InlineData("data.tar")]
    public void Only_regular_files_are_offered(string dataMember)
    {
        var package = Write(Deb(
        [
            Entry("./usr/lib/libone.so.1", "one"),
            Link("./usr/lib/libone.so", "libone.so.1", TarEntryType.SymbolicLink),
            Link("./usr/lib/libtwo.so.1", "./usr/lib/libone.so.1", TarEntryType.HardLink),
            ("./usr/lib/folder/", null, TarEntryType.Directory, null),
            Entry("./usr/share/doc/one/copyright", "MIT"),
        ], dataMember));

        Assert.Equal(["usr/lib/libone.so.1", "usr/share/doc/one/copyright"], ExtractAll(package));
        Assert.Equal("one", File.ReadAllText(Path.Combine(_temp, "out", "1")));
    }

    [Fact]
    public void A_file_that_is_not_an_ar_archive_is_refused()
    {
        var package = Write("PK\u0003\u0004 not a deb at all"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => ExtractAll(package));
    }

    [Fact]
    public void A_truncated_member_is_refused()
    {
        var whole = Deb([Entry("./usr/lib/libone.so.1", new string('x', 4096))]);
        var package = Write(whole[..^200]);
        var ex = Record.Exception(() => ExtractAll(package));
        Assert.True(ex is InvalidDataException or EndOfStreamException or ZstdSharp.ZstdException, ex?.GetType().Name);
    }

    [Fact]
    public void A_damaged_member_header_is_refused()
    {
        var deb = new MemoryStream();
        deb.Write("!<arch>\n"u8);
        deb.Write("debian-binary   0           0     0     100644  4         XX"u8);
        Assert.Throws<InvalidDataException>(() => ExtractAll(Write(deb.ToArray())));
    }

    [Fact]
    public void A_package_without_a_data_member_is_refused()
    {
        var deb = new MemoryStream();
        deb.Write("!<arch>\n"u8);
        Member(deb, "debian-binary", "2.0\n"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => ExtractAll(Write(deb.ToArray())));
    }

    [Fact]
    public void An_unknown_compression_is_refused()
    {
        var deb = new MemoryStream();
        deb.Write("!<arch>\n"u8);
        Member(deb, "data.tar.xz", new byte[16]);
        Assert.Throws<InvalidDataException>(() => ExtractAll(Write(deb.ToArray())));
    }
}
