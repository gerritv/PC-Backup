# Windows File Backup Tool — Initial Design

## Goal

Build a .NET desktop backup and restore tool for two Windows 11 PCs. Each PC runs its own instance and writes to its own folder on a Windows Server 2012 R2 share backed by DriveBender. The tool protects selected file trees, including OneDrive content, and supports restoring a chosen point in time to a different location.

This is a file recovery tool, not a bare-metal or blank-disk recovery product.

## Confirmed requirements

- Prefer C# and modern .NET.
- Target .NET 10 LTS (SDK 10.0.404 is installed in the development environment).
- Develop and build in VS Code using the .NET CLI; do not assume Visual Studio is installed.
- Select source roots, including paths such as `%USERPROFILE%\AppData` and OneDrive, plus explicitly selected exceptions.
- Back up OneDrive files and clearly report files that are online-only or unavailable locally.
- Initial version may report locked/inaccessible files; VSS support is desirable for a later stage.
- Support Full, Differential, and Incremental backups.
- Starting schedule: Full monthly, Differential Mondays, Incremental daily. Make schedule configurable.
- Maintain per-PC backup sets in a separate destination folder per PC.
- Restore files from a selected backup date to a chosen alternate location by default; preserve metadata where feasible and offer a deliberate in-place restore option.
- Verify newly written backup data initially. Add later checksum-based data-store scrubbing to detect damage over time.
- Retain two full backup sets; purge old sets before a run according to configurable free-space policy. Exact cleanup timing and safety behavior remain open pending review of the Reflect manual.
- Existing `.mrimgx` files remain readable with Macrium Reflect. Reading those files from this tool would be useful, but is not required.
- Writing Reflect-compatible `.mrimgx` files is not a requirement; the format is proprietary and no writing example is known.

## Format boundary

Do not name the new format `.mrimgx` or imply Reflect compatibility. Use an explicitly owned format and versioned manifest. Keep a future reader/importer for Reflect backups as a separate research item. File/folder backups and disk images are distinct in Reflect; the user's goal is file-level recovery.

## Proposed initial architecture

Start as a single-user Windows desktop application with a small core library and a command-line runner for scheduling and diagnostics. Keep backup logic independent of the UI. Keep the solution and build workflow VS Code friendly (`dotnet` CLI, workspace tasks and launch configuration as useful).

- **Configuration:** source roots, excludes, destination UNC path, schedule, retention and free-space threshold.
- **Scanner:** enumerate files; identify reparse points, online-only cloud placeholders, locked/inaccessible files, and other skipped items; produce a run report.
- **Snapshot provider:** stage one uses ordinary filesystem reads and reports files that could not be read. A later VSS provider can supply a consistent snapshot to the same scanner/reader pipeline.
- **Backup engine:** create Full, Differential, and Incremental restore points using a versioned manifest and immutable data objects. Do not mutate a completed restore point.
- **Repository:** per-PC directory on the share, with atomic publication of completed runs, integrity metadata, and a clear backup-set catalog.
- **Restore engine:** select a restore point, preview selected files, and copy to an alternate destination by default.
- **Verification:** verify each run after writing; later scrub stored objects against recorded cryptographic checksums.
- **Retention manager:** treat the full and its dependent differentials/incrementals as one set. Implement the exact deletion sequence only after the user confirms desired behavior from Reflect documentation. Always record cleanup decisions and outcomes.

## Data model direction

Each run should have a unique ID, machine ID, timestamp, backup type, parent/base run IDs, source selection/configuration version, completion state, and a manifest of paths, sizes, timestamps, attributes, and content hashes. Incremental runs depend on their preceding restore point; differential runs depend on their base Full. A Full set is the retention and deletion unit. The manifest must make dependencies explicit so the app never removes a required base while retaining its children.

The first implementation should favor a simple, documented container/repository format that can be independently verified and restored. Compression, deduplication, encryption, and VSS can be layered behind stable interfaces rather than blocking the first usable release.

## Delivery stages

1. **Requirements and repository skeleton:** settle path selection, exclusions, scheduling, cleanup policy, and app shape; create a .NET solution and versioned configuration/manifest types. The current starter includes a CLI source scanner for local availability and unreadable-file reporting.
2. **Safe full backup and restore:** full backup, run report (including OneDrive online-only and locked files), verification, browse/preview, restore elsewhere.
3. **Backup chains:** incremental and differential runs, chain validation, and recovery-point catalog.
4. **Scheduling and retention:** per-PC scheduling, free-space handling, retention, and resilient cleanup based on the manual review.
5. **VSS and integrity scrubbing:** snapshot-based reads and scheduled checksum scrubs.
6. **Reflect interoperability research:** investigate reading `.mrimgx` only if it remains valuable; keep independent of the native format.

