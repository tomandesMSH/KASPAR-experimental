using System.Xml.Linq;

namespace KASPAR.Tests;

/// <summary>Stands in for the Task Scheduler: a folder with the files of the tasks, and schtasks.exe.</summary>
internal sealed class FakeTasks(string folder)
{
    public const string Consolidator = @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator";
    public const string UsbCeip = @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip";
    public const string QueueReporting = @"\Microsoft\Windows\Windows Error Reporting\QueueReporting";

    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public string Folder => folder;

    private string FileOf(string path) => Path.Combine([folder, .. path.Split('\\', StringSplitOptions.RemoveEmptyEntries)]);

    public void Add(string path, bool enabled)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileOf(path))!);
        new XDocument(new XElement(Ns + "Task", new XElement(Ns + "Settings", new XElement(Ns + "Enabled", enabled)))).Save(FileOf(path));
    }

    public bool IsOn(string path) => (bool)XDocument.Load(FileOf(path)).Descendants(Ns + "Enabled").Single();

    public int Run(string tool, string arguments)
    {
        var parts = arguments.Split('"');
        if (tool != "schtasks.exe" || parts is not ["/change /tn ", var path, " /enable" or " /disable"] || !File.Exists(FileOf(path)))
        {
            return 1;
        }
        Add(path, parts[2] == " /enable");
        return 0;
    }
}
