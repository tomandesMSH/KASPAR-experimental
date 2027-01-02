using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace KASPAR.Services.Tweaks;

/// <summary>What Windows knows about one device, before anything is made of it.</summary>
/// <param name="Id">Names this one device. Of a USB device it can hold the serial number, so it is never shown.</param>
/// <param name="Code">The number Device Manager shows as the error code.</param>
/// <param name="BusName">What the device calls itself. Often all there is without a driver.</param>
/// <param name="HardwareIds">The most exact one first.</param>
internal sealed record DeviceFacts(
    string Id, uint Code, string? FriendlyName, string? Description, string? BusName, string? Manufacturer,
    IReadOnlyList<string> HardwareIds, IReadOnlyList<string> CompatibleIds);

internal enum DeviceFix
{
    None,
    TurnOn,
    Restart,
}

/// <param name="Kind">What it is for, such as Wi-Fi, if its ids tell and the name does not have to be enough; or null.</param>
/// <param name="HardwareId">Finds the driver in a search engine, or null.</param>
internal sealed record DeviceProblem(
    string Id, uint Code, string Name, string? Maker, string? Kind, string? HardwareId, SecurityLevel Level, string Problem, string Advice, DeviceFix Fix)
{
    public bool NeedsDriver => Devices.IsWithoutDriver(Code);

    /// <summary>For example "Wi-Fi or another network, made by Intel"; empty if nothing is known.</summary>
    public string About => (Kind, Maker) switch
    {
        ({ } kind, { } maker) => $"{kind}, made by {maker}",
        ({ } kind, null) => kind,
        (null, { } maker) => $"Made by {maker}",
        _ => "",
    };

    public string State => $"{Problem} (code {Code}). {Advice}";
}

/// <summary>Finds the devices that Device Manager marks, and says what is wrong in plain words.</summary>
internal static partial class Devices
{
    internal const uint NotConfigured = 1, CannotStart = 10, TurnedOff = 22, NoDriver = 28, ReportedProblems = 43;

    private const int RestartRequired = 3010;

    /// <summary>The present devices with a problem, the ones that need attention first. Changes nothing.</summary>
    public static IReadOnlyList<DeviceProblem> Read() => Describe(ReadFacts());

    internal static IReadOnlyList<DeviceProblem> Describe(IEnumerable<DeviceFacts> devices) => devices
        .Select(Describe)
        .OrderByDescending(d => d.Level == SecurityLevel.Problem)
        .ThenByDescending(d => d.NeedsDriver)
        .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    internal static bool IsWithoutDriver(uint code) => code is NotConfigured or NoDriver;

    internal static DeviceProblem Describe(DeviceFacts device)
    {
        var kind = KindOf(device.HardwareIds.Concat(device.CompatibleIds));
        var name = new[] { device.FriendlyName, device.Description, device.BusName }
            .Select(n => n?.Trim()).FirstOrDefault(n => !string.IsNullOrEmpty(n));
        var (level, problem, advice) = Explain(device.Code);
        return new DeviceProblem(device.Id, device.Code, name ?? "Unknown device",
            // Without a driver Windows has no maker, and "(Standard system devices)" is none.
            device.HardwareIds.Select(MakerOf).FirstOrDefault(m => m is not null)
                ?? (device.Manufacturer?.Trim() is { Length: > 0 } maker && maker[0] != '(' ? maker : null),
            kind, device.HardwareIds.FirstOrDefault(), level, problem, advice,
            device.Code switch
            {
                TurnedOff => DeviceFix.TurnOn,
                CannotStart or ReportedProblems => DeviceFix.Restart,
                _ => DeviceFix.None,
            });
    }

    private const string GetDriver = "Look in the optional updates of Windows, and then on the website of the maker of the PC or the device";
    private const string Reinstall = "Install its driver again, from the website of the maker of the PC or the device";
    private const string RestartPc = "Restart the PC";

