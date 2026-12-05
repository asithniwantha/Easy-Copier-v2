# Easy-Copier v2 — Improvement Plan

Step-by-step execution plan derived from the codebase audit. Work through the phases in order. Tick each box as it is completed.

## How to run this plan

For **every step**:

1. Create (or stay on) the phase branch (`fix/<topic>`, `feature/<topic>`, `chore/<topic>`). Never commit to `main`.
2. Write or extend a failing test first where the step is testable headlessly (`EasyCopier.Tests`).
3. Implement the smallest change that satisfies the step's **Done when** criteria.
4. Run the verification gate:
   ```powershell
   dotnet clean Easy-Copier-v2.slnx
   dotnet build Easy-Copier-v2.slnx
   dotnet test Easy-Copier-v2.slnx
   ```
5. Fix all warnings/errors (including `WMC1506`, `MVVMTK0045`), then commit with a message like `fix(transfer): <summary>`.
6. Tick the checkbox in this file.

Architecture rules still apply: file-scoped `EasyCopier.*` namespaces, slice independence, Rule of Three for `Shared/`, plain DI, partial `[ObservableProperty]`, `git mv` for moves.

Suggested prompt per step: *"Implement Step X.Y from IMPROVEMENT_PLAN.md."*

---

## Phase 1 — Transfer data safety & queue correctness (P0)

Branch: `fix/transfer-safety`

- [x] **1.1 Test harness for the transfer pipeline**
  - Files: `EasyCopier.Tests/Features/TransferQueue/`
  - Add a fake `IFileTransferService` and tests for `TransferQueueService` state transitions (Queued → InProgress → Completed/Failed/Cancelled).
  - Done when: tests exist that currently expose the Cancel/Retry races below.

- [x] **1.2 Fix Cancel/Retry state machine**
  - Files: `Features/TransferQueue/Models/TransferQueueItem.cs`, `Features/TransferQueue/TransferQueueService.cs`
  - Guard state with a lock; make `CancellationToken`/CTS creation thread-safe.
  - `Cancel()` on an in-progress item must request cancellation and let the worker set the final status (no overwrite by `Completed`/`Failed`).
  - Prevent double-enqueue on Cancel→Retry (run-generation token; skip stale dequeued items).
  - Do not dispose the CTS while a worker holds its token.
  - `ClearFinished` must never remove/dispose an active item.
  - Keep reserved bytes until the copy has actually stopped.
  - Done when: tests from 1.1 pass.

- [x] **1.3 Make queue workers resilient**
  - Files: `TransferQueueService.ProcessItemAsync` / `ProcessDriveQueueAsync`, `WindowsShellTransferService.TransferGamesAsync`
  - Catch all non-fatal exceptions per item, mark the item `Failed` with the message, continue the loop.
  - Preserve `itemResults` of already-copied items when a later item throws.
  - Done when: a test where one item throws an unexpected exception still processes the next item and records history for completed ones.

- [x] **1.4 Record cancellation correctly**
  - Add a `Cancelled` outcome to transfer results; do not log it as a failure.
  - Delete partial destination output on cancel.
  - Publish completion event and history record for cancelled items (including ones skipped before start).
  - Call `CoUninitialize` on the STA thread.
  - Done when: history shows "Cancelled" rows and no partial folders remain.

- [x] **1.5 Make Replace non-destructive**
  - Files: `WindowsShellTransferService` (`DeleteItemWithFileOperation`, `CopyItemWithFileOperation`)
  - Copy to a temporary name (`<name>.ec-tmp`), verify, then delete the old item and rename. If the swap fails, keep the old data.
  - If a delete fails, abort that item instead of copying over it.
  - Done when: cancelling or failing a Replace leaves the original destination intact (test with a fake file-operation layer where feasible).

- [x] **1.6 Fix Merge + verification**
  - Merge honors cancellation and reports progress.
  - Verification covers only files actually copied (skipped pre-existing files are excluded).
  - Done when: merging into a folder containing different pre-existing files no longer reports verification failure.

