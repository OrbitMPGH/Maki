namespace Maki.Api.Services.Upscaling;

public sealed record IntelGpu(string RenderNode, string PciAddress, bool Integrated, bool NoAccess);

// Sysfs Intel GPU discovery without loading any driver; pairs render nodes by major:minor for container remaps.
public static class IntelGpuDevices
{
    public const string IntelVendor = "0x8086";
    public const string IntegratedAddress = "0000:00:02.0";

    private sealed record SysfsGpu(string Name, string? Number, string Address);

    public static IReadOnlyList<IntelGpu> Find() =>
        OperatingSystem.IsLinux() ? Find("/sys/class/drm", "/dev/dri", CanOpen, NativeFiles.DeviceNumber) : [];

    internal static IReadOnlyList<IntelGpu> Find(
        string drmClass, string devDri, Func<string, bool> canOpen, Func<string, string?>? deviceNumber = null)
    {
        if (!Directory.Exists(drmClass) || !Directory.Exists(devDri)) return [];

        List<string> entries, nodes;
        try
        {
            entries = [.. Directory.EnumerateFileSystemEntries(drmClass, "renderD*")];
            nodes = [.. Directory.EnumerateFileSystemEntries(devDri, "renderD*")];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }

        List<SysfsGpu> intel = [];
        foreach (var entry in entries)
        {
            var device = Path.Combine(entry, "device");
            if (IsIntelDisplay(ReadLine(Path.Combine(device, "vendor")), ReadLine(Path.Combine(device, "class"))))
                intel.Add(new SysfsGpu(Path.GetFileName(entry), ReadLine(Path.Combine(entry, "dev")), PciAddress(device)));
        }

        List<(int Number, IntelGpu Gpu)> found = [];
        foreach (var node in nodes)
        {
            var name = Path.GetFileName(node);
            if (!int.TryParse(name.AsSpan("renderD".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number)) continue;
            var dev = deviceNumber?.Invoke(node);
            var match = dev is not null ? intel.FirstOrDefault(g => g.Number == dev) : intel.FirstOrDefault(g => g.Name == name);
            if (match is not null)
                found.Add((number, new IntelGpu(node, match.Address, IsIntegrated(match.Address), !canOpen(node))));
        }

        return [.. found.OrderBy(f => f.Number).Select(f => f.Gpu)];
    }

    internal static bool IsIntelDisplay(string? vendor, string? pciClass) =>
        string.Equals(vendor, IntelVendor, StringComparison.OrdinalIgnoreCase)
        && pciClass is not null && pciClass.StartsWith("0x03", StringComparison.OrdinalIgnoreCase);

    internal static bool IsIntegrated(string address) =>
        string.Equals(address, IntegratedAddress, StringComparison.OrdinalIgnoreCase);

    internal static string PciAddress(string device)
    {
        try
        {
            var uevent = Path.Combine(device, "uevent");
            if (File.Exists(uevent))
            {
                foreach (var line in File.ReadLines(uevent))
                    if (line.StartsWith("PCI_SLOT_NAME=", StringComparison.Ordinal))
                        return line["PCI_SLOT_NAME=".Length..].Trim();
            }

            if (new DirectoryInfo(device).LinkTarget is { } target)
                return Path.GetFileName(target.TrimEnd('/'));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return string.Empty;
    }

    private static string? ReadLine(string path)
    {
        try { return File.Exists(path) ? File.ReadLines(path).FirstOrDefault()?.Trim() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool CanOpen(string node)
    {
        try
        {
            using var _ = new FileStream(node, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