    /// <summary>The codes of Device Manager. Something the user or the PC chose is a note and no problem.</summary>
    private static (SecurityLevel Level, string Problem, string Advice) Explain(uint code) => code switch
    {
        NotConfigured or NoDriver => (SecurityLevel.Problem, "Has no driver", GetDriver),
        3 => (SecurityLevel.Problem, "Its driver is damaged, or the memory is full", Reinstall),
        9 => (SecurityLevel.Problem, "Does not identify itself correctly", "It may be defective. Ask its maker for newer firmware"),
        CannotStart => (SecurityLevel.Problem, "Cannot start", $"Restart the device here. If that does not help: {Lower(Reinstall)}"),
        12 => (SecurityLevel.Problem, "Gets no free resources", "Remove a device you do not need, or update the BIOS of the PC"),
        14 => (SecurityLevel.Note, "Works only after a restart", RestartPc),
        16 => (SecurityLevel.Problem, "Windows does not know all resources it uses", Reinstall),
        18 => (SecurityLevel.Problem, "Its driver has to be installed again", Reinstall),
        19 => (SecurityLevel.Problem, "Its settings in the registry are damaged", "Uninstall it in Device Manager and restart the PC"),
        21 => (SecurityLevel.Note, "Windows is removing it", RestartPc),
        TurnedOff => (SecurityLevel.Note, "Is turned off", "Turn it on if you need it. Somebody may have turned it off on purpose"),
        24 => (SecurityLevel.Problem, "Is missing, defective or has no complete driver", $"Check how it is connected. If that does not help: {Lower(Reinstall)}"),
        29 => (SecurityLevel.Note, "Is turned off in the BIOS", "Turn it on in the BIOS of the PC if you need it"),
        31 => (SecurityLevel.Problem, "Windows cannot load its driver", Reinstall),
        32 => (SecurityLevel.Problem, "The service of its driver is turned off", Reinstall),
        37 or 39 or 40 or 41 => (SecurityLevel.Problem, "Its driver does not load", Reinstall),
        38 => (SecurityLevel.Note, "An older copy of its driver is still loaded", RestartPc),
        42 => (SecurityLevel.Problem, "Windows found it twice", RestartPc),
        ReportedProblems => (SecurityLevel.Problem, "Reported a problem and was stopped",
            $"Restart the device here, or unplug it for a moment. If that does not help: {Lower(Reinstall)}"),
        44 => (SecurityLevel.Problem, "A program or service shut it down", RestartPc),
        47 => (SecurityLevel.Note, "Is ready to be unplugged", "Unplug it, and plug it in again to use it"),
        48 => (SecurityLevel.Problem, "Windows blocks its driver because it causes trouble", "Get a newer driver from its maker"),
        51 => (SecurityLevel.Note, "Waits for another device", "Solve the problem of the other device first"),
        52 => (SecurityLevel.Problem, "Its driver has no valid signature", "Get a signed driver from its maker. Do not turn off the check of signatures for it"),
        53 => (SecurityLevel.Note, "Is reserved for debugging Windows", "Only matters to developers, who turned this on"),
        54 => (SecurityLevel.Note, "Is being reset", "Look again in a moment, or restart the PC"),
        _ => (SecurityLevel.Problem, "Does not work", "Search the web for this code of Device Manager"),
    };

    private static string Lower(string text) => char.ToLowerInvariant(text[0]) + text[1..];

    // ─── Ids ────────────────────────────────────────────────────────────────

