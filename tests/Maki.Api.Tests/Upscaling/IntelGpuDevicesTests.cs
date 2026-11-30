using Maki.Api.Services.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public sealed class IntelGpuDevicesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maki-sysfs-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Drm => Path.Combine(_root, "sys", "class", "drm");
    private string Dri => Path.Combine(_root, "dev", "dri");

    private void Device(string node, string vendor, string address, bool hasNode = true, string pciClass = "0x030000")
    {
        var device = Path.Combine(Drm, node, "device");
        Directory.CreateDirectory(device);
        File.WriteAllText(Path.Combine(device, "vendor"), vendor + "\n");
        File.WriteAllText(Path.Combine(device, "class"), pciClass + "\n");
        File.WriteAllText(Path.Combine(device, "uevent"), $"DRIVER=i915\nPCI_CLASS=30000\nPCI_SLOT_NAME={address}\n");
        if (hasNode)
        {
            Directory.CreateDirectory(Dri);
            File.WriteAllText(Path.Combine(Dri, node), string.Empty);
        }
    }

    [Fact]
    public void Keeps_Intel_render_nodes_and_guesses_their_type()
    {
        Device("renderD128", "0x8086", "0000:00:02.0");
        Device("renderD129", "0x8086", "0000:03:00.0");
        Device("renderD130", "0x10de", "0000:01:00.0");
        Device("renderD131", "0x1002", "0000:0a:00.0");
        Device("renderD132", "0x8086", "0000:04:00.0", hasNode: false);
        Device("renderD133", "0x8086", "0000:05:00.0");
        Device("renderD134", "0x8086", "0000:00:0b.0", pciClass: "0x120000");
        Directory.CreateDirectory(Path.Combine(Drm, "card0", "device"));

        var unreadable = Path.Combine(Dri, "renderD133");
        var gpus = IntelGpuDevices.Find(Drm, Dri, node => node != unreadable);

        Assert.Equal(
            [
                new IntelGpu(Path.Combine(Dri, "renderD128"), "0000:00:02.0", Integrated: true, NoAccess: false),
                new IntelGpu(Path.Combine(Dri, "renderD129"), "0000:03:00.0", Integrated: false, NoAccess: false),
                new IntelGpu(unreadable, "0000:05:00.0", Integrated: false, NoAccess: true),
            ],
            gpus);
    }

    [Fact]
    public void Nothing_without_sysfs()
    {
        Assert.Empty(IntelGpuDevices.Find(Path.Combine(_root, "missing"), Dri, _ => true));
    }

    [Fact]
    public void Lists_none_off_Linux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Empty(IntelGpuDevices.Find());
        }
    }

    [Theory]
    [InlineData("0x8086", "0x030000", true)]
    [InlineData("0x8086", "0x038000", true)]
    [InlineData("0X8086", "0x030000", true)]
    [InlineData("0x8086", "0x120000", false)]
    [InlineData("0x10de", "0x030000", false)]
    [InlineData("0x1002", "0x030000", false)]
    [InlineData(null, "0x030000", false)]
    [InlineData("0x8086", null, false)]
    public void Only_Intel_display_devices_count(string? vendor, string? pciClass, bool expected)
    {
        Assert.Equal(expected, IntelGpuDevices.IsIntelDisplay(vendor, pciClass));
    }
}
