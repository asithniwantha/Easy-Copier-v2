# Easy-Copier v2 — Improvement Plan (Cycle 2)

Step-by-step execution plan derived from the Cycle 2 deep codebase audit (post-PR #12 / `54063e6`). Work through the phases in order. Tick each box as it is completed.

## How to run this plan

For **every step**:

1. Create (or stay on) the phase branch (`fix/<topic>`, `perf/<topic>`, `feature/<topic>`, `chore/<topic>`). Never commit to `main`.
2. Write or extend a failing test first where the step is testable headlessly (`EasyCopier.Tests`).
3. Implement the smallest change that satisfies the step's **Done when** criteria.
4. Run the verification gate:
   ```powershell
   dotnet clean Easy-Copier-v2.slnx
   dotnet build Easy-Copier-v2.slnx -p:Platform=x64
   dotnet test Easy-Copier-v2.slnx --no-build -p:Platform=x64
   ```
5. Fix all warnings/errors (including `WMC1506`, `MVVMTK0045`), then commit with a conventional message like `fix(transfer): <summary>`.
6. Tick the checkbox in this file.

Architecture rules still apply: file-scoped `EasyCopier.*` namespaces, strict slice independence, Rule of Three for `Shared/`, plain DI, partial `[ObservableProperty]`, `git mv` for moves.

Suggested prompt per step: *"Implement Step X.Y from IMPROVEMENT_PLAN.md."*

---

## Completed Cycle 1 Summary (Phases 1–7)

All 7 phases (52 steps) of Cycle 1 were completed and merged in PR #12 (`54063e6`), establishing a clean baseline (0 build warnings, 223 passing headless tests).

| Phase | Theme | Key Outcomes | Status |
| :-- | :-- | :-- | :-- |
| 1 | Transfer data safety & queue correctness | Transfer test harness, locked queue state machine, resilient workers, `Cancelled` history outcome, temp-file Replace, Merge verification, drive-removal handling | ☑ |
| 2 | User-protection guards | Active-transfer exit prompt, safe Velopack update flow, Format Drive guard, single-instance activation, visible unhandled-error dialog, safer deletion & quoted Explorer args | ☑ |
| 3 | Persistence & reliability | Atomic `appsettings.json` writes with `.bak`, SQLite WAL + `user_version` migrations + UTC timestamps, serialized enqueue, WMI-cached drive discovery, cluster/FAT32 space validation, Release log levels | ☑ |
| 4 | Performance | SQL `GROUP BY` history queries & lazy `SubFilesJson`, single-pass source enumeration, parallel chunked verification, aggregate batch progress/ETA, incremental library scan, mtime/size thumbnail keys | ☑ |
| 5 | Architecture & product | `%AppData%\EasyCopier\metadata\<hash>` storage, throttled metadata fetching + negative cache, SQLite queue persistence, accessibility pass, Rufus resolution & CSV formula guard, preflight/dry-run/profiles/PDF-XLSX export | ☑ |
| 6 | Build, tests, release | `<ProjectReference>` test project (removed ~80 linked files), expanded unit tests, `Directory.Packages.props` / `Directory.Build.props`, git-tag versioning, CI test gate | ☑ |
| 7 | UI / UX improvements | Keyboard-accessible cards & shortcuts, `AutomationProperties`, touch targets, High Contrast & typography, unified `LibraryToolbar` & responsive Action Center, queue/completion/notification polish, configurable currency, Details flyouts, Settings/History/SmartAdder polish, initial `Resources.resw` | ☑ |

---

## Phase 1 — P0 Data Safety, Queue Correctness & Crash Fixes

Branch: `fix/cycle2-p0-safety`

- [x] **1.1 Two-phase atomic Replace swap + `.ec-tmp`/`.ec-old` recovery**
  - **Files:** `Easy-Copier-v2/Features/TransferQueue/TransferBatchProcessor.cs` (`ReplaceExisting`, L516–570)
  - **Problem / Evidence:** After copying to `<name>.ec-tmp` and verifying, `ReplaceExisting` deletes `destPath` *before* moving `<name>.ec-tmp` to `destPath`. A crash, power loss, drive yank, or AV lock between delete and rename permanently loses the original with no automatic recovery or orphan cleanup.
  - **Change:** Implement a two-phase swap: rename `destPath` → `<name>.ec-old`, rename `<name>.ec-tmp` → `destPath`, then delete `<name>.ec-old` (rolling back `<name>.ec-old` → `destPath` if the second rename fails). Add startup/drive-connect detection or cleanup for leftover `.ec-tmp`/`.ec-old` markers.
  - **Tests:** Extend `TransferBatchProcessorTests` with a fault-injecting rename/delete seam verifying rollback preserves `destPath` when the swap fails at any step.
  - **Done when:** A simulated failure at every swap step leaves either the intact original or the verified replacement at `destPath` with zero silent data loss.

- [x] **1.2 Queue `RunGeneration` token for Cancel→Retry stale-dequeue guard**
  - **Files:** `Easy-Copier-v2/Features/TransferQueue/TransferQueueService.cs` (L149, L248–259, L309–328), `Easy-Copier-v2/Features/TransferQueue/Models/TransferQueueItem.cs` (L341–354, L431–470)
  - **Problem / Evidence:** Cancelling a `Queued` item leaves its entry in `_channel`/`_driveChannels`; clicking Retry resets `Status = Queued` with a fresh CTS and enqueues it a second time. When the stale first entry is dequeued, `TryBeginRun()` succeeds and executes the item twice.
  - **Change:** Add a monotonic `long RunGeneration` to `TransferQueueItem` (incremented in `TryResetForRetry`), enqueue `(TransferQueueItem Item, long Generation)` in `_channel`/`_driveChannels`, and require `TryBeginRun(long expectedGeneration)` to reject stale dequeues.
  - **Tests:** Add a test in `TransferQueueStateTests` that enqueues an item behind a blocker, cancels it, retries it, and asserts `IFileTransferService` is invoked exactly once.
  - **Done when:** Stale channel entries from Cancel→Retry cycles are skipped deterministically with zero duplicate executions.

- [x] **1.3 `DuplicateManagerViewModel` UI-thread marshalling & partial-failure handling**
  - **Files:** `Easy-Copier-v2/Features/Library/Duplicates/DuplicateManagerViewModel.cs` (L303–311, L393–460), `Easy-Copier-v2/Features/Library/Duplicates/SafeDeletionService.cs` (L69–141), `Easy-Copier-v2/Features/Library/Models/LibraryModels.cs` (L100–104)
  - **Problem / Evidence:** `DeleteSelectedAsync` and `ScanDuplicatesAsync` use `.ConfigureAwait(false)` and then mutate `[ObservableProperty]` fields off the UI thread (risking `RPC_E_WRONG_THREAD` `COMException`). Additionally, `DeleteSelectedAsync` removes all targeted entries from `DuplicateGroups` even when `result.FailedCount > 0`, hiding locked/failed items and never surfacing `result.Errors`.
  - **Change:** Marshal all `DuplicateManagerViewModel` property writes via `_dispatcherService.TryEnqueue(...)` (or remove `ConfigureAwait(false)` on UI-thread commands); add `IReadOnlyList<string> SucceededPaths` to `SafeDeletionResult`, remove only succeeded paths from `DuplicateGroups`, and surface partial-failure errors in an `InfoBar`.
  - **Tests:** Unit test `DuplicateManagerViewModel.DeleteSelectedAsync` with a fake `ISafeDeletionService` returning 1 succeeded + 1 failed path, verifying the failed entry remains in `DuplicateGroups`, errors are exposed, and `IDispatcherService` is used on error/cancel paths.
  - **Done when:** Partial failures leave failed items visible with error details, and zero `PropertyChanged` calls occur off the dispatcher thread.

- [x] **1.4 Fix blank cover images on startup in `LibraryCardControl`**
  - **Files:** `Easy-Copier-v2/Features/Shell/Contracts/LibraryCardControl.xaml` (L76–96), `Easy-Copier-v2/Features/Shell/Contracts/LibraryCardControl.xaml.cs` (L80–101, L142–150)
  - **Problem / Evidence:** On app launch from `library_cache.json`, most/all cards render blank gray `CoverSkeleton` rectangles until the user presses **Scan Library**. `DataContextChanged` assigns `Entry = entry;` *before* unconditionally setting `CoverImage.Opacity = 0.0; CoverSkeleton.Opacity = 1.0;`. When WinUI 3 re-fires `DataContextChanged` during `GridView` container realization/layout with the same `GameEntry` or `CoverImagePath`, `Entry = entry` is a no-op so `{x:Bind}` never reloads `CoverImage.Source` and `CoverImage_ImageOpened` never fires again—leaving `CoverImage` stuck at `Opacity="0"` behind `CoverSkeleton`. Resetting opacity after setting `Entry` also races with synchronous cached image opens, and missing `ImageFailed` / null-`Source` handling leaves `CoverSkeleton` stuck on broken or stale cached paths.
  - **Change:** Guard `DataContextChanged` against redundant fires for the same `Entry`/`CoverImagePath`; reset `CoverImage.Opacity = 0.0` and `CoverSkeleton.Opacity = 1.0` *only before* `Entry` changes to a different `CoverImagePath`; reveal `CoverImage` immediately if `CoverImage.Source` is an already-decoded `BitmapImage` (`PixelWidth > 0`); handle `ImageFailed` and `CoverImage.Source is null` by hiding `CoverSkeleton` and showing the fallback `FontIcon`.
  - **Tests & Manual check:** Test pure cover-visibility state transitions headlessly in `EasyCopier.Tests` (same-entry re-fire preserves loaded state, changed path resets to loading, missing/failed image falls back to icon). Manual check: cold-launch repeatedly with an existing `library_cache.json` and confirm covers render immediately without clicking **Scan Library**, and verify container recycling and missing/corrupt covers.
  - **Done when:** Cold-launching from `library_cache.json` displays all cover images reliably without a manual rescan, container recycling never leaves blank skeletons, and missing/failed covers show the fallback icon.

---

## Phase 2 — P1 Reliability, Interop, Library & UI Bug Fixes

Branch: `fix/cycle2-p1-reliability`

- [x] **2.1 Serialize SQLite queue persistence + preserve disconnected-drive batches & `VerificationModeOverride`**
  - **Files:** `Easy-Copier-v2/Features/TransferQueue/TransferQueueService.cs` (L146, L206, L254, L367, L491–529), `Easy-Copier-v2/Features/TransferQueue/TransferQueueViewModel.cs` (L270–310), `Easy-Copier-v2/Features/TransferQueue/TransferQueuePersistenceService.cs` (L50–60, L78–108)
  - **Problem / Evidence:** `PersistPendingItemSafely` and `RemovePendingItemSafely` fire independent `Task.Run` calls that can reorder (leaving ghost rows in `PendingTransferQueue`). `OfferResumePreviousQueueAsync` calls `ClearAllAsync()` before checking `AvailableDrives`, permanently discarding batches for unplugged drives, and `PendingTransferQueue` omits `VerificationModeOverride`.
  - **Change:** Serialize Save/Remove calls per `TransferQueueService` via a single-reader `Channel<Func<Task>>` (or `SemaphoreSlim`). Remove only resumed/discarded rows via `RemovePendingItemAsync`, keeping disconnected-drive rows persisted, and add a nullable `VerificationModeOverride` column to `PendingTransferQueue`.
  - **Tests:** Add tests in `TransferQueuePersistenceTests` and `TransferQueueViewModelAndServiceTests` verifying rapid `Enqueue` → `CancelItem` leaves 0 rows, disconnected batches survive resume, and `VerificationModeOverride` round-trips.
  - **Done when:** Save/Remove operations never reorder, disconnected batches survive resume, and `VerificationModeOverride` is preserved across restarts.

- [x] **2.2 Fix `TransferQueueItem` `PropertyChanged`-under-lock & await UI `FinishRun`**
  - **Files:** `Easy-Copier-v2/Features/TransferQueue/Models/TransferQueueItem.cs` (L286–306, L318–338, L344–353, L387–400, L435–466), `Easy-Copier-v2/Features/TransferQueue/TransferQueueService.cs` (L370–396)
  - **Problem / Evidence:** Mutating `[ObservableProperty]` inside `lock (_stateLock)` fires `PropertyChanged` while holding the lock (lock-order inversion risk). `ProcessItemAsync` calls `PublishBatchCompleted` before `FinishRun` and uses fire-and-forget `RunOnUiThread`, letting the next queued item start before the previous item's UI completion settles.
  - **Change:** Compute state transitions under `_stateLock` and raise property updates/notifications outside the lock; `await RunOnUiThreadAsync` for `FinishRun` in `ProcessItemAsync` before returning.
  - **Tests:** Add a stress test in `TransferQueueStateTests` with concurrent `PropertyChanged` listeners calling `Cancel()`/`GetReservedBytes()` and asserting sequential `FinishRun` completion before the next item starts.
  - **Done when:** No `PropertyChanged` event fires while holding `_stateLock` and `ProcessItemAsync` awaits UI finalization.

- [x] **2.3 Harden `ShellCopyEngine` (`FOF_NOERRORUI | FOF_NOCONFIRMATION`, `SetOwnerWindow`, >260-char managed fallback)**
  - **Files:** `Easy-Copier-v2/Features/TransferQueue/ShellCopyEngine.cs` (L46, L91–107), `Easy-Copier-v2/Features/TransferQueue/TransferBatchProcessor.cs`
  - **Problem / Evidence:** `TryCopy` sets `FOF_NOCONFIRMMKDIR | FOFX_SHOWELEVATIONPROMPT` without `FOF_NOERRORUI | FOF_NOCONFIRMATION` and never calls `SetOwnerWindow`, allowing native Win32 error dialogs to hang the STA worker thread indefinitely. `SHCreateItemFromParsingName` also fails on paths >260 chars.
  - **Change:** Add `FOF_NOERRORUI | FOF_NOCONFIRMATION` (and `SetOwnerWindow` when elevation is needed), and automatically route paths ≥260 chars to the managed `FileStream` copy path in `TransferBatchProcessor`.
  - **Tests:** Unit test in `TransferBatchProcessorTests` verifying paths ≥260 chars bypass `IShellCopyEngine` and copy via the managed path.
  - **Done when:** Shell operations never hang on modal native error dialogs and >260-char paths copy reliably.

- [x] **2.4 Dispose WMI objects + cache/P-Invoke cluster size + per-connection SQLite `synchronous=NORMAL` & shutdown WAL checkpoint**
  - **Files:** `Easy-Copier-v2/Features/TransferQueue/DriveDiscoveryService.cs` (L330–356, L382–386), `Easy-Copier-v2/Features/TransferQueue/DriveValidationService.cs` (L491–503), `Easy-Copier-v2/Shared/Persistence/SqliteConnectionFactory.cs` (L67–79), `Easy-Copier-v2/App.xaml.cs`
  - **Problem / Evidence:** `ManagementObjectCollection` and `ManagementObject` instances from WMI queries are never disposed, and `ResolveClusterSize` runs an uncached WMI `Win32_Volume` query on every validation. In `SqliteConnectionFactory`, `PRAGMA synchronous = NORMAL` is per-connection in SQLite but gated behind `_walConfigured`, so subsequent connections fall back to `FULL`, and no `PRAGMA wal_checkpoint(TRUNCATE)` runs on shutdown.
  - **Change:** Wrap all `ManagementObjectCollection` and `ManagementObject` instances in `using`; replace `ResolveClusterSize`'s WMI query with a fast `GetDiskFreeSpaceW` P/Invoke (or per-drive cache); move `PRAGMA synchronous = NORMAL;` into the per-connection setup command and call `CheckpointWal()` during `App.DisposeServices()`.
  - **Tests:** Unit test `DriveValidationService` cluster-size caching/fallback via injectable resolver; add a `SqliteConnectionFactoryTests` test opening two connections to a temp file DB and asserting `PRAGMA synchronous` returns `1` (`NORMAL`) on both.
  - **Done when:** Zero undisposed WMI objects remain, validation avoids per-call WMI queries, every SQLite connection uses `synchronous = NORMAL`, and clean shutdown checkpoints the WAL.

- [x] **2.5 Serialize `DialogService` (`SemaphoreSlim`) + fix `NativeWindowHelper.EnableDynamicResizing` leak**
  - **Files:** `Easy-Copier-v2/Shared/Platform/DialogService.cs` (L22–98), `Easy-Copier-v2/Shared/Interop/NativeWindowHelper.cs` (L187–208)
  - **Problem / Evidence:** Concurrent `Show*DialogAsync` calls violate WinUI 3's single-`ContentDialog` rule and throw `COMException`. `NativeWindowHelper.EnableDynamicResizing` attaches a `SizeChanged` lambda capturing `Window` without unsubscribing on `window.Closed`.
  - **Change:** Serialize `ContentDialog.ShowAsync()` in `DialogService` with a `SemaphoreSlim(1, 1)` (or testable `DialogGate`) and unsubscribe `SizeChanged` in `EnableDynamicResizing` on `window.Closed`.
  - **Tests:** Unit test the serialization gate verifying concurrent dialog requests queue cleanly without overlap.
  - **Done when:** Concurrent dialog requests never throw `COMException` and `EnableDynamicResizing` detaches cleanly on close.

- [x] **2.6 Fix `_folderStatsCache` stale sizes on nested edits + cancel validation on manual scan + stop `LastScanTime` clobbering `AppSettings`**
  - **Files:** `Easy-Copier-v2/Features/Library/Scanning/GameScannerService.cs` (L574–580), `Easy-Copier-v2/Features/Library/Scanning/LibraryCacheService.cs` (L334–355, L435–439), `Easy-Copier-v2/Features/Library/LibraryCatalogService.cs` (L248–267, L287–365, L390–398, L418–589)
  - **Problem / Evidence:** `GetFolderStatsAsync` validates cache hits using only root `dirInfo.LastWriteTimeUtc`, which does not change on nested or in-place file edits — causing `RefreshChangedItemsAsync` and manual rescans to re-persist stale `TotalBytes`/`HasLargeFiles`. `ScanLibraryAsync` does not cancel `_validationCancellationTokenSource` (racing on collections/cache), and both `ScanLibraryAsync` and `RefreshChangedItemsAsync` save a stale pre-scan `AppSettings` instance just to update `LastScanTime`.
  - **Change:** Add a `bool bypassStatsCache` (or `InvalidateStatsCache`) parameter on `IGameScannerService`/`ILibraryScannerService` for changed items and manual rescans, and key folder stats on top-level fingerprint (`entryCount + maxTopLevelMtime + topLevelBytes`). Cancel `_validationCancellationTokenSource` at the start of `ScanLibraryAsync` (and vice versa), and reload fresh `AppSettings` immediately before updating `LastScanTime`.
  - **Tests:** Test nested file edits updating `TotalBytes`/`HasLargeFiles` on both incremental refresh and manual rescan; test overlapping `InitializeAsync` + `ScanLibraryAsync` cancellation and preservation of mid-scan settings edits.
  - **Done when:** Nested/in-place edits update sizes reliably, manual scans cancel in-flight validation, and `LastScanTime` updates never revert concurrent settings edits.

- [x] **2.7 Fix `ParseSteamRequirements` HTML/JSON parsing + scope `SelectedCategory` to Games + single-file `VideoDetailsViewModel`**
  - **Files:** `Easy-Copier-v2/Features/Library/Metadata/GameInfoDownloadService.Requirements.cs` (L44–122), `Easy-Copier-v2/Features/Library/LibraryCatalogService.cs` (L84–88, L126–158, L218–222, L794–809), `Easy-Copier-v2/Features/Library/Tabs/TvAndFilmsTabViewModel.cs` (L68, L101), `Easy-Copier-v2/Features/Library/Details/VideoDetailsViewModel.cs` (L177–195)
  - **Problem / Evidence:** (a) `ParseSteamRequirements` strips `<br>`/`<li>` to `""` (collapsing specs into `CPU`), lets `DirectX` overwrite `GPU` and `Storage: 70 GB` overwrite `RAM`, and throws on `"pc_requirements": []`. (b) Shared `SelectedCategory` leaks Games genre filtering into Apps and TvAndFilms. (c) `VideoDetailsViewModel.LoadFiles` checks `DirectoryExists` and shows `"Folder not found"` for every single-file video.
  - **Change:** Guard `pcReqs.ValueKind == JsonValueKind.Object`, convert `<br>`/`</li>`/`</p>` to `\n` + `WebUtility.HtmlDecode` before stripping tags, and parse explicit key prefixes with `TryAdd`. Scope `SelectedCategory` strictly to Games (`GamesSelectedCategory`) and remove it from `ApplyAppsFilter`/`ApplyTvAndFilmsFilter`. Support single-file paths (`FileExists`) in `VideoDetailsViewModel.LoadFiles`.
  - **Tests:** Unit tests with verbatim Steam HTML/JSON fixtures (including `"pc_requirements": []`); `LibraryCatalogService` test verifying Games category filter never hides Apps or TvAndFilms; `VideoDetailsViewModel` test with a single-file `GameEntry`.
  - **Done when:** Real Steam payloads parse cleanly, Games category filter is isolated, and single-file videos display file info in Details.

- [x] **2.8 Fix `ThumbnailService` COM RCW leak, `SIIGBF_THUMBNAILONLY`, atomic cache writes, and `DuplicateManagerWindow` CTS leak + cross-category/repack grouping**
  - **Files:** `Easy-Copier-v2/Features/Library/Scanning/ThumbnailService.cs` (L45–166), `Easy-Copier-v2/Features/Library/Duplicates/DuplicateManagerWindow.xaml.cs` (L30), `Easy-Copier-v2/Features/Library/Duplicates/DuplicateManagerViewModel.cs` (L609–613), `Easy-Copier-v2/Features/Library/Scanning/LibraryScannerService.cs` (L123–142)
  - **Problem / Evidence:** (a) `ThumbnailService` never releases `IShellItem` COM RCWs, omits `SIIGBF_THUMBNAILONLY` (caching generic VLC/WMP icons instead of falling back to WinRT/FFmpeg), writes `.jpg` non-atomically without per-key deduplication, and leaves `memoryStream.Position` at EOF after `GetVideoThumbnail` (plus fails on <5s clips). (b) `DuplicateManagerWindow.Closed` never calls `ViewModel.Dispose()` and `Dispose()` doesn't cancel `_scanCts`; `GetDuplicateGroupsAsync` groups across all 4 categories by raw `Name` (colliding movie `"Avatar"` with game `"Avatar"` while missing FitGirl/DODI repacks).
  - **Change:** Release `shellItem` in `finally`; add `SIIGBF_THUMBNAILONLY`; write thumbnails to `.tmp` + atomic `File.Move` with per-key deduplication; rewind `memoryStream.Position = 0` and fall back to `0f` for short clips. Cancel + dispose `_scanCts` on `DuplicateManagerWindow.Closed`; group duplicates by `(Category, NormalizedTitle)` using `GameTitleSanitizer.CleanTitle` for Games and reuse `ILibraryCatalogService` snapshot when loaded.
  - **Tests:** Test atomic thumbnail write/dedup/short-clip fallback; unit test `GetDuplicateGroupsAsync` verifying cross-category items don't collide and repack variants are grouped.
  - **Done when:** Zero Shell RCW leaks, unsupported codecs fall back cleanly, no partial `.jpg` cache files occur, closing `DuplicateManagerWindow` cancels scans, and duplicate grouping is category-safe and repack-aware.

- [x] **2.9 Fix UI bugs: `FlyoutService` `Border` context menu no-op, `MainPage` completion `InfoBar` visibility/drive target, `SettingsWindow` unsaved-changes guard, `PdfReportWriter` currency/EnablePricing**
  - **Files:** `Easy-Copier-v2/Features/Shell/Contracts/FlyoutService.cs` (L25–31), `Easy-Copier-v2/Features/Shell/MainPage.xaml` (L106–120), `Easy-Copier-v2/Features/Shell/ShellViewModel.cs` (L594–642, L780–798), `Easy-Copier-v2/Features/Settings/SettingsWindow.xaml(.cs)` (L17–19, L118–124), `Easy-Copier-v2/Features/History/PdfReportWriter.cs` (L101, L218, L283–286), `Easy-Copier-v2/Features/History/ReportService.cs` (L86–104)
  - **Problem / Evidence:** (a) `FlyoutService.HandleOpenFolderClick` checks `sender is Button`, so right-click/`Shift+F10` from `Border` silently no-ops. (b) `MainPage.xaml` gates the completion `InfoBar` action panel on `NotificationCanOpenDrive` instead of `NotificationHasActions`, and `OnTransferBatchCompleted` uses `SelectedDrive` instead of the completed batch's `TargetDriveLetter` and hardcodes `canViewHistory: true`. (c) `SettingsWindow` closes on `Esc`/`X` without prompting when `HasUnsavedChanges` is true. (d) `PdfReportWriter` hardcodes `"Rs "` and ignores `EnablePricing`.
  - **Change:** Accept `FrameworkElement { DataContext: GameEntry }` (or `GameEntry` overload) in `FlyoutService`; add `NotificationHasActions` and unify completion banner handling around `TransferBatchCompletedMessage`; hook `AppWindow.Closing` and `Esc` in `SettingsWindow` to prompt Save/Discard/Cancel; pass currency symbol and `EnablePricing` into `PdfReportWriter`.
  - **Tests & Manual check:** Headless tests for `FlyoutService`, `ShellViewModel` (`NotificationHasActions` + accurate `TargetDriveLetter`), and `PdfReportWriter` (custom currency + `EnablePricing = false`). Manual check: `Shift+F10` → Open folder, `SettingsWindow` Esc/X prompt.
  - **Done when:** All 4 UI bugs are fixed and verified by unit tests and manual checks.

- [x] **2.10 Fix `release.yml` code signing (`HAS_SIGN_CERT` job-level env + `vpk --signParams`) and Velopack delta updates (`vpk download github`, pinned `vpk`, `SHA256SUMS.txt`)**
  - **Files:** `.github/workflows/release.yml` (L49–113)
  - **Problem / Evidence:** `sign_prep` checks `if: env.HAS_SIGN_CERT == 'true'` while defining `HAS_SIGN_CERT` in that same step's `env:` (always evaluates to `""`, permanently skipping signing), and doesn't pass `--signParams` to `vpk pack` (leaving `.dll` and `Update.exe` unsigned). `vpk pack` also runs without `vpk download github`, breaking `*-delta.nupkg` updates and overwriting `releases.win.json`; `vpk` is unpinned and `SHA256SUMS.txt` is omitted.
  - **Change:** Move `HAS_SIGN_CERT` to job-level `env:`; pass `--signParams` to `vpk pack`; pin `vpk` tool version; run `vpk download github` before `vpk pack` (allowing non-zero on first release); upload `Releases/*-delta.nupkg` and `SHA256SUMS.txt` in `softprops/action-gh-release`.
  - **Done when:** Workflow YAML is valid, signing runs when `WINDOWS_SIGN_CERT_BASE64` is set, and tagged releases generate `*-delta.nupkg`, preserve `releases.win.json` history, and attach `SHA256SUMS.txt`.

---

## Phase 3 — P2 Performance, Scalability & Bundle Slimdown

Branch: `perf/cycle2-p2-perf`

- [x] **3.1 Smooth sub-file verification progress inside folders**
  - **Files:** `Easy-Copier-v2/Features/TransferQueue/VerificationService.cs` (L285), `Easy-Copier-v2/Features/TransferQueue/TransferBatchProcessor.cs` (L886–904, L923–933)
  - **Problem / Evidence:** `VerifyWorkListAsync` passes `progress: null` to `CompareFilesInParallelAsync`, so verifying a 50 GB archive inside a folder stalls at 0% for minutes until the file finishes.
  - **Change:** Pass a sub-file `IProgress<double>` scaled by `size / totalBytes` into `CompareFilesInParallelAsync` (throttled to ~150 ms) so large-file verification updates smoothly.
  - **Tests:** Add a test in `DriveValidationAndVerificationTests` verifying intermediate progress callbacks fire during multi-chunk file verification inside a directory.
  - **Done when:** Verification progress advances continuously for large files inside directories.

- [x] **3.2 Parallel root-file scanning, nested TV `Season *` thumbnails, async `GameDetailsViewModel`, and `OsImagesTabViewModel` scan cancellation + nested `.iso`/`.img` + details actions**
  - **Files:** `Easy-Copier-v2/Features/Library/Scanning/GameScannerService.cs` (L160–175, L515), `Easy-Copier-v2/Features/Library/Details/GameDetailsViewModel.cs` (L165–235), `Easy-Copier-v2/Features/OsImageLauncher/OsImagesTabViewModel.cs` (L118–159, L193–200, L262), `Easy-Copier-v2/Features/OsImageLauncher/OsImageDetailsViewModel.cs` (L111–128)
  - **Problem / Evidence:** Root files scan 1-by-1 sequentially (blocking flat movie folders for minutes), TV `Season *` subfolders miss thumbnails, `GameDetailsViewModel.LoadFolderContentsAsync` enumerates synchronously on the UI thread with unbounded `Task.Run`, and `OsImagesTabViewModel` lacks CTS cancellation, misses nested `.iso`/`.img` files, and lacks Rufus/Queue actions in details.
  - **Change:** Parallelize root-file scanning with `Parallel.ForEachAsync` (and decouple thumbnail hydration); allow 1-level nested `Season *` video lookup; make `GameDetailsViewModel.LoadFolderContentsAsync` async with bounded parallelism (`SemaphoreSlim(4)`) and cancellation; add `CancelAndReplaceTokenSource` + nested `.iso`/`.img` discovery in `OsImagesTabViewModel` and `OpenInRufusCommand`/`AddToQueueCommand` in `OsImageDetailsViewModel`.
  - **Tests:** Test parallel root-file scan + `Season 1` thumbnail discovery, `GameDetailsViewModel` cancellation, and overlapping `OsImagesTabViewModel` scan cancellation + nested `.iso`/`.img` discovery.
  - **Done when:** Root files scan in parallel, TV `Season *` folders get thumbnails, `GameDetailsFlyout` never blocks the UI thread, and OS image scans cancel cleanly with nested discovery and details actions.

- [x] **3.3 Deduplicate Steam API calls in `GameInfoDownloadService` + 15s per-request timeout + `IsExcludedFolder` + batched `negative_cache.json`**
  - **Files:** `Easy-Copier-v2/Features/Library/Metadata/GameInfoDownloadService.cs` (L99, L145–166, L237–247, L554–596, L671–731), `GameInfoDownloadService.Categories.cs` (L48–101), `GameInfoDownloadService.Covers.cs` (L257, L327)
  - **Problem / Evidence:** `ProcessGameAsync` resolves `FetchSteamAppIdAsync` up to 3 times and `appdetails` twice per game; `SendThrottledGetAsync` holds per-host semaphores for the full 100s timeout; excluded system folders (`$RECYCLE.BIN`) are scraped; `RecordNegativeResult` rewrites `negative_cache.json` synchronously per miss; `DownloadCategoriesAsync` writes `Uncategorized` on network failure.
  - **Change:** Resolve `steamAppId` and `appdetails` JSON once per game in `ProcessGameAsync` and pass to Requirements/Covers/Categories; apply a 15s per-request timeout; filter `IsExcludedFolder`; batch-flush `negative_cache.json` once per batch; skip writing `Uncategorized` on network failure.
  - **Tests:** Mock `HttpMessageHandler` in `MetadataResilienceTests` asserting ≤1 `SearchApps` + ≤1 `appdetails` call per game, excluded folders skipped, and `negative_cache.json` written once per batch.
  - **Done when:** Steam API calls per game drop by ~65%, per-request timeouts prevent 100s stalls, and `negative_cache.json` flushes once per batch.

- [x] **3.4 Fix `PathToImageSourceConverter` aspect ratio / UI-thread `File.Exists`, live pricing refresh on cards, and High Contrast `AutoSuggestBoxSearchBehavior` + secondary window `<TitleBar>` chrome**
  - **Files:** `Easy-Copier-v2/Shared/UI/Converters/PathToImageSourceConverter.cs` (L19–26), `Easy-Copier-v2/Shared/UI/Converters/GameSizeToPriceConverter.cs` (L25–29), `Easy-Copier-v2/Features/Shell/Contracts/LibraryCardControl.xaml(.cs)`, `Easy-Copier-v2/Features/Shell/Contracts/AutoSuggestBoxSearchBehavior.cs` (L15–16, L81–87), `SettingsWindow.xaml`, `HistoryWindow.xaml`, `AboutWindow.xaml`, `SmartAdderHistoryWindow.xaml`
  - **Problem / Evidence:** Setting both `DecodePixelWidth` and `DecodePixelHeight` squashes 16:9/1:1 covers; `File.Exists` runs on UI thread during scrolling. `GameSizeToPriceConverter` calls service locator twice per card and doesn't live-refresh on `SettingsChangedMessage`. `AutoSuggestBoxSearchBehavior` hardcodes an amber brush in High Contrast, and 4 secondary windows use legacy Win32 title bars.
  - **Change:** Set only `DecodePixelWidth` and remove UI-thread `File.Exists` (relying on Step 1.4's `ImageFailed` fallback for missing/corrupt covers); refresh card pricing via a cached observable pricing snapshot on `SettingsChangedMessage`; use a theme resource in `AutoSuggestBoxSearchBehavior` (skipping override in High Contrast); standardize `<TitleBar>` + Mica chrome across secondary windows.
  - **Manual check:** Verify 16:9 thumbnails unstretched, corrupt cover fallback, live pricing toggle, and Light/Dark/High Contrast parity across all 5 windows.
  - **Done when:** Covers preserve aspect ratio and fall back cleanly, pricing updates live, and all 5 windows respect High Contrast and modern title bar chrome.

- [x] **3.5 Remove `NReco.VideoConverter` (25.8 MB) + `System.Drawing.Common` + unused MSIX tile PNGs**
  - **Files:** `Easy-Copier-v2/Easy-Copier-v2.csproj` (L13, L37, L41, L44), `Directory.Packages.props` (L17, L21, L24), `Easy-Copier-v2/Features/Library/Scanning/ThumbnailService.cs`, `Easy-Copier-v2/Assets/` (9 Store tile PNGs)
  - **Problem / Evidence:** `NReco.VideoConverter` embeds a 25.83 MB outdated FFmpeg binary used only as a 3rd-tier fallback; `System.Drawing.Common` is used only for GDI+ conversion in `ThumbnailService`; 9 unused MSIX Store tile PNGs are copied into an unpackaged Velopack app.
  - **Change:** Replace `System.Drawing.Common` with WinRT `Windows.Graphics.Imaging.BitmapEncoder`/`SoftwareBitmap`, replace `NReco.VideoConverter` with optional user-PATH `ffmpeg` (or `Windows.Media.Editing.MediaClip` frame extraction), and remove unused MSIX tile PNGs.
  - **Done when:** `NReco.VideoConverter` and `System.Drawing.Common` are removed from `Directory.Packages.props` and `Easy-Copier-v2.csproj`, published `win-x64` output shrinks by ≥25 MB, and `ThumbnailService` tests pass.

---

## Phase 4 — P3 High-Value Copy-Shop Product Features & Localization

Branch: `feature/cycle2-p3-product`

- [x] **4.1 Managed high-throughput copy engine with per-file `FailedRelativePaths` + multi-drive broadcast & per-source-disk concurrency cap**
  - **Files:** `Easy-Copier-v2/Features/TransferQueue/TransferBatchProcessor.cs` (L465–570), `ShellCopyEngine.cs`, `TransferQueueService.cs`, `TransferQueueViewModel.cs`
  - **Problem / Evidence:** `ShellCopyEngine.TryCopy` returns only `bool`, so `FailedRelativePaths` is never populated for normal `CopyNew`/`ReplaceExisting` failures (breaking "Retry failed files only"). Users can only enqueue to one drive at a time, and parallel drive channels can thrash the same source HDD.
  - **Change:** Introduce an optional/default managed `FileStream` copy engine (4 MB pooled buffers, `FileOptions.SequentialScan`, instant cancellation, long-path support, exact per-file `FailedRelativePaths`). Add a "Copy to multiple drives" target selector in `TransferQueueViewModel` and a per-source-volume concurrency limiter (`SemaphoreSlim` keyed by source drive root) in `TransferQueueService`.
  - **Tests:** Headless tests verifying `FailedRelativePaths` population on normal copy failures, multi-drive broadcast enqueue, and per-source-volume concurrency cap.
  - **Done when:** Normal copy failures populate `FailedRelativePaths`, batches can broadcast to N drives, and concurrent reads from the same source drive respect the concurrency cap.

- [x] **4.2 Persistent XXHash64 source checksum manifest cache (in `Features/TransferQueue/`)**
  - **Files:** `Easy-Copier-v2/Features/TransferQueue/VerificationService.cs`, new `Features/TransferQueue/SourceChecksumCacheService.cs` (injecting `ISqliteConnectionFactory` per Rule of Three)
  - **Problem / Evidence:** Copying the same 60 GB game to 5 customer USB drives re-reads the source 5 times during full verification.
  - **Change:** Cache per-file XXHash64 digests keyed by `(Path, Length, LastWriteTimeUtc)` in SQLite inside `Features/TransferQueue/` so subsequent verifications only read the destination USB drive and compare against the cached source digest.
  - **Tests:** Headless unit tests covering cache hit, invalidation on mtime/size change, and destination-only read verification.
  - **Done when:** Repeated verified copies of unchanged source files skip re-reading the source with full headless test coverage.

- [x] **4.3 Manual metadata/cover editor + orphan metadata/thumbnail GC + `LogsSettingsPage` diagnostics & `AboutWindow.IsCopied` feedback**
  - **Files:** `Easy-Copier-v2/Features/Library/Details/`, `Easy-Copier-v2/Features/Library/Scanning/GameMetadataStorage.cs`, `Easy-Copier-v2/Features/Library/LibraryCatalogService.cs`, `Easy-Copier-v2/Features/Settings/LogsSettingsPage.xaml(.cs)`, `Easy-Copier-v2/Features/Settings/About/AboutWindow.xaml`, `AboutViewModel.cs`
  - **Problem / Evidence:** Shop owners cannot fix wrong scraped covers/categories or clean orphaned `%AppData%\EasyCopier\metadata\<hash>` folders. `LogsSettingsPage` is a 1-card stub with a double-trigger button, and `AboutWindow` never binds to `AboutViewModel.IsCopied`.
  - **Change:** Add inline "Edit Metadata / Pick Custom Cover" in `GameDetailsFlyout` (via `IFilePickerService`) updating `GameEntry` + `library_cache.json` live; fix `LogsSettingsPage` double-trigger and add live log tail viewer, runtime Debug toggle, "Export Diagnostic Zip", and "Clean orphaned metadata & thumbnails" actions; bind `AboutWindow` Copy button to `ViewModel.IsCopied` with 2s auto-reset.
  - **Done when:** Users can edit covers/categories live, clean orphaned caches, view/export diagnostics in `LogsSettingsPage`, and see "Copied!" feedback in `AboutWindow`.

- [x] **4.4 Copy-shop workflow pack: Saved Order Presets/Bundles + Recently Added filter + Customer Receipt/Catalog export + Drag-and-Drop external folders into Action Center**
  - **Files:** `Easy-Copier-v2/Features/Library/Tabs/`, `LibraryCatalogService.cs`, `Features/Shell/MainPage.xaml(.cs)`, `Features/History/`, `Shared/Configuration/`
  - **Problem / Evidence:** Copy-shop operators repeat common packs, need to highlight newly added titles, share catalogs/receipts via WhatsApp/print, and occasionally copy ad-hoc external folders.
  - **Change:** Add saved selection presets ("Save selection as bundle" / 1-click "Select bundle"), a "Recently Added (7/30 days)" filter chip using `GameEntry.DateCreated`, Customer Receipt/Invoice export (selection or completed history batch) & "Copy Catalog List" for WhatsApp/clipboard, and Drag-and-Drop of external folders/files onto `MainPage`'s Action Center.
  - **Done when:** Operators can save/apply bundles, filter by recently added, export receipts/catalogs, and drag-and-drop external folders directly into the queue.

- [x] **4.5 OS Image SHA-256 verification & Ventoy multi-boot support**
  - **Files:** `Easy-Copier-v2/Features/OsImageLauncher/` (`OsImageDetailsViewModel`, `OsImageDetailsFlyout`, `IsoBootstrapperService`, `RufusResolutionHelper`)
  - **Problem / Evidence:** Operators cannot verify downloaded Windows/Linux ISOs before burning or directly copy ISOs to Ventoy multi-boot drives.
  - **Change:** Add on-demand async SHA-256 computation + paste-to-compare in `OsImageDetailsFlyout`, and detect Ventoy-formatted USB drives to offer 1-click "Copy ISO to Ventoy drive" alongside "Open in Rufus".
  - **Done when:** Users can verify ISO SHA-256 checksums and launch either Rufus or direct Ventoy copy.

- [x] **4.6 Complete `Resources.resw` localization with `ILocalizationService`**
  - **Files:** `Easy-Copier-v2/Strings/en-US/Resources.resw`, `Easy-Copier-v2/Shared/Platform/ILocalizationService.cs` (valid in `Shared/Platform/` — 3+ slices consume it), remaining 24 `.xaml` files
  - **Problem / Evidence:** Only 8 of 32 XAML files use `x:Uid` (66 keys total) and 0 `.cs` files use `ResourceLoader`.
  - **Change:** Introduce headless-testable `ILocalizationService` (wrapping `ResourceLoader` in production, key/fallback in tests) and complete `x:Uid` + `Resources.resw` coverage for `HistoryPage`, `Settings` cards, `AboutWindow`, `SmartAdder`, `LibraryToolbar`/`Card`, and dialogs.
  - **Tests:** Automated test scanning `.xaml` files and `Resources.resw` for missing/orphaned keys.
  - **Done when:** All user-facing XAML and ViewModel strings are backed by `Resources.resw` / `ILocalizationService` with automated key-parity tests.

- [x] **4.7 Automated `ArchitectureGuardrailTests` (slice boundaries, DI `ValidateOnBuild`, XAML `StaticResource` scan) + Release `TreatWarningsAsErrors`**
  - **Files:** `EasyCopier.Tests/`, `Directory.Build.props`, `.github/workflows/ci.yml`
  - **Problem / Evidence:** `ci.yml` relies on fragile bash `grep` on `build.log`, ignores `.github/**` on push, and no automated test enforces slice boundaries, DI graph validity, or XAML `StaticResource` existence.
  - **Change:** Add `ArchitectureGuardrailTests` verifying: (1) zero cross-slice imports, (2) `CompositionRoot.ConfigureServices()` builds with `ValidateOnBuild = true` and `ValidateScopes = true`, (3) every `{StaticResource Key}` in `.xaml` resolves to a declared key. Enable `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` in Release builds and remove `.github/**` from `ci.yml` `paths-ignore`.
  - **Done when:** `dotnet test` automatically fails on any cross-slice import, broken DI registration, or missing `StaticResource` key.

---

## Phase 5 — P4 Cleanup, Rule of Three & Test Hygiene

Branch: `chore/cycle2-p4-hygiene`

- [ ] **5.1 Consolidate `ClipboardHelper` into `IClipboardService`, fix `Shared/` Rule of Three drift, unsubscribe `Program.SecondInstanceActivated`, add `FOFX_RECYCLEONDELETE`, and fix `SmartAdderHistoryWindow` Mica background**
  - **Files:** `Easy-Copier-v2/Shared/UI/Helpers/ClipboardHelper.cs`, `Easy-Copier-v2/Shared/Platform/IClipboardService.cs`, `Easy-Copier-v2/Shared/UI/Converters/SeverityToInfoBarSeverityConverter.cs`, `Easy-Copier-v2/Shared/UI/Styles.xaml` (L9), single-slice types in `Shared/` (`ShellInterop.cs`, `AudioPlaybackService.cs`, `SharedDomainModels.cs`, `BoolToStringConverter.cs`, `NullToVisibilityConverter.cs`, `GameSizeToPriceConverter.cs`), `Easy-Copier-v2/App.xaml.cs` (L187), `Easy-Copier-v2/Features/Library/Duplicates/SafeDeletionService.cs` (L169–174), `Easy-Copier-v2/Shared/Interop/FileOperationInterop.cs`, `Easy-Copier-v2/Features/SmartAdder/SmartAdderHistoryWindow.xaml` (L16)
  - **Problem / Evidence:** `ClipboardHelper` duplicates `IClipboardService`; 9 types in `Shared/` are used by 0–1 slices; `App.xaml.cs` never unsubscribes `Program.SecondInstanceActivated`; `SafeDeletionService` omits `FOFX_RECYCLEONDELETE` (`0x00080000`); `SmartAdderHistoryWindow.xaml` sets opaque `SolidBackgroundFillColorBaseBrush` over `<MicaBackdrop />` (and can optionally modernize `{Binding}` to `{x:Bind}`).
  - **Change:** Migrate `ClipboardHelper` callers to `IClipboardService` and delete `ClipboardHelper.cs`; remove unused `SeverityToInfoBarSeverityConverter`; relocate single-slice `Shared/` types to their owning slices (or document deliberate `Shared/Platform` exceptions in `.github/copilot-instructions.md`); unsubscribe `Program.SecondInstanceActivated` on `_window.Closed`; add `FOFX_RECYCLEONDELETE` to `FILEOP_FLAGS` and `SafeDeletionService`; remove opaque root `Grid` background in `SmartAdderHistoryWindow.xaml` so Mica shows through.
  - **Done when:** Zero references to `ClipboardHelper` remain, `Shared/` complies with Rule of Three, static events unsubscribe on shutdown, `FOFX_RECYCLEONDELETE` is set, and `SmartAdderHistoryWindow` displays Mica cleanly.

- [ ] **5.2 Fill headless test gaps (`CompositionRoot`, `BatchNotificationService`, `FileOperationProgressSink`, converters) & replace `Task.Delay` test sleeps with deterministic signals**
  - **Files:** `EasyCopier.Tests/` (`DriveDiscoveryServiceTests.cs`, `TransferQueueStateTests.cs`, `TransferAdvancedFeaturesTests.cs`, `HistoryServiceAndViewModelTests.cs`, `CoverDownloadTests.cs`, plus new test files)
  - **Problem / Evidence:** Zero direct unit tests exist for `CompositionRoot`, `BatchNotificationService`, `FileOperationProgressSink`, `GameRequirementsService`, `BulkObservableCollection`, or `Shared/UI/Converters/*`. Meanwhile 18 `Task.Delay` calls across 10 test files risk CI flakiness.
  - **Change:** Add targeted headless unit tests for `CompositionRoot`, `BatchNotificationService`, `FileOperationProgressSink`, `GameRequirementsService`, `BulkObservableCollection`, and value converters; replace fixed `Task.Delay` synchronization waits with `TaskCompletionSource` signals or `TimeProvider`.
  - **Done when:** All listed core classes/converters have dedicated unit tests and `Task.Delay` synchronization sleeps in `EasyCopier.Tests` are replaced by deterministic signals.

---

## Progress summary

| Phase | Theme | Status |
| :-- | :-- | :-- |
| 1 | P0 Data Safety, Queue Correctness & Crash Fixes | ☑ |
| 2 | P1 Reliability, Interop, Library & UI Bug Fixes | ☑ |
| 3 | P2 Performance, Scalability & Bundle Slimdown | ☑ |
| 4 | P3 High-Value Copy-Shop Product Features & Localization | ☐ |
| 5 | P4 Cleanup, Rule of Three & Test Hygiene | ☐ |