- [x] **1.7 Handle drive removal mid-copy**
  - Subscribe to `DriveConnectionChangedMessage` in the queue service; cancel and fail that drive's items with reason "Drive removed".
  - Done when: unplugging a drive fails its items cleanly and does not stall other drives.

---

## Phase 2 — User-protection guards (P0/P1)

Branch: `fix/lifecycle-guards`

- [x] **2.1 Confirm exit with active transfers**
  - Files: `Features/Shell/MainWindow.xaml.cs`, `Shared/Platform` tray service
  - When `ITransferActivityMonitor.HasActiveTransfers`, prompt (Cancel transfers & exit / Keep running / Minimize to tray).

- [x] **2.2 Safe update flow**
  - Files: `Features/Settings/UpdateService.cs`, `IUpdateService.cs`, `Features/Shell/ShellViewModel.cs`
  - `DownloadUpdateAsync` returns a result (success/failure/message) or throws; ShellViewModel shows the real outcome.
  - Add download progress.
  - Block/defer `RestartAndApplyUpdate` while transfers are active.
  - Fix `ConfigureAwait(false)` followed by UI property sets (marshal via `IDispatcherService`).

- [x] **2.3 Guard Format Drive**
  - Files: `Shared/Platform/ProcessService.cs`, `TransferQueueViewModel` format command
  - Block when the drive has queued/active items; pass the owner HWND; add an extra confirmation.

- [x] **2.4 Single-instance guard**
  - Files: `Program.cs`, `App.xaml.cs`
  - Use `AppInstance.FindOrRegisterForKey`; redirect activation to the first instance and exit the second.
  - Elevation (Administrator) behavior must still work.

- [x] **2.5 Visible error handling**
  - `App_UnhandledException`: log, show a user-facing dialog/toast with "Open log", only set `Handled` when recoverable.
  - Startup: if history DB init fails, show an error and exit/degrade cleanly instead of logging after the window is shown.

- [x] **2.6 Safer deletion & Explorer args**
  - `SafeDeletionService`: detect removable/network drives (no Recycle Bin) and warn in the confirmation text.
  - `ProcessService.OpenInExplorer`: quote the path argument.

---

## Phase 3 — Persistence & reliability (P1)

Branch: `fix/persistence`

- [x] **3.1 Atomic settings writes**
  - Files: `Shared/Configuration/SettingsService.cs`
  - Write to temp file + `File.Move(overwrite)`, keep `.bak`, on corrupt load restore from `.bak` (do not silently overwrite the bad file).
  - Add a lock around `Save`; return copies or treat `AppSettings` as immutable-per-save.
  - Reduce `LoadSettingsSync` use on hot paths (`Enqueue`, `Closing`, `BatchNotificationService`).

- [x] **3.2 SQLite hardening**
  - Files: `Shared/Persistence/SqliteConnectionFactory.cs`, `Features/History/CopyHistoryService.cs`, SmartAdder history service
  - Enable `PRAGMA journal_mode=WAL` and `busy_timeout`.
  - Replace ad-hoc `table_info` migrations with `PRAGMA user_version` migrations.
  - Store timestamps as UTC (migrate existing rows) and convert for display.
  - Batch inserts in a transaction where multiple records are written.
  - Tests use in-memory SQLite via `ISqliteConnectionFactory`.

- [x] **3.3 Serialize enqueue**
  - Files: `TransferQueueViewModel.Receive(EnqueueTransferRequestMessage)`
  - Replace fire-and-forget with a single-reader channel/semaphore; observe and log exceptions.
  - Stop injecting `IFileTransferService` into the VM only for folder stats (use a smaller abstraction).

- [x] **3.4 Drive discovery efficiency**
  - Files: `Features/TransferQueue/DriveDiscoveryService.cs`
  - Short-circuit on `DriveType` (skip fixed/network/CD before WMI).
  - Cache WMI results per drive; debounce `DrivesChanged` (~300–500 ms); lock `_knownDrives`.
  - Add a polling/`WM_DEVICECHANGE` fallback if the WMI watcher fails.
  - Lower per-refresh log level to Debug.

