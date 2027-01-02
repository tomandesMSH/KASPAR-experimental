using System.Xml.Linq;
using KASPAR.Services.Tweaks;
using Xunit;

namespace KASPAR.Tests;

public class AppPackagesTests
{
    private static AppPackage App(string id, string? name = null, bool isSystem = false, bool inStartMenu = true) =>
        new($"{id}_1.0.0.0_x64__abc", id, $"{id}_abc", name ?? id, "Publisher", isSystem, inStartMenu);

    [Fact]
    public void Often_removed_apps_come_first_and_each_part_is_sorted_by_name()
    {
        var apps = AppPackages.Removable(
        [
            App("SomeStudio.Player", "Player"),
            App("Microsoft.BingWeather", "Weather"),
            App("SomeStudio.Editor", "editor"),
            App("king.com.CandyCrushSaga", "Candy Crush Saga"),
        ]);

        Assert.Equal(["Candy Crush Saga", "Weather", "editor", "Player"], apps.Select(a => a.Name));
    }

    [Theory]
    [InlineData("Microsoft.WindowsStore")]
    [InlineData("Microsoft.DesktopAppInstaller")]
    [InlineData("Microsoft.SecHealthUI")]
    [InlineData("Microsoft.MicrosoftEdge.Stable")]
    [InlineData("Microsoft.WindowsAppRuntime.1.6")]
    [InlineData("MicrosoftWindows.Client.WebExperience")]
    [InlineData("microsoft.xboxidentityprovider")]
    public void Apps_others_need_are_never_offered(string id) => Assert.Empty(AppPackages.Removable([App(id)]));

    [Fact]
    public void Parts_of_Windows_and_helpers_without_a_window_are_never_offered() =>
        Assert.Empty(AppPackages.Removable(
        [
            App("Microsoft.Windows.ShellExperienceHost", isSystem: true),
            App("Microsoft.HEIFImageExtension", inStartMenu: false),
        ]));

    /// <summary>The command line waits like this on the thread of the window. It did not end, although the app was gone.</summary>
    [SystemFact]
    public void Waiting_for_a_removal_does_not_block_its_end()
    {
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new StuckContext());
        try
        {
            var removal = AppPackages.RemoveAsync(App("KASPAR.NoSuchApp") with { FullName = "KASPAR.NoSuchApp_1.0.0.0_x64__8wekyb3d8bbwe" });
            Assert.Throws<AggregateException>(() => removal.Wait(TimeSpan.FromMinutes(1)));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    /// <summary>A window whose thread is busy waiting never gets to what is posted to it.</summary>
    private sealed class StuckContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }

    [Theory]
    [InlineData("Weather", "Weather")]
    [InlineData("", "Some.Id")]
    [InlineData(null, "Some.Id")]
    [InlineData("ms-resource:AppName", "Some.Id")]
    public void An_app_without_a_readable_name_is_shown_with_its_id(string? displayName, string expected) =>
        Assert.Equal(expected, AppPackages.ReadableName(displayName, "Some.Id"));

    [Theory]
    [InlineData("""<Application><VisualElements DisplayName="a" /></Application>""", true)]
    [InlineData("""<Application><VisualElements AppListEntry="default" /></Application>""", true)]
    [InlineData("""<Application><VisualElements AppListEntry="none" /></Application>""", false)]
    [InlineData("""<Application><VisualElements AppListEntry="none" /></Application><Application><VisualElements /></Application>""", true)]
    [InlineData("", false)]
    public void The_manifest_tells_whether_an_app_is_in_the_Start_menu(string applications, bool expected)
    {
        // Real manifests put VisualElements in another namespace than the rest.
        var manifest = XDocument.Parse($"""<Package xmlns="urn:a"><Applications>{applications.Replace("<VisualElements", "<VisualElements xmlns='urn:b'")}</Applications></Package>""");
        Assert.Equal(expected, AppPackages.IsInStartMenu(manifest));
    }

    [Fact]
    public void Removing_for_one_user_names_the_package_and_the_user() =>
        Assert.EndsWith("Remove-AppxPackage -Package 'Some.App_1.0.0.0_x64__abc' -User 'S-1-5-21-1'\"",
            AppPackages.RemoveArguments("Some.App_1.0.0.0_x64__abc", "S-1-5-21-1"));

    [Fact]
    public async Task Does_not_wait_forever_for_Windows()
    {
        var never = new TaskCompletionSource<int>().Task;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AppPackages.InTime(never, TimeSpan.FromMilliseconds(20)));
        Assert.Contains("Restart the PC", error.Message);

        Assert.Equal(7, await AppPackages.InTime(Task.FromResult(7), TimeSpan.FromMinutes(1)));
        // An error of Windows itself stays as it is.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => AppPackages.InTime(Task.FromException<int>(new UnauthorizedAccessException()), TimeSpan.FromMinutes(1)));
    }
}
