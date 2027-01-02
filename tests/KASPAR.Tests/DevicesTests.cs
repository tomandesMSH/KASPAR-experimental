using KASPAR.Services.Tweaks;
using Xunit;

namespace KASPAR.Tests;

public sealed class DevicesTests
{
    private const string Wifi = @"PCI\VEN_8086&DEV_2725&SUBSYS_00248086&REV_1A";

    private static DeviceFacts Device(uint code, string id = @"PCI\VEN_8086&DEV_2725\SERIAL123", string? name = "Network Controller",
        string? maker = null, string[]? hardwareIds = null, string[]? compatibleIds = null) =>
        new(id, code, null, name, null, maker, hardwareIds ?? [Wifi], compatibleIds ?? [@"PCI\VEN_8086&CC_028000", @"PCI\CC_0280"]);

    [Fact]
    public void A_device_without_a_driver_says_what_it_is_and_who_made_it()
    {
        var device = Devices.Describe(Device(Devices.NoDriver));
        Assert.Equal("Network Controller", device.Name);
        Assert.Equal("Wi-Fi or another network, made by Intel", device.About);
        Assert.StartsWith("Has no driver (code 28). Look in the optional updates", device.State);
        Assert.Equal((Wifi, true, DeviceFix.None, SecurityLevel.Problem), (device.HardwareId, device.NeedsDriver, device.Fix, device.Level));
    }

    [Fact]
    public void The_name_is_the_best_one_there_is()
    {
        var facts = Device(28, name: "USB Device") with { FriendlyName = "My headset", BusName = "BCM20702A0" };
        Assert.Equal("My headset", Devices.Describe(facts).Name);
        Assert.Equal("USB Device", Devices.Describe(facts with { FriendlyName = " " }).Name);
        Assert.Equal("BCM20702A0", Devices.Describe(facts with { FriendlyName = null, Description = null }).Name);
        Assert.Equal("Unknown device", Devices.Describe(facts with { FriendlyName = null, Description = null, BusName = null }).Name);
    }

