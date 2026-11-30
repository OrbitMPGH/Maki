using System.Globalization;

namespace Maki.Api.Services.Upscaling;

/// <summary>An Intel GPU the kernel lists, before any driver or OpenVINO is involved.</summary>
/// <param name="RenderNode">Its <c>/dev/dri/renderD*</c> node.</param>
/// <param name="PciAddress">Such as <c>0000:03:00.0</c>, or empty when sysfs does not say.</param>
/// <param name="Integrated">The guess from the PCI address: Intel's integrated GPU sits at <c>0000:00:02.0</c>.</param>
/// <param name="NoAccess">The node exists but this process cannot open it for reading and writing.</param>
public sealed record IntelGpu(string RenderNode, string PciAddress, bool Integrated, bool NoAccess);

/// <summary>
/// Intel GPUs found through sysfs: each <c>/sys/class/drm/renderD*</c> whose device has vendor <c>0x8086</c> and a
/// display class, paired with the <c>/dev/dri/renderD*</c> node that has the same major:minor. A container can map a
/// host node under another name (<c>--device /dev/dri/renderD129:/dev/dri/renderD128</c>), so the name alone is only
/// used when a node's number cannot be read. Nothing here loads a driver, OpenCL or OpenVINO. Linux only; elsewhere
/// the list is empty.
/// </summary>
public static class IntelGpuDevices
{
    public const string IntelVendor = "0x8086";
    public const string IntegratedAddress = "0000:00:02.0";

    public static IReadOnlyList<IntelGpu> Find() =>
        OperatingSystem.IsLinux() ? Find("/sys/class/drm", "/dev/dri", CanOpen, NativeFiles.DeviceNumber) : [];

    private sealed record SysfsGpu(string Name, string? Number, string Address);

    /// <param name="drmClass">The folder standing in for <c>/sys/class/drm</c>.</param>
    /// <param name="devDri">The folder standing in for <c>/dev/dri</c>.</param>
    /// <param name="canOpen">Whether a node opens for reading and writing.</param>
    /// <param name="deviceNumber">A node's <c>major:minor</c>, or null when it cannot be read (the name is matched then).</param>
    internal static IReadOnlyList<IntelGpu> Find(
        string drmClass, string devDri, Func<string, bool> canOpen, Func<string, string?>? deviceNumber = null)
    {
        if (!Directory.Exists(drmClass) || !Directory.Exists(devDri))
        {
            return [];
        }

        List<string> entries;
        List<string> nodes;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(drmClass, "renderD*").ToList();
            nodes = Directory.EnumerateFileSystemEntries(devDri, "renderD*").ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var intel = new List<SysfsGpu>();
        foreach (var entry in entries)
        {
            var device = Path.Combine(entry, "device");
            if (IsIntelDisplay(ReadLine(Path.Combine(device, "vendor")), ReadLine(Path.Combine(device, "class"))))
            {
                intel.Add(new SysfsGpu(Path.GetFileName(entry), ReadLine(Path.Combine(entry, "dev")), PciAddress(device)));
            }
        }

        var found = new List<(int Number, IntelGpu Gpu)>();
        foreach (var node in nodes)
        {
            var name = Path.GetFileName(node);
            if (!int.TryParse(name.AsSpan("renderD".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                continue;
            }

            var dev = deviceNumber?.Invoke(node);
            var match = dev is not null
                ? intel.FirstOrDefault(g => g.Number == dev)
                : intel.FirstOrDefault(g => g.Name == name);
            if (match is null)
            {
                continue;
            }

            found.Add((number, new IntelGpu(node, match.Address, IsIntegrated(match.Address), !canOpen(node))));
        }

        return found.OrderBy(f => f.Number).Select(f => f.Gpu).ToList();
    }

    /// <summary>Vendor <c>0x8086</c> and a PCI display class (<c>0x03xxxx</c>).</summary>
    internal static bool IsIntelDisplay(string? vendor, string? pciClass) =>
        string.Equals(vendor, IntelVendor, StringComparison.OrdinalIgnoreCase)
        && pciClass is not null && pciClass.StartsWith("0x03", StringComparison.OrdinalIgnoreCase);

    internal static bool IsIntegrated(string address) => string.Equals(address, IntegratedAddress, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>PCI_SLOT_NAME</c> from the device's <c>uevent</c>, else the name the <c>device</c> link points at.</summary>
    internal static string PciAddress(string device)
    {
        try
        {
            var uevent = Path.Combine(device, "uevent");
            if (File.Exists(uevent))
            {
                foreach (var line in File.ReadLines(uevent))
                {
                    if (line.StartsWith("PCI_SLOT_NAME=", StringComparison.Ordinal))
                    {
                        return line["PCI_SLOT_NAME=".Length..].Trim();
                    }
                }
            }

            if (new DirectoryInfo(device).LinkTarget is { } target)
            {
                return Path.GetFileName(target.TrimEnd('/'));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return string.Empty;
    }

    private static string? ReadLine(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadLines(path).FirstOrDefault()?.Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool CanOpen(string node)
    {
        try
        {
            using var stream = new FileStream(node, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
