using System.Globalization;
using KASPAR.Models;
using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using static KASPAR.Dialogs.DrivesDialog;

namespace KASPAR.Dialogs;

/// <summary>Says which programs keep a file, a folder or a drive from being deleted, moved or ejected, and closes them one by one.</summary>
internal static class FilesInUseDialog
{
    public static async Task<ScriptResult?> ShowAsync(XamlRoot xamlRoot)
    {
        var intro = new TextBlock
        {
            Text = "If Windows cannot delete, move or eject something because it is open in another program, choose it here.",
            TextWrapping = TextWrapping.Wrap,
        };
        var pathBox = new TextBox { PlaceholderText = @"For example C:\Games\Save or E:\" };
        AutomationProperties.SetName(pathBox, "File, folder or drive");
        var chooseFile = new Button { Content = "Choose a file" };
        var chooseFolder = new Button { Content = "Choose a folder or drive" };
        var loading = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var list = new StackPanel { Spacing = 12 };
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "File in Use",
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Width = 430,
                    Spacing = 12,
                    Children =
                    {
                        intro, pathBox,
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { chooseFile, chooseFolder } },
                        loading, status, list,
                    },
                },
                MaxHeight = 380,
                Padding = new Thickness(0, 0, 14, 0),
            },
            PrimaryButtonText = "Check",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };

        using var stop = new CancellationTokenSource();
        var busy = false;
        // Those that did not close when they were asked to.
        var stayed = new HashSet<(int, long)>();
        List<string> closed = [], failed = [];

        void SetBusy(bool value, string text)
        {
            busy = value;
            status.Text = text;
            loading.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            pathBox.IsEnabled = chooseFile.IsEnabled = chooseFolder.IsEnabled = !value;
            dialog.IsPrimaryButtonEnabled = !value && pathBox.Text.Trim().Length > 0;
            if (value)
            {
                list.Children.Clear();
            }
        }

        // "before" says what the last click did.
        async Task CheckAsync(string before = "")
        {
            SetBusy(true, before + "Asking Windows who uses it...");
            var queue = dialog.DispatcherQueue;
            string result;
            try
            {
                var path = FilesInUse.FullPath(pathBox.Text);
                var report = await Task.Run(() => FilesInUse.Read(path, looked => queue.TryEnqueue(() =>
                {
                    // One that was still waiting must not write over the result.
                    if (busy)
                    {
                        status.Text = $"{before}{looked.ToString("N0", CultureInfo.InvariantCulture)} files and folders so far...";
                    }
                }), stop.Token));
                result = report.Summary;
                foreach (var user in report.Users)
                {
                    list.Children.Add(UserRow(user, report.Closable.Contains(user)));
                }
            }
            catch (OperationCanceledException)
            {
                return; // the dialog is closed
            }
            catch (Exception ex)
            {
                result = ex.Message;
            }
            SetBusy(false, before + result);
        }

        // A click on a button of the dialog cannot wait for it.
        void Check() => _ = CheckAsync();

        StackPanel UserRow(FileUser user, bool canClose)
        {
            var row = Row(user.FullName, user.Uses, user.Advice ?? "");
            if (!canClose)
            {
                return row;
            }
            var end = stayed.Contains((user.Id, user.Created));
            if (end)
            {
                row.Children.Add(Note("It did not close. Maybe it asks whether to save. If you end it, what is not saved is lost."));
            }
            var button = new Button
            {
                Content = user.Kind == FileUserKind.Explorer ? "Restart Explorer" : end ? "End now" : "Close it",
                Margin = new Thickness(0, 6, 0, 0),
            };
            AutomationProperties.SetName(button, $"{button.Content}: {user.Name}");
            button.Click += (_, _) => _ = CloseAsync(user, end);
            row.Children.Add(button);
            return row;
        }

        async Task CloseAsync(FileUser user, bool end)
        {
            if (busy)
            {
                return;
            }
            SetBusy(true, $"Closing {user.Name}. This can take some seconds...");
            string before;
            try
            {
                if (await Task.Run(() => FilesInUse.Close(user, end)))
                {
                    closed.Add(user.Name);
                    before = user.Kind == FileUserKind.Explorer ? "Explorer was restarted. " : $"{user.Name} is closed. ";
                }
                else
                {
                    stayed.Add((user.Id, user.Created));
                    before = $"{user.Name} is still open. ";
                }
            }
            catch (Exception ex)
            {
                failed.Add($"{user.Name} ({ex.Message})");
                before = $"{user.Name}: {ex.Message} ";
            }
            if (!stop.IsCancellationRequested)
            {
                await CheckAsync(before);
            }
        }

        async Task ChooseAsync(Func<Task<string?>> pick)
        {
            // The window of Windows can change the current folder, and then KASPAR itself would keep that folder in use.
            var current = Environment.CurrentDirectory;
            string? path;
            try
            {
                path = await pick();
            }
            catch (Exception ex)
            {
                status.Text = $"Nothing could be chosen: {ex.Message}";
                return;
            }
            finally
            {
                Environment.CurrentDirectory = current;
            }
            if (path is not null && !busy && !stop.IsCancellationRequested)
            {
                pathBox.Text = path;
                await CheckAsync();
            }
        }

        var window = xamlRoot.ContentIslandEnvironment.AppWindowId;
        chooseFile.Click += (_, _) => _ = ChooseAsync(async () =>
        {
            var picker = new FileOpenPicker(window);
            picker.FileTypeFilter.Add("*");
            return (await picker.PickSingleFileAsync())?.Path;
        });
        chooseFolder.Click += (_, _) => _ = ChooseAsync(async () => (await new FolderPicker(window).PickSingleFolderAsync())?.Path);
        pathBox.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !busy && pathBox.Text.Trim().Length > 0;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true; // stay open
            Check();
        };

        await dialog.ShowAsync();
        stop.Cancel();
        return closed.Count + failed.Count == 0 ? null
            : new ScriptResult(failed.Count == 0, string.Join("; ", failed.Concat(closed.Distinct().Select(c => $"closed {c}"))));
    }
}
