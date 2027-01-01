namespace KASPAR.Services.Tweaks;

/// <summary>A scheduled task of Windows, or several that only make sense together.</summary>
/// <param name="Id">Part of the ids in profiles, so it must never change.</param>
/// <param name="Paths">Where they are in the Task Scheduler. Each version of Windows has only some of them.</param>
internal sealed record WindowsTask(string Id, string Name, string Description, params string[] Paths);

internal sealed record WindowsTaskState(WindowsTask Task, bool IsOn);

/// <summary>
/// Turns off the scheduled tasks that collect data for Microsoft. They run on their own, so turning off the telemetry
/// service does not stop them. Only well-known ones, because Windows needs most of its other tasks.
/// </summary>
internal static class WindowsTasks
{
    private const string SavedPrefix = @"WindowsTask\";

    public static IReadOnlyList<WindowsTask> Known { get; } =
    [
        new("compatibility", "Compatibility Telemetry", "Lists your programs for Microsoft. Can keep a drive busy",
            @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
            @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser Exp",
            @"\Microsoft\Windows\Application Experience\ProgramDataUpdater"),
        new("experience", "Customer Experience Program", "Collects how you use Windows and USB devices",
            @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
            @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip"),
        new("drivedata", "Drive Data", "Sends data about your drives to Microsoft",
            @"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector"),
        new("feedback", "Feedback Questions", "Gets the questions Windows asks about your opinion",
            @"\Microsoft\Windows\Feedback\Siuf\DmClient",
            @"\Microsoft\Windows\Feedback\Siuf\DmClientOnScenarioDownload"),
        new("errorreports", "Waiting Error Reports", "Sends reports about crashes that could not be sent before",
            @"\Microsoft\Windows\Windows Error Reporting\QueueReporting"),
    ];

    /// <summary>Where Windows keeps its tasks; see <see cref="StartupTasks"/>.</summary>
    public static string Folder => SystemCommand.PathOf("Tasks");

    /// <summary>The known tasks that this Windows has.</summary>
    public static IReadOnlyList<WindowsTaskState> List(string folder) =>
        Known.Select(t => (Task: t, On: t.Paths.Select(p => StartupTasks.IsEnabled(folder, p)).OfType<bool>().ToList()))
            .Where(t => t.On.Count > 0)
            .Select(t => new WindowsTaskState(t.Task, t.On.Contains(true)))
            .ToList();

    public static void Set(WindowsTask task, bool on) => Set(task, on, Folder, OriginalValueStore.Default, StartupTasks.Run);

    internal static void Set(WindowsTask task, bool on, string folder, OriginalValueStore originals, PcBackup.Runner run)
    {
        // Those that are missing or already as wanted stay alone, also so that one that was off before is not remembered.
        foreach (var path in task.Paths.Where(p => StartupTasks.IsEnabled(folder, p) == !on))
        {
            if (on)
            {
                TurnOn(path, originals, run);
            }
            else
            {
                SwitchMemory.Change(originals, SavedPrefix + path, task.Name, 1, 0, () => StartupTasks.SetEnabled(path, false, run));
            }
        }
    }

    /// <summary>The tasks that KASPAR turned off and that still are.</summary>
    public static IReadOnlyList<WindowsTask> TurnedOff(string folder, OriginalValueStore originals) =>
        Known.Where(t => t.Paths.Any(p => IsTurnedOff(p, folder, originals))).ToList();

    private static bool IsTurnedOff(string path, string folder, OriginalValueStore originals) =>
        originals.Find(SavedPrefix + path) is not null && StartupTasks.IsEnabled(folder, path) == false;

    /// <summary>Whether KASPAR turned the task off and something else turned it on again, usually an update of Windows.</summary>
    public static bool IsOnAgain(WindowsTask task, string folder, OriginalValueStore originals) =>
        task.Paths.Any(p => IsOnAgain(p, folder, originals));

    private static bool IsOnAgain(string path, string folder, OriginalValueStore originals) =>
        originals.Find(SavedPrefix + path) is not null && StartupTasks.IsEnabled(folder, path) == true;

    /// <summary>Leaves on what was turned on elsewhere, and no longer counts it as a change of KASPAR.</summary>
    public static void AcceptOnAgain(WindowsTask task, string folder, OriginalValueStore originals) =>
        originals.Remove(task.Paths.Where(p => IsOnAgain(p, folder, originals)).Select(p => SavedPrefix + p).ToList());

    /// <summary>Unlike <see cref="Set(WindowsTask, bool)"/> this leaves alone what was off before KASPAR.</summary>
    internal static void PutBack(WindowsTask task, string folder, OriginalValueStore originals, PcBackup.Runner run)
    {
        foreach (var path in task.Paths.Where(p => IsTurnedOff(p, folder, originals)))
        {
            TurnOn(path, originals, run);
        }
        // The user wants all of them back, so one that is on already must not be reported as undone later.
        AcceptOnAgain(task, folder, originals);
    }

    private static void TurnOn(string path, OriginalValueStore originals, PcBackup.Runner run)
    {
        StartupTasks.SetEnabled(path, true, run);
        originals.Remove([SavedPrefix + path]);
    }
}
