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

## Reparse-point policy

**Decision — November 29, 2026:** preserve supported symbolic links and junctions as link entries in the backup, recording their kind and target without traversing the target by default. This keeps links visible and restorable without expanding scope, duplicating linked data, or creating traversal loops. A restore should recreate the link when the destination supports it and report clearly when it cannot. Relative and absolute targets must be retained as recorded; links whose targets are outside the restored tree may not resolve at an alternate location.

Reparse points cover more than ordinary links. Cloud placeholders, volume mount points, and filter-specific reparse tags need type-aware handling; unknown or unsupported types should remain reported and untraversed. Following a link target can be a separate explicit option with cycle and scope checks. The current scanner still skips directory reparse points; implementing link-entry support remains future work.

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
7. **Windows installer:** package the GUI as an MSI with standard install/uninstall support and publish it alongside the portable release zip.

## Open decisions for implementation

- Windows UI: WPF or WinUI; select after choosing the target .NET version and checking the VS Code workflow.
- Scope of `%USERPROFILE%\AppData`: all subfolders or selected Local/Roaming/LocalLow roots, and default exclusions for caches/temp data.
- Whether to back up NTFS ACLs, alternate data streams, and hard links. The reparse-point policy is set above: preserve supported symbolic links and junctions without following them by default.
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

### Near-term operational follow-ups

- **Implemented — December 9, 2026:** scheduled backup success and failure reports can be sent through the default account in classic Outlook for Windows. New Outlook does not support this COM-based sender; delivery still needs a live check with the configured Outlook profile.
- **Future option:** support scheduled backups while the Windows user is signed out. This requires secure task credential handling and confirming that the account can access the UNC repository without an interactive session. Keep the current signed-in-only behavior as the default until this is implemented and tested.

### Next milestone: source-selection GUI

Before the larger representative-data restore drill, build a small Windows GUI for reviewing and selecting backup source folders. The tested backup engine remains the engine behind the interface; this milestone focuses on making backup scope understandable and editable.

- Browse familiar locations and drives in an expandable folder tree, loading subfolders as they are opened.
- Use checked, unchecked, and partially checked states to show included folders and folders with selected descendants.
- Add selected paths to a separate source list that shows the exact folders to be backed up; allow removing entries and saving the selection to the existing configuration.
- Make hidden locations such as `AppData` discoverable without selecting the whole profile by default.
- Show the effective source list and exclusions for review before a backup. Avoid broad name exclusions such as `bin` when they could hide user data.
- Keep repository selection distinct from source selection, and preserve the existing CLI for diagnostics and scripted use.

The Dec 18–20 representative-data restore drill follows this milestone and remains the release gate. If GUI work threatens that drill, keep the interface minimal and use the CLI for the backup and restore operations.

**Milestone status — November 28, 2026:** implemented as a small WPF configuration editor. It browses Quick access locations and available drives, loads folder children on demand, displays exact source paths and exclusions, supports nested folder selection through source roots plus path exclusions, and saves back to the existing versioned configuration. The backup engine and repository format are unchanged. The solution build is the current compile check; interactive use against representative selections remains part of the larger restore drill.

**Progress update — December 6, 2026:** the WPF GUI now has Overview, Sources, History, and Settings tabs. Overview starts Full, Differential, and Incremental runs with background progress and cancellation; History lists all published runs, shows issue details, and reads failed/cancelled/interrupted events from the local event log. Settings exposes the existing CLI schedule installer/remover and local start time. New manifests record `StartedUtc` separately from `CreatedUtc` so existing run ordering and schedule calculations keep their original meaning. Sources states the current reparse-point behavior: directory reparse points are reported and not followed; following them is not implemented. ACL preservation and single-file/Direct I/O benchmarking remain future items. The existing backup engine remains responsible for repository operations. Compile with `dotnet build HomeFileBackup.sln`.