- [x] **3.5 Better space validation**
  - Files: `DriveValidationService.cs`
  - Account for cluster slack, Replace/merge deltas, FAT32 path length, invalid characters, and file-count limits; make the merge/overwrite warning specific.

- [x] **3.6 Logging levels**
  - Serilog minimum level: Debug only in DEBUG builds, Information in Release.

---

## Phase 4 — Performance (P2)

Branch: `perf/history-and-scan`

- [x] **4.1 History queries**
  - `GetAvailableWeeksAsync` / `GetAvailableMonthsAsync` → SQL `SELECT DISTINCT` / `GROUP BY`.
  - List queries stop selecting `SubFilesJson`; load it lazily for the details drawer.
  - Optionally move sub-files to a child table.

- [x] **4.2 Single enumeration of source tree**
  - Reuse the file list from the stats pass for `CaptureSubFilesJson` and verification.

- [x] **4.3 Verification speedup**
  - Files: `VerificationService.cs`
  - Direct chunked source-vs-destination comparison (early exit); read both files in parallel.
  - `QuickSizeAndCount` must compare counts and detect extra files.
  - Make directory enumeration async-friendly (`Task.Run`).
  - Keep hash modes only where a stored hash is useful.

- [x] **4.4 Aggregate batch progress**
  - Files: `FileOperationProgressSink.cs`, `TransferQueueItem`
  - Progress/ETA across the whole batch; fix `hh\:mm\:ss` wrap (days); `FinishOperations` must not force 100% per game.

- [x] **4.5 Incremental library scan**
  - Files: `LibraryCatalogService`, `LibraryCacheService`, `GameScannerService`
  - Do not clear UI after showing a valid cache; rescan only items reported changed by `ValidateCacheAsync`.
  - Cheaper fingerprint (top-level mtime + entry count) with lazy deep validation.
  - Persist `_folderStatsCache`; make scan parallelism configurable.

- [x] **4.6 Thumbnail cache key**
  - `ThumbnailService`: include file size + mtime in the cache key; dispose `FFMpegConverter`.

---

## Phase 5 — Architecture & product (P3)

Branch: `refactor/metadata-cache`

- [x] **5.1 Move metadata out of source folders**
  - Files: `Features/Library/Metadata/GameInfoDownloadService*.cs`, scanner/cache readers
  - Store `cover.jpg`, `system_requirements.txt`, `categories.txt` under `%AppData%\EasyCopier\metadata\<hash>`.
  - One-time migration/reader fallback for existing files; stop copying them to drives.

- [x] **5.2 Metadata fetching resilience**
  - Per-host throttling, limited parallelism, negative-result cache with TTL, settings toggle for sources.

- [x] **5.3 Persist the transfer queue**
  - Save pending items to SQLite; offer "Resume previous queue" on startup.

- [x] **5.4 Accessibility pass**
  - Add `AutomationProperties.Name` to icon-only buttons and key controls; verify keyboard navigation.
  - Replace brush lookups in `LibraryCardControl` pointer handlers with `VisualStateManager`/`ThemeResource`.

- [x] **5.5 Small fixes**
  - Resolve Rufus via PATH/winget/prompt instead of `%USERPROFILE%\Downloads\Programs\rufus.exe`.
  - CSV export: guard against formula injection (prefix `'` for cells starting with `= + - @`); consider omitting `SubFilesJson` by default.

- [x] **5.6 (Optional features)**
  - Retry only failed files within an item, whole-batch "will it fit" preflight, dry-run mode, per-drive profiles, PDF/XLSX report export.

---

## Phase 6 — Build, tests, release (P4)

Branch: `chore/build-and-release`

- [x] **6.1 Replace linked sources in tests**
  - Move headless logic to a `net11.0` class library (or reference the app project) and remove the ~80 `<Compile Include=…>` links from `EasyCopier.Tests.csproj`.
  - Done when: new production files are automatically visible to tests.

