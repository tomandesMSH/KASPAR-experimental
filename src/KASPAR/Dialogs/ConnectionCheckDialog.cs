using KASPAR.Models;
using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using static KASPAR.Dialogs.DrivesDialog;

namespace KASPAR.Dialogs;

/// <summary>Says why the internet does not work. Changes nothing until the button for a new address is clicked.</summary>
internal static class ConnectionCheckDialog
{
    private const string Checking = "Asking the router, public servers and websites. This can take half a minute...";

    public static async Task<ScriptResult?> ShowAsync(XamlRoot xamlRoot)
    {
        var intro = new TextBlock { Text = Checking, TextWrapping = TextWrapping.Wrap };
        var loading = new ProgressBar { IsIndeterminate = true };
        var help = new Button { Visibility = Visibility.Collapsed };
        var list = new StackPanel { Spacing = 12 };
        var settings = new HyperlinkButton { Content = "Open network settings", Padding = new Thickness(0) };
        settings.Click += (_, _) => DocsLauncher.OpenExternal("ms-settings:network-status");
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "Connection Check",
            Content = new ScrollViewer
            {
                Content = new StackPanel { Width = 430, Spacing = 12, Children = { intro, loading, help, list, settings } },
                MaxHeight = 380,
                Padding = new Thickness(0, 0, 14, 0),
            },
            PrimaryButtonText = "Check again",
            SecondaryButtonText = "Copy result",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
            IsSecondaryButtonEnabled = false,
        };

        ConnectionReport? report = null;
        ScriptResult? result = null;
        var running = Task.CompletedTask;

        void Clear(string text)
        {
            intro.Text = text;
            list.Children.Clear();
            help.Visibility = Visibility.Collapsed;
            loading.Visibility = Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
        }

        // "before" says what the last click did.
        async Task LoadAsync(string before = "")
        {
            Clear(before + Checking);
            report = null;
            try
            {
                report = await Task.Run(ConnectionCheck.Read);
                intro.Text = before + report.Summary;
                AddParts(list, report.Parts);
                help.Content = report.Help == ConnectionHelp.SignIn ? "Open the sign-in page" : "Get a new address";
                help.Visibility = report.Help == ConnectionHelp.None ? Visibility.Collapsed : Visibility.Visible;
            }
            catch (Exception ex)
            {
                intro.Text = before + ex.Message;
            }
            loading.Visibility = Visibility.Collapsed;
            dialog.SecondaryButtonText = "Copy result";
            dialog.IsPrimaryButtonEnabled = true;
            dialog.IsSecondaryButtonEnabled = report is not null;
        }

        // A click on a button of the dialog cannot wait for it.
        void CheckAgain(string before = "") => _ = LoadAsync(before);

        async Task RenewAsync()
        {
            Clear("Asking the router for a new address. This can take a minute...");
            try
            {
                var hasAddress = await Task.Run(ConnectionCheck.RenewAddress);
                result = new ScriptResult(hasAddress, hasAddress ? "got a new address from the router" : "the router gave no address");
            }
            catch (Exception ex)
            {
                result = new ScriptResult(false, ex.Message);
            }
            // Not awaited, so closing the dialog does not have to wait for it.
            CheckAgain(result.Success ? "" : "That did not help. ");
        }

        help.Click += (_, _) =>
        {
            if (report?.Help == ConnectionHelp.SignIn)
            {
                DocsLauncher.OpenExternal(ConnectionCheck.SignInPage);
            }
            else
            {
                running = RenewAsync();
            }
        };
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
                data.SetText(ConnectionCheck.ToText(report!, DateTime.Now));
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
        // The history has to know how a new address ended, also if the dialog was closed before.
        await running;
        return result;
    }

    internal static void AddParts(StackPanel list, IReadOnlyList<SecurityPart> parts)
    {
        foreach (var part in parts)
        {
            list.Children.Add(new TextBlock
            {
                Text = part.Title,
                FontSize = 16,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            });
            foreach (var finding in part.Findings)
            {
                list.Children.Add(Row(finding.Level == SecurityLevel.Problem ? $"\u26A0 {finding.Name}" : finding.Name, finding.Detail));
            }
        }
    }
}