**Progress update — November 29, 2026:** the GUI was used to prepare a broader source selection, and a Full run completed to `\\CIRCULARSTORE\ClientFileBackups\GV-DT`: run `20261129-194724-42256b148cb34b6683b75a0c1a6a9515`, 97,958 file entries, `Verified: true`, `Complete: false`, with one unreadable transient file under `.git\refs\codex\turn-diffs\checkpoints`. The user believes the file disappeared because the backup GUI was opened during the run and chose not to repeat the >2-hour Full. Use this run as the next restore-drill candidate and record that known omission; do not schedule another Full just to clear it.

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
- Implemented: verified full-run and selected file/folder restores from the GUI to a chosen destination. Matching files are protected by default; an explicit overwrite option replaces only selected matching files. Path containment, source/repository overlap checks, chain validation, and per-file length/hash verification remain in force.
- Implemented and exercised: `verify` and `recover` hold the repository lock. `verify` checks published run manifests, chain links, referenced object paths, lengths, and SHA-256 values. On 2026-11-28, verification passed across all three USB runs: 52,632 file entries, 13,941 unique objects, and 7,497,438,818 object bytes checked. An isolated cancellation and recovery exercise on 2026-11-28 found the interrupted staging data, confirmed it was left untouched, and verified a fresh retry. This covers orderly cancellation and recovery inspection; it does not establish crash, power-loss, or device-disconnect behavior. Immutable objects already present are reused after verification.
- Verified: solution builds with .NET 10 (zero warnings/errors). On 2026-11-25, Full, Differential, and Incremental runs completed and verified on `\\circularstore\Users\gerrit\PC-BackupTesting` (Windows Server 2012 R2 / DriveBender), for `OneDrive\Documents\My Projects`: 17,544 files and about 7.31 GiB, with `node_modules`, `.git`, `bin`, and `obj` excluded.
- The test chain linked Incremental -> Differential -> Full, with the Full recorded as the base. Each run's manifest was complete and verified. Restoring the Incremental point to a fresh temporary directory reconstructed all 17,544 files / 7,665,981,071 bytes; the restore engine verified file lengths and hashes, and the drill file's restored SHA-256 matched the live source.
- The drill file changed in all three snapshots; the Incremental edit added trailing whitespace. Other files changed between runs because implementation source files were still being edited inside the selected My Projects source tree. This was a real share/DriveBender/OneDrive path exercise, but not a pristine unchanged-tree dedup benchmark.
- The source scan found 17,544 files, 49 excluded paths, and no online-only files, unavailable files, unreadable files, enumeration errors, or reparse-point skips in this selected subtree. The earlier broader OneDrive scan did report one unreadable file and skipped reparse directories, so those locations were outside this successful focused restore drill.
- During the first restore attempt, chain validation incorrectly rejected the Full base. It failed before writing any destination files; validation was fixed, the solution rebuilt, and the subsequent full restore succeeded.
- A separate smoke test on the empty 2 TB USB drive (`E:`) completed Full, Differential, and Incremental runs on 2026-11-25. Restoring the Incremental point reproduced all three files with matching SHA-256 hashes. The isolated repository remains at `E:\PC-Backup-USB-Repository-Test\GV-DT-USB-DRILL`; the temporary source, config, and restore copy were removed from the workspace. This is a small filesystem-path check, not a large workload or disconnect/power-loss test.
- A Full, Differential, and Incremental backup of the selected 17,544-file / 7.31 GiB `OneDrive\Documents\My Projects` source completed on the USB at `E:\PC-Backup\GV-DT`. The Differential had no path additions or removals and introduced two unique objects for documentation changes (20,193 bytes). The Incremental had no path additions or removals and introduced three objects (36,146 bytes) for changes to two documentation files and `FullBackupEngine.cs`. Post-Incremental repository verification passed across 3 run directories and manifests, 52,632 file entries, 13,941 unique objects, and 7,497,438,818 object bytes checked. Restoring the Incremental point reconstructed all 17,544 files / 7,666,008,031 bytes, with the restore engine validating each file's length and SHA-256.
- On 2026-11-28, an isolated cancellation exercise on `E:\PC-Backup\GV-DT-InterruptTest` stopped a Full run during object copying. Recovery inspection reported one staging directory with a partial 32,505,856-byte object and no manifest, with no unreferenced completed objects. A fresh one-file Full retry completed and verified; repository verification passed for its one manifest, file entry, and object (32 bytes). A follow-up recovery inspection still reported the original staging directory, confirming the tool preserves interrupted work for review and does not automatically resume or delete it. The exercise used orderly Ctrl+C cancellation; it does not establish crash, power-loss, or device-disconnect behavior.
- Added a local append-only JSONL event log at `%LOCALAPPDATA%\HomeFileBackup\Logs\backup-events.jsonl` for failed, cancelled, and recovery-detected interrupted backup attempts. Successful backups are omitted to keep the log focused. Recovery records each interrupted run ID once and continues to leave staging data untouched.
- **Progress update — December 9, 2026:** scheduled CLI runs can optionally email verified, complete success reports or failure/incomplete reports through the default account in classic Outlook for Windows. Settings supports recipient and subject fields, enabling/disabling reports, and a test message. This avoids a separate Microsoft app registration; New Outlook does not support this COM-based send path. Mail delivery errors do not change the backup result. Delivery still needs a live test through the configured Outlook profile.
- **Progress update — December 9, 2026:** the GUI History tab can open a verified run for full or selected file/folder restore. The user chooses the destination and whether matching files may be overwritten; unrelated files remain untouched. Incomplete runs show a warning. Configured source roots and the repository are blocked as destinations. Interactive restore testing remains outstanding.
- **Progress update — December 2, 2026:** the CLI run summary and `list` history now compare each Differential or Incremental manifest with its parent and show added, removed, content-changed, and unchanged path counts. Incomplete runs label removal counts as potentially including omitted files. The run history includes completion/verification state, parent ID, stored-file count, and source issue count.
- **Progress update — December 2, 2026:** added a locked, read-only `retention-preview` command. It applies the target of keeping the two newest verified, complete Full sets, includes each set's dependent runs, reports repository-volume free space, and lists runs that cannot be assigned to such a Full set so they remain protected. Logical file bytes are labeled separately from reclaimable bytes because objects are shared across snapshots. No retention deletion or low-space threshold is implemented yet.
- **Progress update — December 2, 2026:** added schedule preview/run commands and opt-in Windows Task Scheduler install/remove commands. The planner selects a monthly Full, a due weekly Differential (with catch-up), or a daily Incremental using verified, complete run history. The installer creates a daily task plus a sign-in catch-up task under the current user. This has not yet been exercised through Task Scheduler.
- **Progress update — December 18, 2026:** Automatic retention deletion and configurable low-space thresholds are implemented but still need a dedicated retention safety exercise. VSS snapshots, automatic run resume, actual crash/power-loss behavior, and USB disconnect behavior remain unvalidated or unimplemented. Selective restore is implemented in the GUI but still needs an interactive restore drill. The recovery command reports artifacts and supports a safe manual retry; it does not prove durability across sudden power loss. Do not rely on this prototype as the only backup; address operational safeguards before relying on it.
