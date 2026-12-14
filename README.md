# Keelson

## Overview

Keelson is a Windows disk cloning and imaging tool with a WPF desktop window. It copies a GPT/UEFI Windows disk onto another disk, or saves the disk to a compressed `.keelson` image that can be restored later. It runs from inside Windows 10 or 11, so no bootable USB stick is needed, and it works with drives from any manufacturer. The source disk can be the running Windows disk, because Keelson reads it through a Volume Shadow Copy (VSS) snapshot.

**Warning:** a clone or a restore **erases the disk chosen as the target**. Test on spare disks or virtual disks first, and keep the source disk unchanged until the new disk has been confirmed to boot.

## Features

- Disk-to-disk cloning of the running Windows disk using VSS shadow copies
- Used-cluster copy for NTFS volumes, based on the NTFS allocation bitmap, so unused space is skipped
- New GPT disk and partition GUIDs, a new protective-MBR signature and a new NTFS volume serial on the target, so Windows can tell the two disks apart
- UEFI boot repair with `bcdboot` against the copied Windows and EFI partitions
- Partition resize: the Windows/NTFS partition grows on a larger target, and shrinks on a smaller target only when all allocated clusters and NTFS metadata fit
- Compressed `.keelson` image format with SHA-256 verification on save and before restore
- Safety checks before any disk is written: system disk, same disk twice, BitLocker, typing `ERASE` to confirm, running on battery, sector size, and unsupported disk types (MBR, dynamic disks, Storage Spaces, ReFS)
- Startup diagnostics and logs (`Keelson.exe --diagnose`)
- Unit tests for the disk logic that run on Windows or Linux, plus a Windows VHDX integration test

## Tech stack

- C# 12 on .NET 8
- WPF (XAML) for the desktop UI, using the MVVM pattern
- Windows APIs: VSS through WMI, WMI storage queries (`MSFT_Disk`, `Win32_DiskDrive`), raw `\\.\PhysicalDriveN` access, BitLocker status, `bcdboot`
- xUnit tests
- PowerShell publish script (`publish.ps1`) that builds a self-contained single-file `Keelson.exe`
- GitHub Actions CI on Ubuntu and Windows

## Build

On a 64-bit Windows PC with the .NET 8 SDK:

```powershell
.\publish.ps1
```

This produces `src\Keelson.App\bin\Release\net8.0-windows\win-x64\publish\Keelson.exe`. See [Get the program](#get-the-program) and [Publish troubleshooting](#publish-troubleshooting) for details.

To run the library tests on any OS with the .NET 8 SDK:

```text
dotnet test tests/Keelson.Core.Tests/Keelson.Core.Tests.csproj -c Release
```

## Skills demonstrated

- Systems programming in C#: raw disk I/O, GPT partition tables, and NTFS on-disk structures
- Windows administration: VSS snapshots, WMI storage queries, BitLocker state, UEFI boot configuration with `bcdboot`
- Designing a file format with compression and integrity checks
- Defensive design for destructive operations: pre-flight safety checks, explicit confirmation, and logging
- WPF desktop development with MVVM, background work, progress reporting and cancellation
- Unit and integration testing with xUnit, and CI with GitHub Actions

---

Keelson copies a Windows disk onto another disk, or saves that disk as an image and writes the image back later. It runs inside Windows 10 or Windows 11. It does not use a bootable USB stick. It is not tied to one drive brand.

A clone or a restore **erases the disk you choose as the target**. The only way to get the data back is from the source disk or from an image you still have.

Keelson is an independent tool. It is not published by, or affiliated with, any computer maker or disk manufacturer. Nothing in it is taken from another vendor's migration utility.

## What was tested, and what was not

**Tested here, on Linux, without Windows and without real disks.** The library tests use in-memory disks. They check the GUID partition table bytes, NTFS boot-sector edits, the rule that refuses a shrink when allocated clusters sit past the end of a smaller disk, the rule that accepts a shrink when the metadata does fit, safety blocks (system disk, same disk twice, BitLocker, the word `ERASE`, battery), a clone that copies only the marked clusters, new disk and partition ids, and a compressed image that round-trips and fails when a byte is changed. Those tests passed: 36 tests, 0 failures.

**Not tested in this environment.** This project was written on Linux. The WPF window was not compiled here, and it was not opened. The Windows disk calls (volume shadow copy, raw `\\.\PhysicalDriveN` reads and writes, `bcdboot`, filesystem extend) were not executed. The VHDX test below was not run.

**Not tested on hardware.** Keelson has not been tried on a Dell Latitude 3540, or on any other real PC, or on a real NVMe drive in a USB enclosure. Do not treat a first clone of the only copy of a system as safe until you have confirmed that the new disk boots. Keep the old disk unchanged until that boot works.

## Raw disk writes

These steps write straight to a physical disk. A mistake, a crash, or a power loss in the middle of them leaves the target incomplete and unsafe to boot:

- Replacing the target's partition table.
- Copying partition bytes onto the target.
- Extending the NTFS volume after a larger disk is used.
- Running `bcdboot` so the target has new UEFI boot files.

Keelson refuses to start those steps until the checks below pass. It records them in a log under `%ProgramData%\Keelson\Logs`, then `%LocalAppData%\Keelson\Logs`, then `%TEMP%\Keelson\Logs`, then `KeelsonLogs` next to the exe. Unused space on the target is not securely erased; old bytes can remain in clusters the copy does not touch.

## Get the program

There is no installer. On a 64-bit Windows PC with the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0):

