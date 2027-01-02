using KASPAR.Models;
using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using static KASPAR.Dialogs.DrivesDialog;

namespace KASPAR.Dialogs;

/// <summary>Lists the devices that do not work and what helps. Changes nothing until the button of a device is clicked.</summary>
internal static class DevicesDialog
{
    public static async Task<ScriptResult?> ShowAsync(XamlRoot xamlRoot)
    {
        var intro = new TextBlock { Text = "Looking at the devices of this PC...", TextWrapping = TextWrapping.Wrap };
        var loading = new ProgressBar { IsIndeterminate = true };
        var list = new StackPanel { Spacing = 12 };
        var updates = new HyperlinkButton { Content = "Open optional updates", Padding = new Thickness(0) };
        updates.Click += (_, _) => DocsLauncher.OpenExternal("ms-settings:windowsupdate-optionalupdates");
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "Device Problems",
            Content = new ScrollViewer
            {
                Content = new StackPanel { Width = 430, Spacing = 12, Children = { intro, loading, list, updates } },
                MaxHeight = 380,
                Padding = new Thickness(0, 0, 14, 0),
            },
            PrimaryButtonText = "Copy list",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
        };

        IReadOnlyList<DeviceProblem> devices = [];
        List<string> done = [], failed = [];
        var needsRestart = false;
        var running = Task.CompletedTask;

        // "before" says what the last click did.
        async Task LoadAsync(string? before)
        {
            list.Children.Clear();
            try
            {
                devices = await Task.Run(Devices.Read);
                var problems = devices.Count(d => d.Level == SecurityLevel.Problem);
                intro.Text = (before is null ? "" : before + " ") + (devices.Count, problems) switch
                {
                    (0, _) => "Windows reports no problem with any device.",
                    (_, 0) => "No device is broken, but these do not run.",
                    (_, 1) => "One device needs your attention, marked with \u26A0.",
                    _ => $"{problems} devices need your attention, marked with \u26A0.",
                };
                foreach (var device in devices)
                {
                    list.Children.Add(DeviceRow(device));
                }
                dialog.PrimaryButtonText = "Copy list";
                dialog.IsPrimaryButtonEnabled = devices.Count > 0;
            }
            catch (Exception ex)
            {
                intro.Text = before is null ? ex.Message : $"{before} {ex.Message}";
            }
            loading.Visibility = Visibility.Collapsed;
        }

        StackPanel DeviceRow(DeviceProblem device)
        {
            var row = Row(device.Level == SecurityLevel.Problem ? $"\u26A0 {device.Name}" : device.Name, device.About, device.State);
            if (device.NeedsDriver && device.HardwareId is { } id)
            {
                var text = Note(id);
                text.IsTextSelectionEnabled = true; // for a search engine
                row.Children.Add(text);
            }
            if (device.Fix != DeviceFix.None)
            {
                var label = device.Fix == DeviceFix.TurnOn ? "Turn on" : "Restart device";
                var button = new Button { Content = label, Margin = new Thickness(0, 6, 0, 0) };
                AutomationProperties.SetName(button, $"{label}: {device.Name}");
                button.Click += (_, _) => running = RepairAsync(device);
                row.Children.Add(button);
            }
            return row;
        }

        async Task RepairAsync(DeviceProblem device)
        {
            // The list is read again afterwards, so no button of it can be clicked twice.
            list.Children.Clear();
            dialog.IsPrimaryButtonEnabled = false;
            loading.Visibility = Visibility.Visible;
            var turnOn = device.Fix == DeviceFix.TurnOn;
            intro.Text = $"{(turnOn ? "Turning on" : "Restarting")} {device.Name}...";
            string result;
            try
            {
                var restart = await Task.Run(() => Devices.Repair(device));
                needsRestart |= restart;
                done.Add($"{(turnOn ? "turned on" : "restarted")} {device.Name}");
                result = $"{device.Name}: {(restart ? "restart the PC to finish." : "works now.")}";
            }
            catch (Exception ex)
            {
                failed.Add($"{device.Name} ({ex.Message})");
                result = $"{device.Name}: {ex.Message}";
            }
            await LoadAsync(result);
        }

        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true; // stay open
            try
            {
                var data = new DataPackage();
                data.SetText(Devices.ToText(devices, DateTime.Now));
                Clipboard.SetContent(data);
                Clipboard.Flush(); // keeps the text after KASPAR is closed
                dialog.PrimaryButtonText = "Copied";
            }
            catch (Exception)
            {
                // Another program can hold the clipboard for a moment.
                dialog.PrimaryButtonText = "Could not copy, try again";
            }
        };

        _ = LoadAsync(null);
        await dialog.ShowAsync();
        // The dialog can be closed while a device still restarts, and the history has to know how that ended.
        await running;
        if (done.Count + failed.Count == 0)
        {
            return null;
        }
        var parts = done.Concat(failed.Count > 0 ? [$"could not repair {string.Join(", ", failed)}"] : Array.Empty<string>());
        return new ScriptResult(failed.Count == 0, string.Join("; ", parts) + (needsRestart ? ". Restart the PC to finish" : ""));
    }
}