- [x] **6.2 Fill test gaps**
  - Add tests for `LibraryCacheService`, `UpdateService`, `GameInfoDownloadService` parsing, `SettingsService` atomic write, history migrations.

- [x] **6.3 Package hygiene**
  - Replace pre-release packages where stable ones exist: `Serilog.Sinks.File 8.0.0-nblumhardt-*`, `CommunityToolkit.WinUI.* 8.3.260402-preview2`.
  - Verify and remove unused `Microsoft.Extensions.Logging.Console`/`.Debug`; evaluate replacing `System.Drawing.Common` and `NReco.VideoConverter`.
  - Update: `Serilog.Extensions.Logging` → 11.0.0, `Microsoft.NET.Test.Sdk` → 18.12.0, `Moq` → 4.21.0, `xunit.runner.visualstudio` → 4.0.1.
  - Add `Directory.Packages.props` (central package management) and `Directory.Build.props`.

- [x] **6.4 Build configuration**
  - Confirm whether `AllowUnsafeBlocks` is needed; derive version from the git tag in CI instead of hard-coded `2.0.0`; evaluate ReadyToRun.

- [x] **6.5 Release pipeline**
  - Run `dotnet test` before publishing in `release.yml`; add code signing (certificate in GitHub secrets, never committed).

---

## Phase 7 — UI / UX improvements

Branch: `feature/ux-polish` (split into sub-branches per sub-phase if the diff gets large)

Findings come from reading `MainPage.xaml`, the four library tab views, `LibraryCardControl`, `App.xaml`, `Styles.xaml` and the History/Settings pages. UI changes cannot be covered by the headless tests, so each step also needs a **manual check** (listed per step) in Light, Dark and High Contrast themes at 100% and 150% scaling, and at window widths 900 / 1200 / 1600 px.

### 7A — Accessibility & input (do first, highest value)

- [x] **7.1 Keyboard-accessible card actions**
  - Files: `Features/Shell/Contracts/LibraryCardControl.xaml(.cs)`, `FlyoutHelper`
  - Problem: the "open folder" button is `Opacity="0"` until the pointer hovers, and card details open only on `RightTapped`; the hover video preview is mouse-only. Keyboard, touch and pen users cannot reach these.
  - Change: show the button on pointer-over **and** keyboard focus (`GotFocus`/`FocusState`) or keep it permanently visible at low emphasis; attach a `ContextFlyout`/`MenuFlyout` ("Details", "Open folder") so right-click, long-press and the Menu/Shift+F10 key all work; add a visible "Details" entry point (info icon).
  - Manual check: Tab through cards, open details with the keyboard only, long-press on a touch device or simulator.

- [x] **7.2 Accessible names and automation**
  - Add `AutomationProperties.Name` (or `x:Uid`-based names) to every icon-only button (drive open/format/refresh, queue retry/cancel, clear custom destination, history paging, SmartAdder buttons, card buttons) and `AutomationProperties.LiveSetting` to queue status text and the global `InfoBar`s.
  - Give `LibraryCardControl` a composed automation name ("Name, size, price") for screen readers.
  - Manual check: Narrator reads every control meaningfully.

- [x] **7.3 Touch-friendly hit targets**
  - Queue retry/cancel (`Padding="4"` with 11 px glyph, about 19 px), "clear custom destination" (10 px glyph) and card buttons are far below the 32–40 px minimum. Use `MinWidth/MinHeight="32"` with a larger glyph (14–16 px).

- [x] **7.4 Keyboard shortcuts**
  - Only `HistoryPage` defines accelerators (Esc). Add on `MainPage`: `Ctrl+F` focus search, `Ctrl+R`/`F5` scan, `Ctrl+Enter` add to queue, `Ctrl+Shift+A` deselect all, `Ctrl+H` history, `Ctrl+,` settings, `Ctrl+1..4` switch tabs. Show them in tooltips.