```powershell
.\publish.ps1
```

The script checks that the .NET 8 SDK is installed and that nuget.org answers before it builds. If restore or publish fails, it stops with a non-zero exit and does not claim the exe was published. It prints the path only when that file is on disk:

`src\Keelson.App\bin\Release\net8.0-windows\win-x64\publish\Keelson.exe`

It contains the .NET runtime, so the PC you carry it to does not need the SDK. The executable is not code-signed. Windows SmartScreen will warn about an unknown publisher. That warning is expected.

The publish folder also contains `Keelson.cmd`. Run that instead of `Keelson.exe` when the program is on a USB stick or exFAT drive. The command file copies the exe into this PC's temp folder, points the single-file extractor at that same temp folder, and starts the copy. A single-file exe can pass the administrator prompt and then exit with no window when Windows cannot map or extract it directly from removable media.

`Keelson.exe --diagnose` writes disk-list and environment details to a log (ProgramData, then LocalAppData, then TEMP, then a `KeelsonLogs` folder next to the exe) and opens a console. If startup fails after that, the same locations receive `keelson-crash-*.log`, and a message box shows the error and the path.

Once this project is in a Git repository, the Windows CI job also uploads `Keelson.exe` as the `Keelson-win-x64` artifact.

Double-click the exe. Windows asks for administrator permission. Keelson cannot list or write disks without it.

## Clone a disk

1. Connect the new disk. A USB enclosure is fine. Confirm the model and the size in the list. USB is labeled, because it is easy to pick the wrong removable disk.
2. Choose the source and the target. The disk Windows is running from can be the source. It cannot be the target.
3. Pick the source drive and the target drive. The source card shows the drive number, its capacity, and each volume as used space over total space. Type `ERASE` in capital letters. If the PC is on battery, tick the battery line as well.
4. Press **Start**. Keelson reads the NTFS allocation bitmap, shows anything that blocks the copy, and starts only when the checks pass. You can keep using Windows. Do not unplug either disk. Cancel leaves a half-written target if the write has already started. Run the copy again to start over; that erases the target.
5. The bar along the bottom shows percent, elapsed time, megabytes copied, speed, and remaining time.
6. Shut down. Boot from the new disk **alone** the first time. Install it in the PC, or pick it in the firmware boot menu (on many Dell PCs that menu is F12). Leave the old disk disconnected for that first boot if you can. Both copies attached at once can make Windows boot the old disk.

Keelson gives the target a new disk id, new partition ids, a new protective-MBR signature, and a new NTFS volume serial, so Windows can see both disks at once after the copy. It then runs `bcdboot` against the copied Windows folder and the copied EFI partition:

```text
bcdboot <copied>\Windows /s <target EFI>: /f UEFI /c
```

`/s` writes the boot files onto that EFI partition and does not add a firmware boot entry on the PC you are running. `/c` builds a fresh boot store so the old partition ids are not kept. The firmware is expected to find `\EFI\Boot\bootx64.efi` on the new disk, or you choose the disk in the boot menu.

