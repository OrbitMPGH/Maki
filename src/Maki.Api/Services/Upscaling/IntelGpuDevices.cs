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
/// display class, and whose <c>/dev/dri</c> node exists. Nothing here loads a driver, OpenCL or OpenVINO. Linux only;
/// elsewhere the list is empty.
/// </summary>
public static class IntelGpuDevices
{
    public const string IntelVendor = "0x8086";
    public const string IntegratedAddress = "0000:00:02.0";

    public static IReadOnlyList<IntelGpu> Find() =>
        OperatingSystem.IsLinux() ? Find("/sys/class/drm", "/dev/dri", CanOpen) : [];

    /// <param name="drmClass">The folder standing in for <c>/sys/class/drm</c>.</param>
    /// <param name="devDri">The folder standing in for <c>/dev/dri</c>.</param>
    /// <param name="canOpen">Whether a node opens for reading and writing.</param>
    internal static IReadOnlyList<IntelGpu> Find(string drmClass, string devDri, Func<string, bool> canOpen)
    {
        if (!Directory.Exists(drmClass))
        {
            return [];
        }

        var found = new List<(int Number, IntelGpu Gpu)>();
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(drmClass, "renderD*").ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (!int.TryParse(name.AsSpan("renderD".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                continue;
            }

            var device = Path.Combine(entry, "device");
            if (!IsIntelDisplay(ReadLine(Path.Combine(device, "vendor")), ReadLine(Path.Combine(device, "class"))))
            {
                continue;
            }

            var node = Path.Combine(devDri, name);
            if (!File.Exists(node))
            {
                continue;
            }

            var address = PciAddress(device);
            found.Add((number, new IntelGpu(node, address, IsIntegrated(address), !canOpen(node))));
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
