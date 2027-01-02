using KASPAR.Models;
using KASPAR.Services.Tweaks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using static KASPAR.Dialogs.DrivesDialog;

namespace KASPAR.Dialogs;

/// <summary>Lists the programs that are blocked and the ones that are connected right now, and blocks or allows them one by one.</summary>
internal static class BlockedProgramsDialog
{
    private sealed record Found(IReadOnlyList<BlockedProgram> Blocked, IReadOnlyList<ConnectedProgram> Connected,
        IReadOnlyDictionary<string, string?> Titles, string? Warning, string? Error);

    public static async Task<ScriptResult?> ShowAsync(XamlRoot xamlRoot)
    {
        var choose = new Button { Content = "Choose a program" };
        var loading = new ProgressBar { IsIndeterminate = true };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var list = new StackPanel { Spacing = 12 };
        var scroller = new ScrollViewer
        {
            Content = new StackPanel
            {
                Width = 430,
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "A blocked program still runs, but it reaches neither the internet nor other devices in your network. "
                            + "It also gets no more updates.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    choose, loading, status, list,
                },
            },
            MaxHeight = 380,
            Padding = new Thickness(0, 0, 14, 0),
        };
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "Block Internet Access",
            Content = scroller,
            PrimaryButtonText = "Look again",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
        };

        var busy = false;
        var isOpen = true;
        List<string> done = [], failed = [];

        void SetBusy(bool value, string text)
        {
            busy = value;
            status.Text = text;
            loading.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            choose.IsEnabled = dialog.IsPrimaryButtonEnabled = !value;
            foreach (var button in list.Children.OfType<StackPanel>().SelectMany(r => r.Children).OfType<Button>())
            {
                button.IsEnabled = !value;
            }
        }

        // "before" says what the last click did.
        async Task ReadAsync(string before = "")
        {
            SetBusy(true, before + "Looking which programs are connected...");
            Found found;
            try
            {
                found = await Task.Run(Read);
            }
            catch (Exception ex)
            {
                SetBusy(false, before + ex.Message);
                return;
            }

            list.Children.Clear();
            if (found.Warning is { } warning)
            {
                list.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Message = warning });
            }
            if (found.Blocked.Count > 0)
            {
                list.Children.Add(Heading("Blocked"));
            }
            foreach (var program in found.Blocked)
            {
                // A new version in another folder is a new program for Windows Firewall.
                var note = !program.IsActive ? "Somebody turned this rule off in Windows, so the program can go online."
                    : found.Titles.ContainsKey(program.Path) ? ""
                    : "There is no program here any more. If an update moved it, block the new one too.";
                list.Children.Add(ProgramRow(program.Path, found.Titles.GetValueOrDefault(program.Path), note, "Allow", AllowAsync));
            }
            var others = found.Connected.Where(c => !found.Blocked.Any(b => b.IsActive && IsSame(b.Path, c.Path))).ToList();
            if (others.Count > 0)
            {
                list.Children.Add(Heading("Connected right now"));
            }
            foreach (var program in others)
            {
                var note = $"{program.Connections} connection(s). {program.Refusal}".TrimEnd();
                list.Children.Add(ProgramRow(program.Path, found.Titles.GetValueOrDefault(program.Path), note,
                    program.Refusal is null ? "Block" : null, BlockAsync));
            }
            SetBusy(false, before + (found.Error ?? (found.Blocked.Count == 0 ? "No program is blocked." : $"{found.Blocked.Count} program(s) blocked.")));
        }

        StackPanel ProgramRow(string path, string? title, string note, string? action, Func<string, Task> run)
        {
            var name = BlockedPrograms.NameOf(path);
            var row = Row(title is null ? name : $"{title} ({name})", path, note);
            if (action is not null)
            {
                var button = new Button { Content = action, Margin = new Thickness(0, 6, 0, 0) };
                AutomationProperties.SetName(button, $"{action}: {name}");
                button.Click += (_, _) => _ = run(path);
                row.Children.Add(button);
            }
            return row;
        }

        Task BlockAsync(string path) => ChangeAsync(path, () =>
        {
            var (real, changed) = BlockedPrograms.Block(path);
            return changed ? $"blocked {BlockedPrograms.NameOf(real)}" : null;
        }, "is blocked. If it still shows something new, close it and open it again. ");

        Task AllowAsync(string path) => ChangeAsync(path, () =>
        {
            BlockedPrograms.Allow(path);
            return $"allowed {BlockedPrograms.NameOf(path)}";
        }, "can go online again. ");

        // The change returns what it did, for the history, or null if there was nothing to do.
        async Task ChangeAsync(string path, Func<string?> change, string afterwards)
        {
            if (busy)
            {
                return;
            }
            var name = BlockedPrograms.NameOf(path);
            scroller.ChangeView(null, 0, null); // the result is at the top
            SetBusy(true, $"Telling Windows Firewall about {name}...");
            string before;
            try
            {
                if (await Task.Run(change) is { } text)
                {
                    done.Add(text);
                }
                before = $"{name} {afterwards}";
            }
            catch (Exception ex)
            {
                failed.Add($"{name} ({ex.Message})");
                before = $"{name}: {ex.Message} ";
            }
            if (isOpen)
            {
                await ReadAsync(before);
            }
        }

        async Task ChooseAsync()
        {
            string? path;
            try
            {
                var picker = new FileOpenPicker(xamlRoot.ContentIslandEnvironment.AppWindowId);
                picker.FileTypeFilter.Add(".exe");
                path = (await picker.PickSingleFileAsync())?.Path;
            }
            catch (Exception ex)
            {
                status.Text = $"Nothing could be chosen: {ex.Message}";
                return;
            }
            if (path is not null && isOpen)
            {
                await BlockAsync(path);
            }
        }

        choose.Click += (_, _) => _ = ChooseAsync();
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            args.Cancel = true; // stay open
            _ = ReadAsync();
        };
        dialog.Opened += (_, _) => _ = ReadAsync();

        await dialog.ShowAsync();
        isOpen = false;
        return done.Count + failed.Count == 0 ? null
            : new ScriptResult(failed.Count == 0, string.Join("; ", failed.Concat(done)));
    }

    private static bool IsSame(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Only programs that exist have an entry in the titles, which is null if the program does not say what it is.</summary>
    private static Found Read()
    {
        var registry = new SystemRegistry();
        var blocked = BlockedPrograms.List(registry);
        IReadOnlyList<ConnectedProgram> connected = [];
        string? error = null;
        try
        {
            connected = BlockedPrograms.Connected();
        }
        catch (InvalidOperationException ex)
        {
            error = ex.Message; // what is blocked can still be allowed
        }
        var titles = blocked.Select(b => b.Path).Concat(connected.Select(c => c.Path))
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists)
            .ToDictionary(p => p, SlowPcFacts.TitleOf, StringComparer.OrdinalIgnoreCase);
        return new(blocked, connected, titles, BlockedPrograms.Warning(registry), error);
    }
}