## Save or restore an image

**Save image.** Pick the source disk and a folder on a **different** disk. The file is named `Keelson-<model>-<time>.keelson`. NTFS partitions store allocated clusters. EFI, reserved, and other partitions are stored whole. The file is compressed unless you clear Compress. After writing, Keelson reads the file back and checks a SHA-256 of the uncompressed chunks. If the hash does not match, the file is deleted.

**Restore.** Pick the image and the disk that will be erased. The image cannot live on that disk. The same `ERASE` confirmation is required. Restore checks the hash before it writes.

The image header starts with the bytes `KEELSON1`. It is not an image made by any other program, and other programs will not restore it.

## Turn BitLocker off first

Keelson stops if any source volume is still encrypted, if encryption or decryption is in progress, or if it cannot tell. Suspended BitLocker is still encrypted. Keelson does not bypass it.

In an administrator command prompt:

```text
manage-bde -status C:
manage-bde -off C:
```

Wait until the status says **Fully Decrypted**. Decryption of a large disk takes a long time and wants the PC on power. Device encryption in Windows Settings is the same family of protection: turn it off and wait until the volume is fully decrypted.

## Other checks

- Source and target cannot be the same disk, including two entries that report the same serial number.
- The disk that holds `Keelson.exe`, and the disk that holds an image being restored, cannot be the target.
- A target smaller than the data is refused. Keelson will shrink the Windows partition (or the largest NTFS partition, if there is no Windows folder) only when every allocated cluster fits, and the NTFS master file table, its mirror, and the allocation bitmap fit in the smaller size. If files or that metadata sit too far into the volume, nothing is written. Shrink the volume in Disk Management, which moves those files, and try again.
- A larger target grows that same partition. After the copy, Windows is asked to extend the NTFS volume into the extra space. If the extend fails, the copy can still be bootable at the old size. Disk Management can extend it later.
- EFI, Microsoft reserved, and recovery partitions keep their size. Recovery stays at the end of the disk.
- A laptop on battery must be acknowledged. Prefer AC power. A power cut during the write destroys the target.
- Fast Startup should be off before the first boot from the new disk (`powercfg /h off`, or turn off Fast Startup under Power Options). Use Shut down, not Restart, after changing it.

## What Keelson will not copy

- MBR disks. A UEFI Windows disk is GPT. Keelson stops on any other partition table.
- Dynamic disks, Storage Spaces, and ReFS.
- Disks whose logical sector size is not 512 or 4096, or a source and target whose sector sizes differ.
- A Windows install that is still encrypted.
- Boot entries for a second operating system. Those partitions are copied as raw bytes. Only the Windows UEFI boot files are rebuilt.
- OEM recovery menus that depend on the old partition ids. The Windows system itself is what `bcdboot` sets up.

A shadow copy is required for the running Windows volume. Other NTFS volumes are shadow-copied when Windows allows it. If a crash leaves a shadow behind, the next launch of Keelson tries to delete the ones it recorded. You can also run `vssadmin delete shadows /for=C:`.

## Build and test

The disk logic is in `src/Keelson.Core`. The Windows calls are in `src/Keelson.Windows`. The window is in `src/Keelson.App`.

On any OS with the .NET 8 SDK:

```text
dotnet test tests/Keelson.Core.Tests/Keelson.Core.Tests.csproj -c Release
```

On Windows, as administrator, this also builds the app and runs the VHDX test when the process is elevated:

```text
dotnet test Keelson.sln -c Release
```

The VHDX test creates two virtual disks with diskpart, copies a marker file from one to the other, checks the Windows partition grew, and runs `bcdboot` from **this PC's** Windows directory onto the target EFI partition. The virtual disk does not contain a Windows installation. The test refuses to continue if it cannot prove the disk number belongs to the VHDX it just created, or if that disk is the running system disk. It was not executed while this project was being written.

## Publish troubleshooting

`.\publish.ps1` is the supported way to build `Keelson.exe`. A red message and a non-zero exit mean the exe was not produced. Ignore any earlier `Keelson.exe` left in the publish folder from a previous successful run; the script only prints `Published ...` when the file is present after this run.

