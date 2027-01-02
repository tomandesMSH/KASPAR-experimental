using KASPAR.Models;
using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace KASPAR.Dialogs;

/// <summary>Says what makes the PC slow right now. Changes nothing.</summary>
internal static class SlowPcDialog
{
    public static async Task<ScriptResult?> ShowAsync(XamlRoot xamlRoot)
    {
        var intro = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var loading = new ProgressBar { IsIndeterminate = true };
        var list = new StackPanel { Spacing = 12 };
        var taskManager = new HyperlinkButton { Content = "Open Task Manager", Padding = new Thickness(0) };
        taskManager.Click += (_, _) => DocsLauncher.OpenExternal(Path.Combine(Environment.SystemDirectory, "Taskmgr.exe"));
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "Slow PC Check",
            Content = new ScrollViewer
            {
                Content = new StackPanel { Width = 430, Spacing = 12, Children = { intro, loading, list, taskManager } },
                MaxHeight = 380,
                Padding = new Thickness(0, 0, 14, 0),
            },
            PrimaryButtonText = "Check again",
            SecondaryButtonText = "Copy result",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
        };
        SlowPcReport? report = null;

        async Task LoadAsync()
        {
            report = null;
            intro.Text = "Measuring what the programs, the memory and the drive do. This takes about ten seconds...";
            list.Children.Clear();
            loading.Visibility = Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
            try
            {
                report = await Task.Run(SlowPcCheck.Read);
                intro.Text = report.Summary;
                ConnectionCheckDialog.AddParts(list, report.Parts);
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
                data.SetText(SlowPcCheck.ToText(report!, DateTime.Now));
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
        return null;
    }
}
