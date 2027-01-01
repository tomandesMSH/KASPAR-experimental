using KASPAR.Services;
using KASPAR.Services.Tweaks;
using Xunit;

namespace KASPAR.Tests;

public sealed class WindowsTasksTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("kaspar").FullName;
    private readonly FakeTasks _tasks;
    private static readonly WindowsTask Experience = WindowsTasks.Known.Single(t => t.Id == "experience");

    public WindowsTasksTests() => _tasks = new(Path.Combine(_dir, "tasks"));

    private OriginalValueStore Originals => new(Path.Combine(_dir, "original.json"));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void Set(bool on) => WindowsTasks.Set(Experience, on, _tasks.Folder, Originals, _tasks.Run);

    [Fact]
    public void Descriptions_fit_in_the_window() =>
        Assert.All(WindowsTasks.Known, t => Assert.InRange(t.Description.Length, 1, 58));

    /// <summary>They share the window, the list of changes and the output of the command line.</summary>
    [Fact]
    public void No_task_has_the_name_of_a_service() =>
        Assert.Empty(WindowsTasks.Known.Select(t => t.Name).Intersect(WindowsServices.Known.Select(s => s.Name)));

    [Fact]
    public void Lists_only_what_this_Windows_has()
    {
        Assert.Empty(WindowsTasks.List(_tasks.Folder));

        _tasks.Add(FakeTasks.Consolidator, enabled: false);
        _tasks.Add(FakeTasks.UsbCeip, enabled: true);
        _tasks.Add(FakeTasks.QueueReporting, enabled: false);
        _tasks.Add(@"\Microsoft\Windows\Defrag\ScheduledDefrag", enabled: true);

        Assert.Equal([("Customer Experience Program", true), ("Waiting Error Reports", false)],
            WindowsTasks.List(_tasks.Folder).Select(t => (t.Task.Name, t.IsOn)));
    }

    [Fact]
    public void Putting_back_leaves_off_what_was_off_before()
    {
        _tasks.Add(FakeTasks.Consolidator, enabled: true);
        _tasks.Add(FakeTasks.UsbCeip, enabled: false);

        Set(on: false);
        Assert.False(_tasks.IsOn(FakeTasks.Consolidator));
        Assert.Equal([Experience], WindowsTasks.TurnedOff(_tasks.Folder, Originals));

        WindowsTasks.PutBack(Experience, _tasks.Folder, Originals, _tasks.Run);
        Assert.True(_tasks.IsOn(FakeTasks.Consolidator));
        Assert.False(_tasks.IsOn(FakeTasks.UsbCeip));
        Assert.Empty(Originals.Ids(""));
    }

    [Fact]
    public void The_switch_turns_on_all_of_them_and_forgets_the_change()
    {
        _tasks.Add(FakeTasks.Consolidator, enabled: true);
        _tasks.Add(FakeTasks.UsbCeip, enabled: false);

        Set(on: false);
        Set(on: true);

        Assert.True(_tasks.IsOn(FakeTasks.Consolidator));
        Assert.True(_tasks.IsOn(FakeTasks.UsbCeip));
        Assert.Empty(Originals.Ids(""));
    }

    [Fact]
    public void A_refused_change_is_an_error_and_is_not_remembered()
    {
        _tasks.Add(FakeTasks.Consolidator, enabled: true);

        Assert.Throws<InvalidOperationException>(() => WindowsTasks.Set(Experience, false, _tasks.Folder, Originals, (_, _) => 1));

        Assert.Empty(WindowsTasks.TurnedOff(_tasks.Folder, Originals));
        Assert.Empty(Originals.Ids(""));
    }

    [Fact]
    public void A_damaged_file_counts_as_missing()
    {
        _tasks.Add(FakeTasks.Consolidator, enabled: true);
        File.WriteAllText(Path.Combine(_tasks.Folder, "Microsoft", "Windows", "Customer Experience Improvement Program", "Consolidator"), "<Task");

        Assert.Empty(WindowsTasks.List(_tasks.Folder));
    }
}