### NU1100, "unable to resolve", and "Failed to restore"

On SDK 8.0.428 a failed self-contained publish looks like this:

- `System.Management (>= 8.0.0)`
- `Microsoft.NET.ILLink.Tasks (>= 8.0.34)`
- `Microsoft.NETCore.App.Runtime.win-x64`
- `Microsoft.WindowsDesktop.App.Runtime.win-x64`
- `Microsoft.AspNetCore.App.Runtime.win-x64` at version 8.0.34

Those version numbers are not a pin in the Keelson projects. Nothing in the csproj files sets `RuntimeFrameworkVersion`. SDK 8.0.428 itself asks NuGet for runtime packs 8.0.34 and for the matching ILLink tasks when you publish `--self-contained`. `System.Management` 8.0.0 is the WMI package used to list disks. The AspNetCore runtime pack is pulled in by the Windows desktop SDK even though Keelson is not an ASP.NET app. NuGet prints `(>= …)` for all of these when it cannot download them.

NU1100 on that whole set means this PC did not get packages from a NuGet feed. A fresh SDK install does not contain the self-contained runtime packs; they are downloaded at publish time. The usual cause is that nuget.org is missing from the NuGet sources, or a work network blocks `https://api.nuget.org/v3/index.json`.

The script checks both before it builds. If you call `dotnet publish` yourself and see NU1100:

1. Install the .NET 8 SDK if `dotnet --list-sdks` shows no `8.0.x` line. A newer SDK alone is not enough.
2. List sources with `dotnet nuget list source`. nuget.org should be `[Enabled]` and its URL should be `https://api.nuget.org/v3/index.json`. The Visual Studio offline folder is not a substitute.
3. If it is missing: `dotnet nuget add source https://api.nuget.org/v3/index.json --name nuget.org`
4. If it is disabled: `dotnet nuget enable source nuget.org`
5. Open `https://api.nuget.org/v3/index.json` in a browser on the same PC. If that fails, the network is blocking NuGet. Allow `api.nuget.org`, set `HTTPS_PROXY` if a proxy is required, or add the internal mirror your company provides with `dotnet nuget add source`.
6. Do not add `RuntimeFrameworkVersion` 8.0.34 (or any other version) to the project to chase the error. The pack would still have to be downloaded, and a pin breaks restore on a different SDK patch.

## If the window never appears

The program manifest already asks Windows for administrator permission. Keelson does not start a second copy of itself. A double-click should leave one `Keelson` process. If Task Manager shows two, end both and start the newly published exe once.

The log’s first lines are the build version, git commit, build time, the exact command line, the process id, the parent process id, and whether that process is elevated. Every later startup step is a numbered line, and each line is flushed. The last numbered line is the step that process reached.

After that you should see one window titled `Keelson` plus the commit, saying `Loading disks…`. Disk listing starts only after that window has painted. If listing takes longer than 20 seconds, the window stays open, says so, and has a Retry button. If the window has not painted within 15 seconds, a message box names the log.

`Keelson.exe --diagnose` writes that same summary to the log, to the parent console when there is one, and to a message box. It does not list disks before the window is open.

1. Run `Keelson.cmd` from the same folder as `Keelson.exe` when the folder is on a USB or exFAT drive. It copies the exe to `%TEMP%\KeelsonLaunch` and sets `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to `%TEMP%\KeelsonBundle` before starting it.
2. Or set that variable yourself and start the exe from an NTFS disk:

```text
set DOTNET_BUNDLE_EXTRACT_BASE_DIR=%TEMP%\KeelsonBundle
Keelson.exe --diagnose
```

3. Look for `keelson-*.log` and `keelson-crash-*.log` in `%ProgramData%\Keelson\Logs`, `%LocalAppData%\Keelson\Logs`, `%TEMP%\Keelson\Logs`, and `KeelsonLogs` next to the exe.

Running from a USB stick does not close Keelson. That disk stays in the list with a note and cannot be chosen as the target. The running Windows disk is still never a target. A missing WMI Storage provider falls back to `Win32_DiskDrive` and shows the reason on the window instead of exiting.

## License

MIT. See [LICENSE](LICENSE).