## Open decisions for implementation

- Windows UI: WPF or WinUI; select after choosing the target .NET version and checking the VS Code workflow.
- Scope of `%USERPROFILE%\AppData`: all subfolders or selected Local/Roaming/LocalLow roots, and default exclusions for caches/temp data.
- Whether to back up NTFS ACLs, alternate data streams, hard links, and junction targets; initial release should avoid following directory junctions by default to prevent loops or unexpected scope expansion.
- Backup storage layout and chunking granularity; choose after sizing typical datasets and deciding whether deduplication is worth the added complexity.
- Encryption/key recovery requirements for data on the network share.
- Exact retention/free-space cleanup sequencing after the Reflect manual review.
- How long a scan/backup may retry a file that is changing or locked.

## Initial acceptance criteria

- A Full run can be completed to a UNC destination and listed in a catalog.
- The report identifies skipped or incomplete files and names the affected paths, including online-only OneDrive placeholders when detectable.
- A user can preview and restore selected files from a chosen point in time to a different directory.
- A post-write verification failure prevents the run from being marked successful.
- A later Differential or Incremental restore point can be reconstructed with its base and dependencies validated.
- Retention never leaves a catalog entry whose required data has already been deleted.

## Delivery target: December 20, 2026

The goal is a dependable file-backup app ready for real use by December 20, four days before the current Reflect X renewal. The target is a practical first release using the app's own documented format. It will not attempt to write `.mrimgx` files; existing Reflect backups can still be restored with Reflect during the transition.

### Ready-to-use criteria

- Configure selected source roots and exclusions and a per-PC UNC repository.
- Create a complete Full restore point, verify all written content, and report online-only, inaccessible, and changing/locked files clearly.
- Restore selected files from a chosen point in time to a different location by default.
- Support Differential and Incremental restore points without requiring every run to rewrite every file's data.
- Keep restore points recoverable through interrupted runs and retention cleanup; never publish a run as successful before verification completes.
- Provide a clear run history, cancellation, logs, and a tested recovery procedure. VSS can follow after the non-VSS path is dependable.

### Checkpoints

- **Nov 24–29:** settle the native repository/manifest format, configuration model, machine-specific repository layout, and CLI commands.
- **Nov 30–Dec 6:** implement and exercise a Full backup, verification, and restore-to-another-location workflow.
- **Dec 7–13:** implement Differential and Incremental restore points, change detection, and chain/repository validation.
- **Dec 14–17:** add retention/free-space policy, run history/reporting, interruption handling, and scheduled execution.
- **Dec 18–20:** run restore drills against representative data on both PCs, fix data-loss risks, and prepare installation/use instructions. Treat a completed restore drill as the release gate.

The CLI is the delivery path if a polished GUI would put the backup/restore safety gate at risk. A minimal GUI can be added once the same tested core workflow is usable.

### Immediate implementation order

1. Define versioned configuration and complete-snapshot manifest types.
2. Store file contents as immutable SHA-256-addressed objects on the share and publish a run manifest only after verification; each run manifest describes a complete point-in-time tree, while Full/Differential/Incremental describes how it was produced.
3. Implement Full backup and restore to an alternate location, then verify before adding schedule automation or retention deletion.

## Existing Reflect runtime baseline

User-reported current runtimes (exact dataset sizes and machine/network conditions not yet recorded):

- Incremental: about 15 minutes.
- Differential: about 1 hour 40 minutes.
- Full: more than 5 hours.

Use these as comparison points when measuring the replacement on the same PCs and share; they are not performance promises. A run report should distinguish time spent scanning metadata, reading/hashing source content, writing/verifying repository objects, and waiting on the network. The engine should avoid reading and rewriting unchanged file contents when it can safely establish that content is unchanged, and should keep visible progress/cancellation available during long runs.

## Implementation status — November 25, 2026

