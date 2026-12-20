namespace Maki.Api.Tests.Upscaling;
public sealed class IntelGpuDevicesTests : IDisposable {
    private readonly string _root = Directory.CreateTempSubdirectory("maki-sysfs-").FullName;
    public void Dispose() {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) {
        }
    }
    private string Drm => Combine(_root, "sys", "class", "drm");
    private string Dri => Combine(_root, "dev", "dri");
    private void Device(string node, string vendor, string address, bool hasNode = true, string pciClass = "0x030000") {
        var device = Combine(Drm, node, "device");
        Directory.CreateDirectory(device);
        File.WriteAllText(Combine(device, "vendor"), vendor + "\n");
        File.WriteAllText(Combine(device, "class"), pciClass + "\n");
        File.WriteAllText(Combine(device, "uevent"), $"DRIVER=i915\nPCI_CLASS=30000\nPCI_SLOT_NAME={address}\n");
        if (hasNode) { Directory.CreateDirectory(Dri); File.WriteAllText(Combine(Dri, node), string.Empty); }
    }
    [Fact] public void Keeps_Intel_render_nodes_and_guesses_their_type() {
        Device("renderD128", "0x8086", "0000:00:02.0");
        Device("renderD129", "0x8086", "0000:03:00.0");
        Device("renderD130", "0x10de", "0000:01:00.0");
        Device("renderD131", "0x1002", "0000:0a:00.0");
        Device("renderD132", "0x8086", "0000:04:00.0", hasNode: false);
        Device("renderD133", "0x8086", "0000:05:00.0");
        Device("renderD134", "0x8086", "0000:00:0b.0", pciClass: "0x120000");
        Directory.CreateDirectory(Combine(Drm, "card0", "device"));
        var unreadable = Combine(Dri, "renderD133");
        var gpus = IntelGpuDevices.Find(Drm, Dri, node => node != unreadable);
        Equal([new IntelGpu(Combine(Dri, "renderD128"), "0000:00:02.0", Integrated: true, NoAccess: false), new IntelGpu(Combine(Dri, "renderD129"), "0000:03:00.0", Integrated: false, NoAccess: false), new IntelGpu(unreadable, "0000:05:00.0", Integrated: false, NoAccess: true),], gpus);
    }
    [Fact] public void A_remapped_node_is_paired_by_its_device_number() {
        Device("renderD128", "0x8086", "0000:00:02.0", hasNode: false);
        Device("renderD129", "0x8086", "0000:03:00.0", hasNode: false);
        File.WriteAllText(Combine(Drm, "renderD128", "dev"), "226:128\n");
        File.WriteAllText(Combine(Drm, "renderD129", "dev"), "226:129\n");
        Directory.CreateDirectory(Dri);
        var node = Combine(Dri, "renderD128");
        File.WriteAllText(node, string.Empty);
        var numbers = new Dictionary<string, string> { [node] = "226:129" };
        var gpus = IntelGpuDevices.Find(Drm, Dri, _ => true, n => numbers.GetValueOrDefault(n));
        Equal([new IntelGpu(node, "0000:03:00.0", Integrated: false, NoAccess: false)], gpus);
        numbers[node] = "226:200";
        Empty(IntelGpuDevices.Find(Drm, Dri, _ => true, n => numbers.GetValueOrDefault(n)));
        numbers[node] = "226:128";
        Equal([new IntelGpu(node, "0000:00:02.0", Integrated: true, NoAccess: false)], IntelGpuDevices.Find(Drm, Dri, _ => true, n => numbers.GetValueOrDefault(n)));
    }
    [Fact] public void A_node_whose_number_cannot_be_read_is_paired_by_name() { Device("renderD128", "0x8086", "0000:00:02.0"); File.WriteAllText(Combine(Drm, "renderD128", "dev"), "226:128\n"); Single(IntelGpuDevices.Find(Drm, Dri, _ => true, _ => null)); }
    [Fact] public void Device_numbers_come_from_the_node() {
        if (OperatingSystem.IsLinux()) { Equal("1:3", NativeFiles.DeviceNumber("/dev/null")); Null(NativeFiles.DeviceNumber("/proc/self/status")); Null(NativeFiles.DeviceNumber("/nonexistent-maki-node")); }
        else { Null(NativeFiles.DeviceNumber("NUL")); }
    }
    [Fact] public void Nothing_without_sysfs() { Empty(IntelGpuDevices.Find(Combine(_root, "missing"), Dri, _ => true)); }
    [Fact] public void Lists_none_off_Linux() {
        if (!OperatingSystem.IsLinux()) { Empty(IntelGpuDevices.Find()); }
    }
    [Theory] [InlineData("0x8086", "0x030000", true)]
    [InlineData("0X8086", "0x030000", true)]
    [InlineData("0x8086", "0x120000", false)]
    [InlineData("0x10de", "0x030000", false)]
    [InlineData(null, "0x030000", false)]
    [InlineData("0x8086", null, false)]
    public void Only_Intel_display_devices_count(string? vendor, string? pciClass, bool expected) { Equal(expected, IntelGpuDevices.IsIntelDisplay(vendor, pciClass)); }
}
