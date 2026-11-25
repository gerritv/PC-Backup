# Home File Backup

A C#/.NET 10 Windows file backup prototype, developed in VS Code with the .NET CLI. See [BACKUP-TOOL-DESIGN.md](BACKUP-TOOL-DESIGN.md) for requirements, the December 20 target, and current scope.

## Build

```powershell
dotnet build src/HomeFileBackup.Cli/HomeFileBackup.Cli.csproj
```

## Configure

```powershell
dotnet run --project src/HomeFileBackup.Cli -- config init "$env:USERPROFILE\PC-Backup\backup.config.json" "\\server\share\PC-Backup" "$env:USERPROFILE\Documents" "$env:USERPROFILE\OneDrive"
```

The configuration has a separate repository subfolder for this PC. Edit each source's `ExcludePatterns` array before scanning or backing up. A bare name matches that file or directory name anywhere in the tree; useful examples include `node_modules`, `.git`, `bin`, and `obj`.

## Scan

```powershell
dotnet run --project src/HomeFileBackup.Cli -- scan-config "$env:USERPROFILE\PC-Backup\backup.config.json"
```

The scan reports elapsed time and progress, detects inaccessible files and OneDrive placeholders, skips directory reparse points, and supports Ctrl+C. It shows issue counts first and only three sample paths per category. The complete issue list is saved to `%LOCALAPPDATA%\HomeFileBackup\Reports`.

For a one-off scan, pass roots directly and exclusions explicitly:

```powershell
dotnet run --project src/HomeFileBackup.Cli -- scan "$env:USERPROFILE\OneDrive" --exclude node_modules --exclude .git
```

## Full backup and restore prototype

```powershell
dotnet run --project src/HomeFileBackup.Cli -- backup "$env:USERPROFILE\PC-Backup\backup.config.json"
dotnet run --project src/HomeFileBackup.Cli -- list "$env:USERPROFILE\PC-Backup\backup.config.json"
```

Restore every file from a run to a new, empty destination. Files are organized under one subfolder per configured source ID. Replace `RUN_ID_FROM_LIST` with the ID shown by the `list` command.

```powershell
dotnet run --project src/HomeFileBackup.Cli -- restore "$env:USERPROFILE\PC-Backup\backup.config.json" RUN_ID_FROM_LIST "$env:USERPROFILE\PC-Backup\Restore-Review"
```

The prototype stores file data as SHA-256-addressed objects, verifies newly written objects, and publishes a run manifest only after the run finishes. Restores verify each file's length and hash and refuse to overwrite an existing non-empty destination. The repository cannot overlap a configured source root.

## Current limitations

Only Full backups and whole-run restores are implemented. Differential/Incremental runs, retention, VSS snapshots, file-by-file restore selection, scheduled execution, and an installer are still to come. Current verification covered a small scratch-folder backup/restore roundtrip; the network share and real OneDrive trees have not yet been exercised by the backup engine.