- [x] **7.5 Theme and High Contrast correctness**
  - `App.xaml` hard-codes `AppAccentBrush #0078D4`, success/warning/error brushes and defines only Dark and Light dictionaries (no `HighContrast`). Map to system resources (`AccentFillColorDefaultBrush`, `SystemFillColor*Brush`) and add a `HighContrast` dictionary using `SystemColor*Color`.
  - `NegativeToBackgroundConverter` picks colors via `Application.Current.RequestedTheme`; replace with theme resources so it follows `ActualTheme`.
  - `LibraryCardControl` pointer handlers look up brushes from `Application.Current.Resources` — move to `VisualStateManager` + `ThemeResource` (also fixes live theme switching).

- [x] **7.6 Readable typography and contrast**
  - Many text elements use hard-coded `FontSize` 10/11 and `Opacity` 0.6–0.75 for secondary text (queue cards, speed graph label, history chart labels, drive list). Replace with `CaptionTextBlockStyle` (12) and `TextFillColorSecondaryBrush`/`TertiaryBrush`; keep a minimum of 12 px for informational text.

### 7B — Main window layout & navigation

- [x] **7.7 Separate library actions from app-level commands**
  - `MainPage` mixes `Add Folder / Scan / Deselect All` with `History / Settings / About` in one `CommandBar`. Keep library actions in the library header; move History/Settings/About to the title-bar area or a right-aligned overflow (`SecondaryCommands`) so the primary workflow is clear.

- [x] **7.8 Unify the four library tab views**
  - `GamesTabView`, `AppsTabView`, `TvAndFilmsTabView` and `OsImagesTabView` are near-copies (72–82 lines each) including the duplicated 24 px `AutoSuggestBox` style override block. Extract a shared `LibraryToolbar` (search + category + sort + view options) and a shared empty/scan-state template into `Features/Shell/Contracts/`; keep each tab to its specific bits.
  - Replace the oversized `FontSize="24"` search box hack with a normal-size, full-width search (about 36–40 px high) via a proper style.

- [x] **7.9 Library toolbar: search, filter, sort, density in one row**
  - Today the category combo sits alone in a right-aligned row under the search box (wasted space), and sorting exists only on some tabs. Put search left, filter/sort/size-slider right; add a card-size / list-view toggle and "Select all visible".

- [x] **7.10 Responsive Action Center**
  - `MainPage` visual states set the panel to 400 or 340 px, and `NarrowLayout` triggers at `MinWindowWidth="0"`, so there is no real narrow layout (library `MinWidth=480` + panel 340 already needs about 820 px). Add a compact state below about 1000 px (collapsible panel / `SplitView` with overlay) and a persistent badge for queue count.

- [x] **7.11 Pivot → consider `NavigationView` (decision step)**
  - Evaluate replacing the `Pivot` tabs with a `SelectorBar` or top `NavigationView`: Pivot lazily loads and animates poorly with heavy grids. Decide after 7.8; do not start if it adds risk.

### 7C — Transfer & queue experience

- [x] **7.12 Drive picker empty state and guidance**
  - When no drive is present the `ComboBox` only shows "No removable drives found". Show an inline guided state ("Insert a USB drive" + Refresh button), and surface used/free as a labeled bar with colors for low space (reuse `AppWarningBrush`).
  - Separate the destructive **Format drive** button visually from "Open"/"Refresh" (spacing, critical-colored icon or move into a `MenuFlyout`).

- [x] **7.13 Selection summary + clear "Add to queue" flow**
  - Make the selected-items card actionable: show count, total size, "fits / does not fit" status vs. free space (red/green), and a primary button that is disabled with a reason tooltip when it cannot run. Reuses the pre-flight check from 3.5.

- [x] **7.14 Cleaner queue cards**
  - Each active item renders a full 56 px speed graph, status label, badges, message and progress — heavy in a 340 px panel. Show the graph only for the focused/expanded item (or a single shared graph per drive), show one overall progress bar per drive (after 4.4), and use consistent plain-language statuses.
  - Add confirmation for **Cancel** when more than a small amount is already copied, and an undo-style "Cancelled — Retry" affordance.

