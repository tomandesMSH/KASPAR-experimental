using KASPAR.Models;
using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using static KASPAR.Dialogs.DrivesDialog;

namespace KASPAR.Dialogs;

/// <summary>Says why updates of Windows fail or do not come, and uninstalls one that causes trouble. Changes nothing until then.</summary>
internal static class UpdateProblemsDialog
{
    private const int PauseDays = 7;

    public static async Task<ScriptResult?> ShowAsync(XamlRoot xamlRoot) =>
        await CheckAsync(xamlRoot) is { } update && await ConfirmAsync(xamlRoot, update) is { } pause
            ? await UninstallAsync(xamlRoot, update, pause)
            : null;

    /// <summary>Returns the update to uninstall, or null.</summary>
    private static async Task<InstalledUpdate?> CheckAsync(XamlRoot xamlRoot)
    {
        var intro = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var loading = new ProgressBar { IsIndeterminate = true };
        var list = new StackPanel { Spacing = 12 };
        var settings = new HyperlinkButton { Content = "Open Windows Update", Padding = new Thickness(0) };
        settings.Click += (_, _) => DocsLauncher.OpenExternal("ms-settings:windowsupdate");
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "Update Problems",
            Content = new ScrollViewer
            {
                Content = new StackPanel { Width = 430, Spacing = 12, Children = { intro, loading, settings, list } },
                MaxHeight = 380,
                Padding = new Thickness(0, 0, 14, 0),
            },
            PrimaryButtonText = "Check again",
            SecondaryButtonText = "Copy result",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
        };
        UpdateReport? report = null;
        InstalledUpdate? chosen = null;

        async Task LoadAsync()
        {
            report = null;
            intro.Text = "Reading the update history and the installed updates. This can take a minute...";
            list.Children.Clear();
            loading.Visibility = Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
            try
            {
                report = await Task.Run(UpdateCheck.Read);
                intro.Text = report.Summary;
                ConnectionCheckDialog.AddParts(list, report.Parts);
                AddInstalled(report.Installed ?? []);
            }
            catch (Exception ex)
            {
                intro.Text = ex.Message;
            }
            loading.Visibility = Visibility.Collapsed;
            dialog.SecondaryButtonText = "Copy result";
            dialog.IsPrimaryButtonEnabled = true;
            dialog.IsSecondaryButtonEnabled = report is not null;
        }

        void AddInstalled(IReadOnlyList<InstalledUpdate> installed)
        {
            if (installed.Count == 0)
            {
                return;
            }
            ConnectionCheckDialog.AddParts(list, [new("Uninstall an update", [])]);
            list.Children.Add(Note("Only if something no longer works since the update."));
            foreach (var update in installed)
            {
                var row = Row(update.Name, update.Installed is { } date ? $"Installed on {date:yyyy-MM-dd}" : "");
                var button = new Button { Content = "Uninstall...", Margin = new Thickness(0, 6, 0, 0) };
                AutomationProperties.SetName(button, $"Uninstall {update.Key}");
                button.Click += (_, _) =>
                {
                    chosen = update;
                    dialog.Hide(); // only one dialog can be open
                };
                row.Children.Add(button);
                list.Children.Add(row);
            }
        }

        // A click on a button of the dialog cannot wait for it.
        void CheckAgain() => _ = LoadAsync();

        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true; // stay open
            CheckAgain();
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            try
            {
                var data = new DataPackage();
                data.SetText(UpdateCheck.ToText(report!, DateTime.Now));
                Clipboard.SetContent(data);
                Clipboard.Flush(); // keeps the text after KASPAR is closed
                dialog.SecondaryButtonText = "Copied";
            }
            catch (Exception)
            {
                // Another program can hold the clipboard for a moment.
                dialog.SecondaryButtonText = "Could not copy, try again";
            }
        };

        _ = LoadAsync();
        await dialog.ShowAsync();
        return chosen;
    }

    /// <summary>Returns whether to pause updates afterwards, or null to leave the update alone.</summary>
    private static async Task<bool?> ConfirmAsync(XamlRoot xamlRoot, InstalledUpdate update)
    {
        var pause = new CheckBox { Content = $"Pause updates for {PauseDays} days, or Windows soon installs it again", IsChecked = true };
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "Uninstall this update?",
            Content = new StackPanel
            {
                Width = 430,
                Spacing = 12,
                Children =
                {
                    Row(update.Name),
                    new TextBlock
                    {
                        Text = "Its security fixes are gone until a newer update is installed. This can take many minutes and needs a restart. "
                            + "Save your work first.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    pause,
                },
            },
            PrimaryButtonText = "Uninstall now",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? pause.IsChecked == true : null;
    }

    private static async Task<ScriptResult> UninstallAsync(XamlRoot xamlRoot, InstalledUpdate update, bool pause)
    {
        var progress = new RunProgressDialog(xamlRoot, "Uninstalling an Update...");
        var shown = progress.ShowAsync();
        progress.AddLog($"Uninstalling: {update.Name}...", RunProgressDialog.LineStyle.Running);
        // Created here, so it reports on the thread of the window.
        IProgress<int> percent = new Progress<int>(progress.SetProgress);

        var done = new List<string>();
        string? error = null;
        try
        {
            var needsRestart = await Task.Run(() => UpdateCheck.Uninstall(update, percent.Report));
            done.Add($"uninstalled {update.Name}");
            if (pause)
            {
                var now = DateTimeOffset.Now;
                var until = WindowsUpdates.PauseAtLeast(new SystemRegistry(), OriginalValueStore.Default, now, now.AddDays(PauseDays));
                done.Add($"updates are paused until {WindowsUpdates.DayOf(until)}");
            }
            if (needsRestart)
            {
                done.Add("restart the PC to finish");
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        done.ForEach(line => progress.AddLog($"  {line}", RunProgressDialog.LineStyle.Ok));
        if (error is not null)
        {
            progress.AddLog($"  failed: {error}", RunProgressDialog.LineStyle.Error);
        }
        progress.SetProgress(100);
        progress.Finish();
        // The next dialog can only open once this one is closed.
        await shown;
        return new ScriptResult(error is null, string.Join("; ", error is null ? done : done.Append(error)));
    }
}
