using Aiursoft.LicenseServer.Entities;

namespace Aiursoft.LicenseServer.Services.Licensing;

public enum DeviceCategory
{
    Desktop = 0,
    Laptop = 1,
    VirtualMachine = 2,
    Server = 3
}

public static class DevicePresentationHelper
{
    private static readonly string[] VirtualMachineKeywords =
    [
        "qemu", "kvm", "vmware", "virtualbox", "vbox", "hyper-v",
        "virtual machine", "parallels", "xen", "bochs", "innotek",
        "utm", "bhyve", "proxmox", "standard pc (q35", "standard pc (i440fx"
    ];

    private static readonly string[] LaptopKeywords =
    [
        "thinkpad", "ideapad", "yoga", "legion", "macbook", "xps",
        "latitude", "inspiron", "zenbook", "vivobook", "zephyrus",
        "rog flow", "surface laptop", "surface pro", "surface book",
        "elitebook", "probook", "spectre", "envy", "pavilion", "omen",
        "framework", "matebook", "magicbook", "razer blade", "lg gram",
        "swift", "aspire", "helios", "stealth", "laptop", "notebook",
        "portable", "chromebook", "thinkbook", "gram 1", "proart p16", "proart px",
        "ux54", "ux53", "ux34", "ux42", "um54", "um34", "ga40", "ga50", "g513",
        "x1 carbon", "t14", "t16", "p14s", "p16s", "x13"
    ];

    private static readonly string[] ServerKeywords =
    [
        "poweredge", "proliant", "thinksystem", "supermicro",
        "epyc", "xeon", "rack", "nas", "synology", "server"
    ];

    public static DeviceCategory ClassifyDevice(string? motherboardModel, string? hostname)
    {
        var combined = $"{motherboardModel} {hostname}".Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(combined))
        {
            return DeviceCategory.Desktop;
        }

        if (ContainsAny(combined, VirtualMachineKeywords))
        {
            return DeviceCategory.VirtualMachine;
        }

        if (ContainsAny(combined, LaptopKeywords))
        {
            return DeviceCategory.Laptop;
        }

        if (ContainsAny(combined, ServerKeywords))
        {
            return DeviceCategory.Server;
        }

        return DeviceCategory.Desktop;
    }

    public static string GetLucideIcon(DeviceCategory category) => category switch
    {
        DeviceCategory.Laptop => "laptop",
        DeviceCategory.VirtualMachine => "layers",
        DeviceCategory.Server => "server",
        _ => "monitor"
    };

    public static string GetCategoryIconClass(DeviceCategory category) => category switch
    {
        DeviceCategory.Laptop => "lp-icon-laptop",
        DeviceCategory.VirtualMachine => "lp-icon-vm",
        DeviceCategory.Server => "lp-icon-server",
        _ => "lp-icon-desktop"
    };

    public static string GetCategoryLabel(DeviceCategory category) => category switch
    {
        DeviceCategory.Laptop => "Laptop",
        DeviceCategory.VirtualMachine => "Virtual Machine",
        DeviceCategory.Server => "Server",
        _ => "Desktop"
    };

    public static string GetDisplayName(LicenseActivation activation)
    {
        if (!string.IsNullOrWhiteSpace(activation.Nickname))
        {
            return activation.Nickname.Trim();
        }

        if (!string.IsNullOrWhiteSpace(activation.Hostname))
        {
            return activation.Hostname.Trim();
        }

        if (!string.IsNullOrWhiteSpace(activation.MotherboardModel))
        {
            return activation.MotherboardModel.Trim();
        }

        return "AnduinOS PC";
    }

    public static string GetHardwareSummary(LicenseActivation activation)
    {
        if (!string.IsNullOrWhiteSpace(activation.MotherboardModel))
        {
            return activation.MotherboardModel.Trim();
        }

        if (!string.IsNullOrWhiteSpace(activation.Hostname))
        {
            return activation.Hostname.Trim();
        }

        return "AnduinOS 2 Pro";
    }

    public static string GetEditionDisplayName(string? productEdition)
    {
        if (string.IsNullOrWhiteSpace(productEdition))
        {
            return "AnduinOS 2 Pro";
        }

        return productEdition.Trim().ToLowerInvariant() switch
        {
            "anduinos-pro-2" => "AnduinOS 2 Pro",
            _ => productEdition.Trim()
        };
    }

    public static int GetUsagePercent(int used, int max)
    {
        if (max <= 0)
        {
            return used > 0 ? 100 : 0;
        }

        var raw = (int)Math.Round(used * 100.0 / max, MidpointRounding.AwayFromZero);
        return Math.Clamp(raw, 0, 100);
    }

    public static string GetUsageBarClass(int used, int max)
    {
        var pct = GetUsagePercent(used, max);
        if (pct >= 100)
        {
            return "bg-danger";
        }

        if (pct >= 80)
        {
            return "bg-warning";
        }

        return "bg-success";
    }

    public static (string Icon, string BadgeClass) GetChannelMeta(LicenseIssueChannel channel) => channel switch
    {
        LicenseIssueChannel.Website => ("globe", "bg-primary-subtle text-primary"),
        LicenseIssueChannel.Paddle => ("credit-card", "bg-info-subtle text-info"),
        LicenseIssueChannel.Taobao => ("shopping-bag", "bg-warning-subtle text-warning"),
        LicenseIssueChannel.Amazon => ("package", "bg-warning-subtle text-warning"),
        LicenseIssueChannel.Gift => ("gift", "bg-success-subtle text-success"),
        LicenseIssueChannel.Internal => ("wrench", "bg-secondary-subtle text-secondary"),
        _ => ("circle-dot", "bg-secondary-subtle text-secondary")
    };

    private static bool ContainsAny(string haystack, string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            if (haystack.Contains(keyword, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
