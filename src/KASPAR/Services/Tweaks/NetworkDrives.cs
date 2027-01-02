using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace KASPAR.Services.Tweaks;

/// <summary>A folder of another PC or a NAS that has a drive letter here.</summary>
/// <param name="Letter">Like Z:</param>
/// <param name="Path">Like \\server\share</param>
/// <param name="User">The name Windows signs in with there, or empty if it is the one of this account.</param>
internal sealed record NetworkDrive(string Letter, string Path, string User);

/// <summary>
/// The network drives that Windows connects at every sign-in. Each has a key with its letter in the settings of the user.
/// Passwords are somewhere else, in the Credential Manager, and are never read.
/// </summary>
internal static partial class NetworkDrives
{
    private const string Key = "Network";

    /// <summary>File sharing of Windows. Others, such as WebDAV, need more than these values.</summary>
    private const string Provider = "Microsoft Windows Network";
    private const int ProviderType = 0x20000; // WNNC_NET_SMB
    private const int Disk = 1; // RESOURCETYPE_DISK
    private const int AskForPassword = 4; // DeferFlags: connects although the password is not known yet

    /// <summary>The drives a backup can hold, and the letters of the others.</summary>
    public static (IReadOnlyList<NetworkDrive> Drives, IReadOnlyList<string> Others) Read(IRegistry registry)
    {
        List<NetworkDrive> drives = [];
        List<string> others = [];
        foreach (var name in registry.SubKeyNames(RegistryHive.CurrentUser, Key).Order(StringComparer.OrdinalIgnoreCase))
        {
            string Text(string value) => registry.ReadValue(RegistryHive.CurrentUser, $@"{Key}\{name}", value) as string ?? "";

            var letter = name.ToUpperInvariant() + ":";
            // Without a user name Windows writes a number there.
            var drive = Parse($"{letter}\t{Text("RemotePath")}\t{Text("UserName")}");
            if (drive is not null && (Text("ProviderName") is "" or Provider))
            {
                drives.Add(drive);
            }
            else
            {
                others.Add(letter);
            }
        }
        return (drives, others);
    }

    /// <summary>Connected from the next sign-in on. Connecting right away would only be visible to programs that run as administrator.</summary>
    public static void Add(IRegistry registry, NetworkDrive drive)
    {
        void Write(string name, object value) => registry.WriteValue(RegistryHive.CurrentUser, $@"{Key}\{drive.Letter[..1]}", name, value);

        Write("ProviderName", Provider);
        Write("ProviderType", ProviderType);
        Write("ConnectionType", Disk);
        Write("DeferFlags", AskForPassword);
        Write("UserName", drive.User.Length > 0 ? drive.User : 0);
        // Last, because without it there is no drive.
        Write("RemotePath", drive.Path);
    }

    /// <summary>The line of a drive in a backup.</summary>
    public static string Format(NetworkDrive drive) => $"{drive.Letter}\t{drive.Path}\t{drive.User}".TrimEnd('\t');

    /// <summary>Null if the line is not a drive letter with a shared folder.</summary>
    public static NetworkDrive? Parse(string line) => Line().Match(line) is { Success: true } match
        ? new NetworkDrive(match.Groups[1].Value.ToUpperInvariant(), match.Groups[2].Value, match.Groups[3].Value)
        : null;

    [GeneratedRegex("""^([A-Za-z]:)\t(\\\\[^\\/:*?"<>|\p{Cc}]+(?:\\[^\\/:*?"<>|\p{Cc}]+)+)(?:\t([^\p{Cc}]*))?$""", RegexOptions.CultureInvariant)]
    private static partial Regex Line();
}