- Implemented: versioned per-PC configuration, source scanning with elapsed/progress/cancellation, configurable name/path exclusions, and OneDrive availability reporting.
- Implemented: Full, Differential, and Incremental backup modes. Manifests remain complete point-in-time trees; Differential links to its Full base, and Incremental links to the preceding run and Full base.
- Implemented: SHA-256-addressed immutable objects. Every source file is hashed; unchanged content reuses its object. Existing objects are checked before reuse, and new objects are read back and verified before run publication.
- Implemented: whole-run restore to an empty destination, with path containment checks, source/repository overlap guards, chain validation, and per-file length/hash verification.
- Implemented: `verify` and `recover` hold the repository lock. `verify` checks published run manifests, chain links, referenced object paths, lengths, and SHA-256 values. It passed against the USB Full repository and again after Differential on 2026-11-25; the two-run check covered 2 manifests, 35,088 file entries, 13,938 unique objects, and 7,497,402,672 object bytes. Verification after the USB Incremental run remains pending. `recover` reports abandoned staging directories and unreferenced object candidates without deleting or resuming data; this recovery path remains unexercised. An interrupted run is retried as a new run; immutable objects already present are reused after verification.
- Verified: solution builds with .NET 10 (zero warnings/errors). On 2026-11-25, Full, Differential, and Incremental runs completed and verified on `\\circularstore\Users\gerrit\PC-BackupTesting` (Windows Server 2012 R2 / DriveBender), for `OneDrive\Documents\My Projects`: 17,544 files and about 7.31 GiB, with `node_modules`, `.git`, `bin`, and `obj` excluded.
- The test chain linked Incremental -> Differential -> Full, with the Full recorded as the base. Each run's manifest was complete and verified. Restoring the Incremental point to a fresh temporary directory reconstructed all 17,544 files / 7,665,981,071 bytes; the restore engine verified file lengths and hashes, and the drill file's restored SHA-256 matched the live source.
- The drill file changed in all three snapshots; the Incremental edit added trailing whitespace. Other files changed between runs because implementation source files were still being edited inside the selected My Projects source tree. This was a real share/DriveBender/OneDrive path exercise, but not a pristine unchanged-tree dedup benchmark.
- The source scan found 17,544 files, 49 excluded paths, and no online-only files, unavailable files, unreadable files, enumeration errors, or reparse-point skips in this selected subtree. The earlier broader OneDrive scan did report one unreadable file and skipped reparse directories, so those locations were outside this successful focused restore drill.
- During the first restore attempt, chain validation incorrectly rejected the Full base. It failed before writing any destination files; validation was fixed, the solution rebuilt, and the subsequent full restore succeeded.
- A separate smoke test on the empty 2 TB USB drive (`E:`) completed Full, Differential, and Incremental runs on 2026-11-25. Restoring the Incremental point reproduced all three files with matching SHA-256 hashes. The isolated repository remains at `E:\PC-Backup-USB-Repository-Test\GV-DT-USB-DRILL`; the temporary source, config, and restore copy were removed from the workspace. This is a small filesystem-path check, not a large workload or disconnect/power-loss test.
- A Full, Differential, and Incremental backup of the selected 17,544-file / 7.31 GiB `OneDrive\Documents\My Projects` source completed on the USB at `E:\PC-Backup\GV-DT`. The Differential had no path additions or removals and introduced two unique objects for documentation changes (20,193 bytes). The Incremental had no path additions or removals and introduced three objects (36,146 bytes) for changes to two documentation files and `FullBackupEngine.cs`. Post-Incremental repository verification passed across 3 run directories and manifests, 52,632 file entries, 13,941 unique objects, and 7,497,438,818 object bytes checked. Restoring the Incremental point reconstructed all 17,544 files / 7,666,008,031 bytes, with the restore engine validating each file's length and SHA-256.
- On 2026-11-28, an isolated cancellation exercise on `E:\PC-Backup\GV-DT-InterruptTest` stopped a Full run during object copying. Recovery inspection reported one staging directory with a partial 32,505,856-byte object and no manifest, with no unreferenced completed objects. A fresh one-file Full retry completed and verified; repository verification passed for its one manifest, file entry, and object (32 bytes). A follow-up recovery inspection still reported the original staging directory, confirming the tool preserves interrupted work for review and does not automatically resume or delete it. The exercise used orderly Ctrl+C cancellation; it does not establish crash, power-loss, or device-disconnect behavior.
- Added a local append-only JSONL event log at `%LOCALAPPDATA%\HomeFileBackup\Logs\backup-events.jsonl` for failed, cancelled, and recovery-detected interrupted backup attempts. Successful backups are omitted to keep the log focused. Recovery records each interrupted run ID once and continues to leave staging data untouched. Email notification remains a later addition.
- Retention, scheduling, selective restore, automatic run resume, actual crash/power-loss behavior, and USB disconnect behavior remain unvalidated or unimplemented. The recovery command reports artifacts and supports a safe manual retry; it does not prove durability across sudden power loss. Do not rely on this prototype as the only backup; address operational safeguards before relying on it.