- [x] **7.15 Completion feedback with actions**
  - Toast and in-app `InfoBar` should offer "Open drive", "View history", and "Retry failed" actions; show a per-batch summary (copied / failed / skipped).

- [x] **7.16 Better notification bars**
  - "Update Available" and "Update Ready" `InfoBar`s are `IsClosable="False"`; add "Later"/dismiss and release-notes link, and show download progress (depends on 2.2). Stack bars with `StackPanel` instead of overlapping in one `Grid` cell.

- [x] **7.17 Currency and price display**
  - "Rs." is hard-coded in `MainPage.xaml`, `BatchNotificationService` and the price converter. Move currency symbol/format and per-GB price into settings; hide price UI when pricing is turned off.

### 7D — Library & details

- [x] **7.18 Card polish**
  - Selected-state visual (accent border + checkmark overlay), fixed placeholder cover while loading (skeleton/shimmer instead of pop-in), badge legend for "> 4 GB (FAT32)", consistent cover aspect ratios, and `DecodePixelWidth` in addition to the current `DecodePixelHeight` to cap memory.

- [x] **7.19 Loading, empty and error states**
  - Ensure the scan `ProgressRing` and the "no items" message never show together; show "Scanning… N found" text and a determinate progress when counts are known; explain *why* a library is empty (no folders configured → "Add folder" button; search has no match → "Clear filters").

- [x] **7.20 Details flyouts**
  - Game/Video/OS-image flyouts are fixed `MaxHeight="400"/"320"` scrollers. Convert to a side `ContentDialog`/`TeachingTip`-style panel or an expandable details pane with a larger cover, a copy-path button, and a primary "Add to queue" action.

- [x] **7.21 Duplicate Manager clarity**
  - Add a preview of what will be deleted (total recoverable size, per-group keep/delete summary), a stronger final confirmation naming the number of items, and a note when deletion on removable/network drives is permanent (ties to 2.6).

### 7E — History, Settings, SmartAdder

- [x] **7.22 History page**
  - Keep the 3-tier layout. Add column sorting, a date-range presets bar, "copy path"/"open folder" row actions, a failed-only filter chip, and a visible empty state. Chart bars (`FontSize="10"` labels, 42 px columns) need tooltips with values and a text alternative for accessibility.

- [x] **7.23 Settings window**
  - Opened as a separate window with one page per source type, each repeating the same folder-list UI. Extract a reusable "Source folders" control, add inline validation (missing folder, unreachable share), a "Restore defaults" button per page, and apply changes with a visible saved/unsaved indicator.

- [x] **7.24 SmartAdder**
  - Improve discoverability (shortcut to open, always-on-top toggle), clear/undo for the cell list, and ensure negative-number coloring does not rely on color alone (add a minus sign/icon).

### 7F — Consistency & localization

- [x] **7.25 Design tokens and shared styles**
  - Consolidate spacing, corner radii (4/6/8/10 are mixed), card styles and icon sizes into `Shared/UI/Styles.xaml` tokens; replace one-off `FontFamily="Consolas"`/size values with named styles. Avoid per-page `ListView` item templates that duplicate row layouts.

- [x] **7.26 Localization readiness**
  - No `x:Uid`/resource files are used and strings are inline. Move user-visible strings to `Strings/en-US/Resources.resw` and apply `x:Uid` incrementally (start with MainPage, then Settings), so future translation does not require code changes.

- [x] **7.27 Final UX pass**
  - Run Accessibility Insights/Narrator on each window; verify focus order, Esc/Enter behavior in every window and dialog, screen-reader announcements for queue changes, and visual parity in Light/Dark/High Contrast.

---

## Progress summary

| Phase | Theme | Status |
| :-- | :-- | :-- |
| 1 | Transfer data safety & queue correctness | ☑ |
| 2 | User-protection guards | ☑ |
| 3 | Persistence & reliability | ☑ |
| 4 | Performance | ☑ |
| 5 | Architecture & product | ☑ |
| 6 | Build, tests, release | ☑ |
| 7 | UI / UX improvements | ☑ |