    [Theory]
    [InlineData(@"PCI\VEN_10DE&DEV_2684", "NVIDIA")]
    [InlineData(@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0295&SUBSYS_10280A25", "Realtek")]
    [InlineData(@"USB\VID_8087&PID_0029&REV_0001", "Intel")]
    [InlineData(@"HID\VID_046D&PID_C52B", "Logitech")]
    [InlineData(@"ACPI\VEN_INTC&DEV_1070", "Intel")]
    [InlineData(@"ACPI\INT33A1", "Intel")]
    [InlineData(@"ACPI\AMDI0051", "AMD")]
    [InlineData(@"ACPI\MSFT0101", "Microsoft")]
    [InlineData(@"ACPI\PNP0A0A", null)]
    [InlineData(@"PCI\VEN_FFFE&DEV_0001", null)]
    [InlineData(@"ROOT\COMPOSITEBUS", null)]
    // The number of a USB maker means somebody else for a PCI device.
    [InlineData(@"PCI\VEN_046D&DEV_0001", null)]
    public void The_maker_comes_from_the_hardware_id(string id, string? maker) => Assert.Equal(maker, Devices.MakerOf(id));

    [Theory]
    [InlineData(@"PCI\VEN_1002&DEV_73BF&CC_030000", "Graphics")]
    [InlineData(@"PCI\CC_0C05", "Part of the chipset")]
    [InlineData(@"USB\Class_E0&SubClass_01&Prot_01", "Bluetooth or another wireless device")]
    [InlineData(@"USB\Class_0e&SubClass_03&Prot_00", "Camera")]
    [InlineData(@"USB\Class_FF", null)]
    [InlineData(@"ACPI\PNP0A0A", null)]
    public void The_kind_comes_from_the_class(string id, string? kind) => Assert.Equal(kind, Devices.KindOf([@"PCI\VEN_1002&DEV_73BF", id]));

    [Fact]
    public void The_maker_Windows_names_only_counts_if_the_id_says_nothing_and_it_is_one()
    {
        string[] unknown = [@"ROOT\SOMETHING"];
        Assert.Equal("Made by Contoso", Devices.Describe(Device(10, maker: "Contoso", hardwareIds: unknown, compatibleIds: [])).About);
        Assert.Equal("", Devices.Describe(Device(10, maker: "(Standard system devices)", hardwareIds: unknown, compatibleIds: [])).About);
        Assert.Equal("Intel", Devices.Describe(Device(10, maker: "Contoso")).Maker);
    }

    [Theory]
    [InlineData(1, "None", "Problem")]
    [InlineData(10, "Restart", "Problem")]
    [InlineData(14, "None", "Note")]
    [InlineData(22, "TurnOn", "Note")]
    [InlineData(28, "None", "Problem")]
    [InlineData(43, "Restart", "Problem")]
    [InlineData(999, "None", "Problem")]
    public void Every_code_has_an_advice_and_only_some_a_button(uint code, string fix, string level)
    {
        var device = Devices.Describe(Device(code));
        Assert.Equal((fix, level), (device.Fix.ToString(), device.Level.ToString()));
        Assert.Contains($"(code {code}). ", device.State);
    }

    [Fact]
    public void Missing_drivers_come_first_and_notes_last()
    {
        var devices = Devices.Describe([Device(22, name: "A"), Device(10, name: "B"), Device(28, name: "D"), Device(28, name: "C")]);
        Assert.Equal(["C", "D", "B", "A"], devices.Select(d => d.Name));
    }

    [Theory]
    [InlineData(22, "/enable-device")]
    [InlineData(43, "/restart-device")]
    public void A_repair_runs_pnputil_and_looks_whether_it_worked(uint code, string option)
    {
        var commands = new List<string>();
        var device = Devices.Describe(Device(code));
        Assert.False(Devices.Repair(device, (tool, arguments) => { commands.Add($"{tool} {arguments}"); return 0; },
            () => [Device(28, id: @"PCI\OTHER\1")]));
        Assert.Equal([$"pnputil.exe {option} \"{device.Id}\""], commands);
    }

    [Fact]
    public void A_device_with_the_same_problem_afterwards_was_not_repaired()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            Devices.Repair(Devices.Describe(Device(43)), (_, _) => 0, () => [Device(43, id: @"pci\ven_8086&dev_2725\serial123")]));
        Assert.Contains("code 43", error.Message);
    }

    [Fact]
    public void A_repair_can_need_a_restart_or_be_refused()
    {
        var device = Devices.Describe(Device(22));
        Assert.True(Devices.Repair(device, (_, _) => 3010, () => [Device(22)]));
        Assert.Contains("administrator", Assert.Throws<InvalidOperationException>(() => Devices.Repair(device, (_, _) => 5, () => [])).Message);
        Assert.Contains("error 87", Assert.Throws<InvalidOperationException>(() => Devices.Repair(device, (_, _) => 87, () => [])).Message);
    }

    [Theory]
    [InlineData(28, @"PCI\A\1")]
    [InlineData(22, "PCI\\A\" /delete-driver \"1")]
    [InlineData(22, "")]
    public void Nothing_runs_for_a_device_that_cannot_be_repaired_or_has_an_impossible_id(uint code, string id) =>
        Assert.Throws<InvalidOperationException>(() => Devices.Repair(Devices.Describe(Device(code, id)),
            (_, _) => throw new Xunit.Sdk.XunitException("It ran."), () => []));

    [Fact]
    public void The_list_to_copy_has_the_hardware_id_and_no_serial_number()
    {
        var text = Devices.ToText([Devices.Describe(Device(28))], new DateTime(2027, 1, 2, 3, 4, 0));
        Assert.StartsWith("Devices with a problem, 2027-01-02 03:04", text);
        Assert.Contains("Network Controller", text);
        Assert.Contains(Wifi, text);
        Assert.DoesNotContain("SERIAL123", text);
    }
}
