using KASPAR.Models;
using KASPAR.Services.Tweaks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KASPAR.Dialogs;

/// <summary>Lists services and telemetry tasks of Windows that not everybody needs, each with a switch. Nothing changes until Save.</summary>
internal static class BackgroundServicesDialog
{
    public static async Task<ScriptResult?> ShowAsync(XamlRoot xamlRoot)
    {
        IReadOnlyList<ServiceState> services;
        IReadOnlyList<WindowsTaskState> tasks;
        try
        {
            services = WindowsServices.List();
            tasks = WindowsTasks.List(WindowsTasks.Folder);
        }
        catch (Exception ex)
        {
            return new ScriptResult(false, ex.Message);
        }

        var content = new StackPanel
        {
            Width = 430,
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = "These run in the background or start when something needs them. Turn off what you do not use. "
                        + "Turning one on again brings back how it started before.",
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "Background Services",
            Content = new ScrollViewer { Content = content, MaxHeight = 360, Padding = new Thickness(0, 0, 14, 0) },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
        };

        var rows = new List<(string Name, bool WasOn, ToggleSwitch Switch, Func<bool, bool> Set)>();
        void Add(string name, string description, IEnumerable<string> inWindows, bool isOn, Func<bool, bool> set)
        {
            var toggle = StartupAppsDialog.CreateSwitch(name, isOn);
            rows.Add((name, isOn, toggle, set));
            toggle.Toggled += (_, _) => dialog.IsPrimaryButtonEnabled = rows.Any(r => r.Switch.IsOn != r.WasOn);
            content.Children.Add(StartupAppsDialog.Row(name, description,
                $"{description}\nIn Windows: {string.Join(", ", inWindows)}", toggle));
        }
        foreach (var (service, isOn) in services)
        {
            Add(service.Name, service.Description, service.Ids.Select(i => i.Id), isOn, on => WindowsServices.Set(service, on));
        }
        if (tasks.Count > 0)
        {
            content.Children.Add(new TextBlock
            {
                Text = "Scheduled tasks that collect data for Microsoft",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 12, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        foreach (var (task, isOn) in tasks)
        {
            Add(task.Name, task.Description, task.Paths.Select(StartupTasks.DisplayName), isOn, on =>
            {
                WindowsTasks.Set(task, on);
                return false; // never needs a restart
            });
        }

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return null;
        }
        return await WindowsFeaturesDialog.SaveAsync(xamlRoot, "Changing Background Services...", rows
            .Where(r => r.Switch.IsOn != r.WasOn)
            .Select(r => new WindowsFeaturesDialog.Change(r.Name, r.Switch.IsOn, (on, _) => r.Set(on)))
            .ToList());
    }
}
