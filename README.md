# Home File Backup

Initial .NET 10 solution for a Windows file backup and restore tool.

## Projects

- `src/HomeFileBackup.Core` — backup domain and engine library.
- `src/HomeFileBackup.Cli` — command-line entry point for diagnostics and scheduled runs.

The backup and restore requirements and staged design are in [BACKUP-TOOL-DESIGN.md](BACKUP-TOOL-DESIGN.md).

## Build in VS Code

Open this folder in VS Code, then run the **build app** task or use:

```powershell
dotnet build src/HomeFileBackup.Cli/HomeFileBackup.Cli.csproj
```

## Current command

The first CLI feature inventories one or more selected folders without backing up data:

```powershell
dotnet run --project src/HomeFileBackup.Cli -- scan "$env:USERPROFILE\OneDrive"
```

It reports inaccessible files and cloud placeholders that Windows marks as online-only or not fully present locally. Directory reparse points are reported and skipped to avoid traversing outside the selected tree. Exit code `2` means the scan found at least one issue.

The scan displays progress every 1,000 files or 50 folders and can be cancelled with Ctrl+C. The core scanner exposes progress and cancellation through its API so a future UI can connect those updates to a progress bar.

## Create a starter configuration

```powershell
dotnet run --project src/HomeFileBackup.Cli -- config init "$env:USERPROFILE\PC-Backup\backup.config.json" "\\server\share\PC-Backup" "$env:USERPROFILE\Documents" "$env:USERPROFILE\OneDrive"
```

This writes a versioned JSON configuration for the current PC and selected roots. The repository path is stored but not contacted yet. Add exclusions by editing the source entries' `ExcludePatterns` arrays; the scan command currently accepts folders directly and does not yet apply the saved configuration.

Scan output shows counts first and only the first three example paths per issue category. When there are issues, the complete list is saved as JSON under `%LOCALAPPDATA%\HomeFileBackup\Reports` so large trees do not flood the terminal.