    /// <summary>What a device is for, from the class that PCI and USB devices have to name. Null if it says nothing useful.</summary>
    internal static string? KindOf(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            if (PciClass().Match(id) is { Success: true } pci && PciKind(pci.Groups[1].Value.ToUpperInvariant()) is { } kind)
            {
                return kind;
            }
            if (UsbClass().Match(id) is { Success: true } usb && UsbKind(usb.Groups[1].Value.ToUpperInvariant()) is { } usbKind)
            {
                return usbKind;
            }
        }
        return null;
    }

    private static string? PciKind(string code) => code switch
    {
        "0104" => "RAID controller",
        "0106" => "SATA controller",
        "0108" => "NVMe drive",
        "0200" => "Wired network",
        "0280" => "Wi-Fi or another network",
        "0401" or "0403" => "Sound",
        "0780" => "Connection to a part of the chipset",
        "0805" => "Card reader",
        "0C03" => "USB controller",
        "0C05" => "Part of the chipset",
        "0D11" => "Bluetooth",
        "1180" => "Sensor or power control of the chipset",
        _ when code.StartsWith("03", StringComparison.Ordinal) => "Graphics",
        _ when code.StartsWith("10", StringComparison.Ordinal) => "Encryption",
        _ => null,
    };

    private static string? UsbKind(string code) => code switch
    {
        "01" => "Sound",
        "03" => "Keyboard, mouse or another input device",
        "07" => "Printer",
        "08" => "Drive",
        "0B" => "Smart card reader",
        "0E" => "Camera",
        "E0" => "Bluetooth or another wireless device",
        _ => null,
    };

    /// <summary>The maker of the chip, which is not always the one on the box. Null for one that is not in the lists.</summary>
    internal static string? MakerOf(string hardwareId)
    {
        if (UsbVendor().Match(hardwareId) is { Success: true } usb)
        {
            return UsbMakers.GetValueOrDefault(usb.Groups[1].Value);
        }
        // Also the ids of sound chips, which use the same numbers.
        if (PciVendor().Match(hardwareId) is { Success: true } pci)
        {
            return PciMakers.GetValueOrDefault(pci.Groups[1].Value);
        }
        return AcpiVendor().Match(hardwareId) is { Success: true } acpi ? AcpiMakers.GetValueOrDefault(acpi.Groups[1].Value) : null;
    }

    private static readonly Dictionary<string, string> PciMakers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1002"] = "AMD", ["1022"] = "AMD", ["1013"] = "Cirrus Logic", ["10DE"] = "NVIDIA", ["10EC"] = "Realtek",
        ["1102"] = "Creative", ["1106"] = "VIA", ["11AB"] = "Marvell", ["1B4B"] = "Marvell", ["1217"] = "O2 Micro",
        ["1344"] = "Micron", ["1414"] = "Microsoft", ["144D"] = "Samsung", ["14C3"] = "MediaTek", ["14E4"] = "Broadcom",
        ["14F1"] = "Conexant", ["15AD"] = "VMware", ["15B7"] = "SanDisk", ["168C"] = "Qualcomm Atheros", ["17CB"] = "Qualcomm",
        ["1814"] = "Ralink", ["1969"] = "Qualcomm Atheros", ["197B"] = "JMicron", ["1912"] = "Renesas", ["1987"] = "Phison",
        ["1AF4"] = "Red Hat, for virtual machines", ["1B21"] = "ASMedia", ["1C5C"] = "SK hynix", ["80EE"] = "VirtualBox",
        ["8086"] = "Intel",
    };

    private static readonly Dictionary<string, string> UsbMakers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["03F0"] = "HP", ["0403"] = "FTDI", ["045E"] = "Microsoft", ["046D"] = "Logitech", ["04A9"] = "Canon",
        ["04B8"] = "Epson", ["04E8"] = "Samsung", ["04F2"] = "Chicony", ["04F3"] = "Elan", ["04F9"] = "Brother",
        ["054C"] = "Sony", ["05AC"] = "Apple", ["067B"] = "Prolific", ["06CB"] = "Synaptics", ["0781"] = "SanDisk",
        ["0955"] = "NVIDIA", ["0A5C"] = "Broadcom", ["0B05"] = "ASUS", ["0BDA"] = "Realtek", ["0CF3"] = "Qualcomm Atheros",
        ["0D8C"] = "C-Media", ["0E8D"] = "MediaTek", ["10C4"] = "Silicon Labs", ["13D3"] = "AzureWave", ["148F"] = "Ralink",
        ["1532"] = "Razer", ["17E9"] = "DisplayLink", ["18D1"] = "Google", ["1A86"] = "QinHeng", ["1B1C"] = "Corsair",
        ["27C6"] = "Goodix", ["8087"] = "Intel",
    };

    private static readonly Dictionary<string, string> AcpiMakers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AMD"] = "AMD", ["AMDI"] = "AMD", ["ELAN"] = "Elan", ["INT"] = "Intel", ["INTC"] = "Intel", ["INTL"] = "Intel",
        ["MSFT"] = "Microsoft", ["SYNA"] = "Synaptics",
    };

    // Written as CC_0280 or with two more digits, as CC_028000.
    [GeneratedRegex(@"^PCI\\.*\bCC_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex PciClass();

    [GeneratedRegex(@"^USB\\Class_([0-9A-F]{2})", RegexOptions.IgnoreCase)]
    private static partial Regex UsbClass();

    [GeneratedRegex(@"^(?:PCI|HDAUDIO|INTELAUDIO)\\.*\bVEN_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex PciVendor();

    [GeneratedRegex(@"^(?:USB|HID)\\VID_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex UsbVendor();

    // ACPI\VEN_INTC&DEV_1070 or ACPI\INTC1070.
    [GeneratedRegex(@"^ACPI\\(?:VEN_)?([A-Z]{3,4})(?=&|[0-9A-F]{4}\b)", RegexOptions.IgnoreCase)]
    private static partial Regex AcpiVendor();

    // ─── Changes ────────────────────────────────────────────────────────────

    /// <summary>Turns a device on or restarts it, and looks whether it works then. Returns true if a restart of the PC has to finish it.</summary>
    public static bool Repair(DeviceProblem device) => Repair(device,
        (tool, arguments) => SystemCommand.Run(tool, arguments, TimeSpan.FromMinutes(2)), ReadFacts);

    internal static bool Repair(DeviceProblem device, PcBackup.Runner run, Func<IReadOnlyList<DeviceFacts>> read)
    {
        // The id becomes part of a command line. Windows allows no quotation mark in one.
        if (device.Fix == DeviceFix.None || device.Id.Length == 0 || device.Id.Contains('"'))
        {
            throw new InvalidOperationException("KASPAR cannot do anything for this device.");
        }
        var code = run("pnputil.exe", $"/{(device.Fix == DeviceFix.TurnOn ? "enable" : "restart")}-device \"{device.Id}\"");
        if (code == RestartRequired)
        {
            return true;
        }
        if (code != 0)
        {
            throw new InvalidOperationException(code == 5
                ? "Access denied - run KASPAR as administrator."
                : $"Windows refused (error {code}). This needs Windows 10 version 2004 or newer.");
        }
        // Windows also says that it worked when the device has the same problem again right after.
        if (read().FirstOrDefault(d => d.Id.Equals(device.Id, StringComparison.OrdinalIgnoreCase)) is { } still)
        {
            throw new InvalidOperationException($"{Describe(still).Problem} (code {still.Code}), also after this.");
        }
        return false;
    }

    /// <summary>Without the id that can hold a serial number, so it can be posted in a forum.</summary>
    internal static string ToText(IReadOnlyList<DeviceProblem> devices, DateTime now)
    {
        var text = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"Devices with a problem, {now:yyyy-MM-dd HH:mm}");
        foreach (var device in devices)
        {
            text.AppendLine().AppendLine(device.Name);
            foreach (var line in new[] { device.About, device.State, device.HardwareId ?? "" }.Where(l => l.Length > 0))
            {
                text.Append("  ").AppendLine(line);
            }
        }
        return text.ToString();
    }

    // ─── Windows ────────────────────────────────────────────────────────────

    private static readonly Guid DeviceProperties = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    private static readonly PropertyKey Description = new(DeviceProperties, 2), HardwareIds = new(DeviceProperties, 3),
        CompatibleIds = new(DeviceProperties, 4), Manufacturer = new(DeviceProperties, 13), FriendlyName = new(DeviceProperties, 14),
        BusName = new(new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), 4);

    private static IReadOnlyList<DeviceFacts> ReadFacts()
    {
        const uint hasProblem = 0x400;
        var found = new List<DeviceFacts>();
        foreach (var id in PresentIds())
        {
            // One that was unplugged in this moment is gone.
            if (CM_Locate_DevNode(out var device, id, 0) != 0 || CM_Get_DevNode_Status(out var status, out var code, device, 0) != 0
                || (status & hasProblem) == 0)
            {
                continue;
            }
            found.Add(new DeviceFacts(id, code, Texts(device, FriendlyName).FirstOrDefault(), Texts(device, Description).FirstOrDefault(),
                Texts(device, BusName).FirstOrDefault(), Texts(device, Manufacturer).FirstOrDefault(),
                Texts(device, HardwareIds), Texts(device, CompatibleIds)));
        }
        return found;
    }

    private static IReadOnlyList<string> PresentIds()
    {
        const uint onlyPresent = 0x100;
        const uint tooSmall = 0x1A;
        uint error;
        var attempts = 0;
        do
        {
            error = CM_Get_Device_ID_List_Size(out var length, null, onlyPresent);
            if (error == 0)
            {
                var ids = new char[length];
                error = CM_Get_Device_ID_List(null, ids, length, onlyPresent);
                if (error == 0)
                {
                    return Split(ids);
                }
            }
        }
        while (error == tooSmall && ++attempts < 5); // a device was plugged in between the two questions
        throw new InvalidOperationException($"Windows did not list its devices (error {error}).");
    }

    /// <summary>A text or a list of them; empty if the device does not have it.</summary>
    private static IReadOnlyList<string> Texts(uint device, PropertyKey key)
    {
        const uint text = 0x12, textList = 0x2012;
        uint size = 0;
        _ = CM_Get_DevNode_Property(device, ref key, out _, null, ref size, 0);
        if (size == 0)
        {
            return [];
        }
        var bytes = new byte[size];
        return CM_Get_DevNode_Property(device, ref key, out var type, bytes, ref size, 0) == 0 && type is text or textList
            ? Split(Encoding.Unicode.GetChars(bytes, 0, (int)size)) : [];
    }

    private static string[] Split(char[] list) => new string(list).Split('\0', StringSplitOptions.RemoveEmptyEntries);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid category, uint id)
    {
        public readonly Guid Category = category;
        public readonly uint Id = id;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_ID_List_SizeW")]
    private static extern uint CM_Get_Device_ID_List_Size(out uint length, string? filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_ID_ListW")]
    private static extern uint CM_Get_Device_ID_List(string? filter, [Out] char[] buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Locate_DevNodeW")]
    private static extern uint CM_Locate_DevNode(out uint device, string id, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint device, uint flags);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_PropertyW")]
    private static extern uint CM_Get_DevNode_Property(
        uint device, ref PropertyKey key, out uint type, [Out] byte[]? buffer, ref uint size, uint flags);
}
