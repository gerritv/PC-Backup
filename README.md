# Home File Backup

A C#/.NET 10 Windows file backup prototype, developed in VS Code with the .NET CLI. See [BACKUP-TOOL-DESIGN.md](BACKUP-TOOL-DESIGN.md) for requirements, the December 20 target, and current scope.

## Build

```powershell
dotnet build HomeFileBackup.sln
```

## Install a release

Download `HomeFileBackup-win-x64.msi` from the [GitHub Releases page](https://github.com/gerritv/PC-Backup/releases) and run it to install the self-contained GUI and CLI on 64-bit Windows. The zip remains available as a portable option. Neither package requires a separate .NET installation.

To publish a release, create and push a version tag from the commit you want to ship. GitHub Actions builds the GUI and publishes the zip as a release asset:

```powershell
git tag v1.0.0
git push origin v1.0.0
```

Replace `v1.0.0` with the next version. The action uses the tag as the release version and generates release notes from GitHub's commit history. After downloading the release, follow the configuration instructions below to set up each PC's repository and source folders.

## Configure

```powershell
dotnet run --project src/HomeFileBackup.Cli -- config init "$env:USERPROFILE\PC-Backup\backup.config.json" "\\server\share\PC-Backup" "$env:USERPROFILE\Documents" "$env:USERPROFILE\OneDrive"
```

The configuration has a separate repository subfolder for this PC. Edit each source's `ExcludePatterns` array before scanning or backing up. A bare name matches that file or directory name anywhere in the tree; useful examples include `node_modules`, `.git`, `bin`, and `obj`.

### Windows backup GUI

Open the configuration in the Windows GUI to start Full, Differential, or Incremental backups, monitor run progress and start time, review completed runs and their issues, inspect failure/cancellation logs, edit selected folders, and manage the existing daily schedule:

```powershell
dotnet run --project src/HomeFileBackup.Gui -- backup.config.json
```

The Overview tab starts and monitors runs. Sources shows the folder tree, exact source roots, and exclusions; expand **User profile (includes hidden folders)** to browse locations such as `AppData`. Maintenance scans configured sources and reports readable file totals, excluded entries, issues, and the three largest files per source. It also clears the local event logs or applies configured retention to old Full sets and dependent runs. History lists completed runs and issue details, plus the local failure/interruption event log. Select a verified run and choose **Restore selected run…** to restore the full point or checked files/folders to a chosen destination. Overwrite is optional and applies only to matching file paths; unrelated files are left alone. The repository and configured source folders are protected as restore destinations. Settings shows the repository and schedule controls. The repository path and machine ID remain in the configuration; the GUI does not change them. Directory reparse points are currently reported and not followed. NTFS ACL preservation and alternate storage formats remain future work. The CLI remains available for scans, full restores, and repository diagnostics.

VSS can be enabled by setting `"UseVssSnapshots": true` in `backup.config.json`. The backup process must run elevated (Administrator), and VSS requires local Windows source volumes; UNC sources are unsupported. The engine creates temporary snapshots for the selected volumes, reads all source files from those snapshots, and removes them when the run ends. VSS availability and cleanup should be exercised on each target PC before relying on this option.

## Scan

```powershell
dotnet run --project src/HomeFileBackup.Cli -- scan-config "$env:USERPROFILE\PC-Backup\backup.config.json"
```

The scan reports elapsed time and progress, detects inaccessible files and OneDrive placeholders, skips directory reparse points, and supports Ctrl+C. It shows issue counts first and only three sample paths per category. The complete issue list is saved to `%LOCALAPPDATA%\HomeFileBackup\Reports`.

For a one-off scan, pass roots directly and exclusions explicitly:

```powershell
dotnet run --project src/HomeFileBackup.Cli -- scan "$env:USERPROFILE\OneDrive" --exclude node_modules --exclude .git
```

## Full, Differential, and Incremental backups

```powershell
dotnet run --project src/HomeFileBackup.Cli -- backup "$env:USERPROFILE\PC-Backup\backup.config.json" Full
dotnet run --project src/HomeFileBackup.Cli -- backup "$env:USERPROFILE\PC-Backup\backup.config.json" Differential
dotnet run --project src/HomeFileBackup.Cli -- backup "$env:USERPROFILE\PC-Backup\backup.config.json" Incremental
dotnet run --project src/HomeFileBackup.Cli -- list "$env:USERPROFILE\PC-Backup\backup.config.json"
```

The run list shows restore-point type, completion and verification status, file count, parent run, source issue count, and manifest changes since the parent (added, removed, content-changed, and unchanged paths). Completed runs also report application-level source read bytes and active read rate, plus repository object write bytes and active write rate; these values appear in CLI output, GUI history, and scheduled email reports. Source read counts include the hash pass and a second read for new objects. Rates divide bytes by time spent in the stream read/write calls, so cached reads can report higher rates than physical disk throughput. Repository writes count content object payloads, not manifests or verification reads. For an incomplete run, removals may include files omitted because of source issues.

Restore every file from a run. Files are organized under one subfolder per source name from that run (for example, `Documents`, `Pictures`, or `Downloads`). If source names collide, the source ID is added to distinguish them. Existing files at matching paths stop the restore; choose a different destination or use the GUI's explicit overwrite option. Replace `RUN_ID_FROM_LIST` with the ID shown by the `list` command.

```powershell
dotnet run --project src/HomeFileBackup.Cli -- restore "$env:USERPROFILE\PC-Backup\backup.config.json" RUN_ID_FROM_LIST "$env:USERPROFILE\PC-Backup\Restore-Review"
```

Check every published run and its referenced objects, or inspect abandoned work after an interrupted backup:

```powershell
dotnet run --project src/HomeFileBackup.Cli -- verify "$env:USERPROFILE\PC-Backup\backup.config.json"
dotnet run --project src/HomeFileBackup.Cli -- recover "$env:USERPROFILE\PC-Backup\backup.config.json"
dotnet run --project src/HomeFileBackup.Cli -- retention-preview "$env:USERPROFILE\PC-Backup\backup.config.json"
dotnet run --project src/HomeFileBackup.Cli -- retention-apply "$env:USERPROFILE\PC-Backup\backup.config.json"
```

`verify` and `recover` acquire the repository lock, so run them when no backup is active. `verify` checks manifest structure, Full/Differential/Incremental chain links, object paths, SHA-256 values, and lengths. `recover` reports staging directories and objects not referenced by completed or staged manifests, and changes no backup data. Neither command resumes an interrupted run or deletes candidates. Retry by running the desired backup type again; published runs remain available, while the new run reuses valid objects already present.

`retention-preview` is read-only. It lists older Full sets and their dependent runs as candidates and reports available space on the repository volume. `retention-apply` displays candidate sets and requires typing `DELETE` before deleting them. The GUI also applies retention after successful backups and offers a manual delete action in Settings. Logical file-byte totals are not reclaimable-space estimates because object content is deduplicated across runs.

Preview and install the daily Windows schedule, or remove its tasks:

```powershell
dotnet run --project src/HomeFileBackup.Cli -- schedule-preview "$env:USERPROFILE\PC-Backup\backup.config.json"
dotnet run --project src/HomeFileBackup.Cli -- schedule-install "$env:USERPROFILE\PC-Backup\backup.config.json" 02:00
dotnet run --project src/HomeFileBackup.Cli -- schedule-remove "$env:USERPROFILE\PC-Backup\backup.config.json"
```

The preview selects a monthly Full when due, otherwise a missed Differential for the current week, otherwise a daily Incremental. It uses only verified, complete restore points and skips an Incremental when today's scheduled backup already completed. The install command registers daily and sign-in catch-up tasks under the current Windows account; both require the user to be signed in and the PC to be available. The time is local 24-hour time and defaults to `02:00` when omitted. `scheduled-run` is the task entry point; it makes the decision again when each task fires. Scheduled tasks run the CLI directly, hide its console window, and remain active until the backup exits so Task Scheduler history records the backup's actual result. Run `schedule-install` again after upgrading to replace tasks created by older versions that used a VBScript launcher. After each successful complete backup, retention keeps the configured number of newest verified Full sets and their dependent runs, then deletes unreferenced content objects. Settings defaults are two Full sets and a disabled minimum free-space check (`0 GiB`). A backup stops before starting if repository free space is below the configured threshold.

Scheduled runs can send one email after a verified, complete backup, or after a failed/incomplete run. In Settings, enter recipients, enable reports, and use **Test email** to confirm delivery. The app sends through the default account in classic Outlook already configured on this PC; it does not require an app registration, store your password, or use Google.

The notification configuration is saved to `backup.config.json`:

```json
"EmailNotification": {
  "Enabled": true,
  "Subject": "Home File Backup report",
  "Recipients": ["you@example.com"]
}
```

Classic Outlook must be installed and signed in with the account you want to send from. The new Outlook for Windows does not support this COM-based send path; if you switch and remove classic Outlook, scheduled email reports will stop until the sender integration changes. The scheduled task must run as the same signed-in Windows user with the Outlook profile configured. A mail delivery error is written to task output and does not change the backup result. Manual `backup` runs do not send email.

Failed, cancelled, and interrupted backup outcomes are appended to `%LOCALAPPDATA%\HomeFileBackup\Logs\backup-events.jsonl`. Successful runs are not logged. Interrupted outcomes are recorded when `recover` discovers staging data; logging does not delete or resume it.

Scheduled email attempts are recorded in `%LOCALAPPDATA%\HomeFileBackup\Logs\scheduled-email-events.jsonl`. `OutlookAccepted` means classic Outlook accepted the COM `Send` call; it does not confirm final delivery. Failed attempts include the exception details.

Each run manifest describes the complete tree at that point, so restore selects a single run. Differential runs record the most recent verified Full as their base and parent. Incremental runs record that Full and the preceding complete run as parent. Every file is hashed on read; content with an already stored SHA-256 reuses its immutable object. Existing objects are verified before reuse, and newly written objects are read back and checked. Restores validate chain links, then verify each restored file's length and hash. The GUI can restore selected files/folders and optionally overwrite matching files after confirmation; it leaves unrelated destination files alone. Restores cannot target a configured source root or overlap the repository.

## Current limitations

VSS snapshots remain planned for a later release. MSI creation is part of the tagged GitHub release workflow and requires NuGet access to restore the WiX SDK. Scheduled execution is implemented but has not yet been exercised through Windows Task Scheduler. On 2026-11-25, Full, Differential, and Incremental runs were exercised against `\\circularstore\Users\gerrit\PC-BackupTesting` (Windows Server 2012 R2 / DriveBender), using `OneDrive\Documents\My Projects` as the source (17,544 files, about 7.31 GiB; `node_modules`, `.git`, `bin`, and `obj` excluded). Each run completed and verified. A restore of the Incremental point reconstructed all 17,544 files, and the edited restore-drill file's SHA-256 matched the source. During the drill, only a few files changed between runs because backup implementation files were also being developed inside the selected My Projects tree; the drill file itself changed in each run, including a trailing-whitespace-only Incremental edit. A separate USB smoke test on the 2 TB `E:` drive completed Full, Differential, and Incremental runs; restoring its three-file Incremental point reproduced all source hashes. The test repository remains at `E:\PC-Backup-USB-Repository-Test\GV-DT-USB-DRILL`. A Full, Differential, and Incremental backup of the same 17,544-file source to `E:\PC-Backup\GV-DT` completed. The Differential had no path additions or removals and introduced two documentation objects totaling 20,193 bytes. The Incremental had no path additions or removals and introduced three objects totaling 36,146 bytes for changes to `README.md`, `BACKUP-TOOL-DESIGN.md`, and `FullBackupEngine.cs`. Post-Incremental repository verification passed across 3 run directories and manifests, 52,632 file entries, 13,941 unique objects, and 7,497,438,818 object bytes checked. Restoring the Incremental point reconstructed all 17,544 files / 7,666,008,031 bytes, with the restore engine checking each file's length and SHA-256. An isolated orderly-cancellation and recovery exercise also passed: recovery identified the interrupted staging data, left it untouched, and a fresh retry completed and verified. These checks validate repository and restore paths, but do not establish unattended reliability, power-loss recovery, retention safety, or behavior during disconnects. Keep a separate backup until those cases are exercised.
