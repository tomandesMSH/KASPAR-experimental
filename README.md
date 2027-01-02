> [!WARNING]
> **This is the experimental version of [KASPAR](https://github.com/tomandesMSH/KASPAR).** Most of the changes here are written by AI and merged automatically, and not everything has been tested on Windows. For normal use, get the real one from the [KASPAR releases](https://github.com/tomandesMSH/KASPAR/releases).

[![Documentation](https://img.shields.io/badge/Documentation-–?style=for-the-badge&logo=gitbook&color=blue)](https://tomandes.eu/KASPARDocs/)
![Logo](https://github.com/tomandesMSH/KASPAR/blob/main/files/kasparlogo.png?raw=true)

## About

KASPAR is a Windows utility for tweaking settings that aren't exposed in the standard UI. It lets advanced users modify registry keys and other system options safely, through a normal app instead of digging through `regedit` or Group Policy by hand.

## Features

- Modify Windows settings that are normally hidden or hard to reach
- Applies the registry changes for you
- Tweaks can be reverted

## Requirements

- Windows 10 or later
- [.NET SDK](https://dotnet.microsoft.com/download), if building from source (the app shell is [WinUI 3](https://learn.microsoft.com/windows/apps/winui/winui3/))

## Usage

Download `KASPAR-win-Setup.exe` from [Releases](https://github.com/tomandesMSH/KASPAR/releases), install it, and pick a script to run.

To run from source instead:

```
git clone https://github.com/tomandesMSH/KASPAR.git
cd KASPAR/src/KASPAR
dotnet run
```

### Command line

To set up several PCs the same way, export a profile on one of them and apply it from a terminal that runs as administrator:

```
start /wait KASPAR.exe --apply kaspar-profile.json
```

Besides the tweaks that are on, a profile holds the background services and telemetry tasks that are off, the camera, microphone and location permissions that are off for all apps or for desktop programs, and the DNS provider. What a PC does not have is skipped.

To install Windows again, save the setup first and put it back afterwards:

```
start /wait KASPAR.exe --backup D:\Backups
start /wait KASPAR.exe --restore D:\Backups
```

`--backup` saves what Back Up for Reinstall in the window ticks from the start, in a new folder each time. `--restore` uses the newest backup in the folder and turns on all tweaks, settings and Windows features in it, adds the network drives and turns off the startup apps that were off and blocks the programs that could not go online, so only use a backup you made yourself. With `--all` at the end, `--backup` also saves the Wi-Fi passwords and BitLocker recovery keys, which everybody who can open the folder can read, and `--restore` also installs your programs. A folder in quotes must not end with a backslash.

To look after a PC, for example from a script:

```
start /wait KASPAR.exe --health
start /wait KASPAR.exe --slow
start /wait KASPAR.exe --connection
start /wait KASPAR.exe --in-use D:\Photos
start /wait KASPAR.exe --fix printer network
start /wait KASPAR.exe --clean
start /wait KASPAR.exe --update-programs
start /wait KASPAR.exe --uninstall-apps
start /wait KASPAR.exe --features on NetFx3
start /wait KASPAR.exe --startup off "Microsoft Teams"
start /wait KASPAR.exe --internet block "C:\Games\game.exe"
start /wait KASPAR.exe --updates pause 14
start /wait KASPAR.exe --updates check
```

`--health` shows the condition of the drives and the battery, the free space, whether the drives are encrypted, the devices that have no driver or an error, and the crashes of the last 30 days. It changes nothing and never shows a recovery key.

`--slow` finds out what makes the PC slow right now, so use it while it is slow. It measures for five seconds which programs keep the processor, the memory and the Windows drive busy, whether the processor runs slower than it should, for example because of heat, and whether drivers take too much. It says what the main reason is and what helps. It changes nothing and ends no program.

`--connection` finds out why the internet is slow or does not work. It looks at the adapter, the router, the internet behind it, the DNS servers, a proxy and the clock, and says which one is the reason and what helps. For that it pings the router and public servers of Cloudflare and Quad9, tries to reach one of Google too, asks the DNS servers of the PC for example.com and opens two or three addresses of Microsoft. It changes nothing.

`--in-use` finds out why Windows cannot delete, move or eject something because it is open in another program. It names the programs and services that use a file, a folder with everything in it, or a drive such as `E:`, and changes nothing. With `--end` at the end it closes the programs, and ends those that stay open after ten seconds, so what is not saved there is lost. Services, parts of Windows, programs of other accounts and the terminal you started it from are only named, and nothing is closed for files of Windows itself. It does not work for network drives.

`--fix` runs repairs of Fix Problems: `taskbar`, `printer`, `network`, `search`, `sound`, `store`, `icons`, `folder-views`, `windows-update`, `clock` and `system-files`, one or more of them.

`--clean` deletes what Free Up Space ticks from the start: old temporary files and old update downloads. With `--all` at the end it also deletes the browser and graphics caches, the crash reports and everything in the Recycle Bin. `--update-programs` updates the programs that have a newer version in winget, the package manager of Windows. An open program may be closed for that, so save your work first. With `--all` it includes the ones that usually update themselves.

`--uninstall-apps` alone lists the apps that came with Windows or from the Store and can be uninstalled. With names from that list after it, for example `--uninstall-apps Microsoft.BingNews Microsoft.Todos`, it uninstalls these with their settings and data, and does not ask again. `often-removed` stands for all apps the list marks that way, so look at the list first. An app that is not installed is skipped. With `--everyone` at the end it uninstalls them for all accounts of the PC, and new accounts no longer get them.

`--features` lists the optional parts of Windows that the Windows Features tool knows, such as .NET Framework 3.5, WSL or Windows Sandbox, with their state. `--features on` and `--features off` with names from that list after it turn them on or off. A part that this edition of Windows does not have is skipped. Some are downloaded from Microsoft, and some need a restart.

`--startup` lists the programs, Store apps and scheduled tasks that start with Windows, with their state. `--startup off` and `--startup on` with names from that list after it turn them off or on, like the Startup Apps tool. Nothing is uninstalled, and a name that is not in the list is skipped.

`--internet` lists the programs that were blocked with Block Internet Access and the ones that are connected right now. `--internet block` with the paths of programs after it keeps them from going online, with two rules in Windows Firewall for each. They do not reach other devices in your network either, and get no updates. `--internet allow` with paths or names such as `game.exe` ends that. Parts of Windows and apps from the Microsoft Store cannot be blocked, and a program that an update moves to a new folder has to be blocked again.

`--updates` shows whether Windows Update is paused. `--updates pause 14` pauses it for 14 days, security fixes too, and `--updates resume` ends that. `--updates stay` keeps Windows on the installed version, such as 24H2, and `--updates move-on` lets it move to newer ones again.

`--updates check` finds out why Windows updates fail or do not come. It shows the updates that failed in the last 90 days and did not work later, with what the error means and what helps, and whether a service, a policy, a full drive or a pending restart holds updates back. It changes nothing. It also lists the installed updates, and `--updates uninstall KB5044033` uninstalls one of them, for example if something no longer works since then. Its security fixes are gone too, and Windows soon installs it again unless you pause updates. An update that is not installed is skipped, and some are permanent.

`--revert` turns the same tweaks off again and puts back those settings if KASPAR changed them, `--reapply` turns on again what Windows turned off, for example in an update, and turns off again the services and telemetry tasks that it turned on, `--revert-all` turns off everything that was turned on with KASPAR and puts back the services, telemetry tasks, DNS servers, region, update pause, Windows version lock, power plan, wake settings, Windows features, startup apps, blocked programs, app permissions and right-click menu items changed with its tools, for example before you uninstall it, `--export` saves a profile, `--check` shows what Security Check finds without changing anything, `--list` shows all tweaks with their state and `--help` lists the presets, which work in place of a file. The exit code is 0 when everything worked, 1 when a tweak failed or was left as it is, and 2 when nothing was started. For `--check`, `--health`, `--slow`, `--connection` and `--updates check`, 1 means that there is a problem or that something could not be checked. Without administrator rights that can be the list of files that are not checked for viruses, the encryption of the drives or the installed updates. For `--in-use`, 1 means that something uses it, with `--end` that something still does. For `--fix`, `--clean`, `--update-programs`, `--uninstall-apps`, `--features`, `--startup`, `--internet` and `--updates`, 1 means that a part failed, and files in use do not count.

### After a Windows update

Windows updates sometimes turn tweaks off again, or turn on services and telemetry tasks that you turned off in Background Services. KASPAR shows that when you open it, and can change it back. To hear about it without opening KASPAR, turn on "Tell me at sign-in when Windows reverts tweaks" in the Profile menu. The check runs once at sign-in without administrator rights, changes nothing and does not keep running.

## Documentation

Full docs: https://tomandes.eu/KASPARDocs/
