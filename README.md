<div align="center">
  <img src="Easy-Copier-v2/Assets/AppIcon.png" alt="Easy Copier v2 icon" width="96" height="96" />
  <h1>Easy Copier v2</h1>
  <p><strong>A high-speed Windows desktop media library &amp; multi-drive USB distribution manager built with WinUI 3, .NET 11, and C# 15.</strong></p>

  <p>
    <a href="https://github.com/asithniwantha/Easy-Copier-v2/actions/workflows/ci.yml">
      <img src="https://github.com/asithniwantha/Easy-Copier-v2/actions/workflows/ci.yml/badge.svg" alt="CI x64 Compilation" />
    </a>
    <a href="https://github.com/asithniwantha/Easy-Copier-v2/releases">
      <img src="https://img.shields.io/github/v/release/asithniwantha/Easy-Copier-v2?label=Release&color=0078D4" alt="Latest Release" />
    </a>
    <img src="https://img.shields.io/badge/.NET-11.0-512BD4?logo=dotnet" alt=".NET 11" />
    <img src="https://img.shields.io/badge/WinUI%203-Windows%20App%20SDK%201.8-0078D4?logo=windows" alt="WinUI 3" />
    <img src="https://img.shields.io/badge/Platform-Windows%20x64-1F2937" alt="Windows x64" />
  </p>

  <img src="docs/images/hero-banner.png" alt="Easy Copier v2 Hero Banner" width="100%" />
</div>

---

## Overview

**Easy Copier v2** is purpose-built for retail software/media shops, IT technicians, and power users who organize large local collections of games, installers, films/TV, and bootable OS images and distribute them onto customer USB flash drives and external SSDs.

Backed by a native **WinUI 3 + Mica** interface and **Single-Project Vertical Slice Architecture**, it combines visual cover browsing, copy-shop order pricing, multi-drive concurrent queueing, persistent XXHash64 checksum caching, Rufus/Ventoy bootable media tools, and SQLite transfer accounting in a single self-contained x64 binary.

---

## Key Features

### Multi-Tab Media Catalog
- **4 Dedicated Library Views:** Browse **Games**, **Apps**, **Films & TV**, and **OS Images** with instant startup hydration from `library_cache.json` and background incremental rescanning.
- **Metadata & Cover Art:** Fetches box art, genres, and formatted system requirements across Steam, CheapShark, GOG, PCGamingWiki, Wikipedia, OpenCritic, Lutris, and GameSystemRequirements with negative caching and an inline **Edit Metadata / Pick Custom Cover** editor.
- **Search, Filters & Views:** Instant search suggestions (`Ctrl+F`), category filter, **Recently Added** (`All` / `Last 7 Days` / `Last 30 Days`) filter, Grid / Compact Grid / List layouts, and safe **Duplicate Manager** deletion via Windows Shell Recycle Bin (`FOFX_RECYCLEONDELETE`).

### High-Throughput Copy Engine & Multi-Drive Queue
- **Managed & Shell Copy Engines:** High-speed 4 MiB pooled `FileStream` `ManagedCopyEngine` (`SequentialScan`, extended-length `\\?\` paths, instant cancellation, and per-file `FailedRelativePaths` tracking for **Retry Failed Files Only**) plus native Windows Shell integration.
- **Per-Drive Channels & Source Disk Cap:** Independent queue pipelines per target USB drive with a configurable **per-source-volume concurrency cap** to prevent disk thrashing when copying concurrently from the same HDD.
- **Multi-Drive Broadcast & Action Center Drop:** Queue selected items to multiple connected USB drives simultaneously, or **drag and drop** ad-hoc folders and files straight from File Explorer onto the Action Center.
- **Resilient Swaps & Queue Recovery:** Two-phase atomic Replace swap (`.ec-tmp` / `.ec-old` rollback on failure), **Dry Run** simulation, whole-batch capacity & FAT32 (`> 4 GiB`) preflight checks, saved **Drive Profiles**, and SQLite queue persistence across restarts.

### Integrity Verification & XXHash64 Manifest Cache
- Four post-copy verification modes: **None**, **Quick (Size & Count)**, **Fast (XXHash64)**, and **Full (SHA-256)**.
- **SQLite Source Checksum Cache:** Caches `(NormalizedPath, Length, LastWriteTimeUtc)` XXHash64 digests so distributing the same 60 GB title to multiple customer drives reads the source disk once and verifies subsequent destinations directly against the cached hash.

### Copy-Shop Pricing, Bundles & Receipt Toolkit
- **Flexible Pricing Engine:** Configurable currency symbol, per-GB rate, and tiered size pricing synced live across catalog cards and selection totals.
- **Order Bundles & Customer Receipts:** Save common customer packs as reusable **Bundles**, export itemized **Customer Receipts** (from active selection or grouped Transfer History batches), and copy formatted **Catalog Price Lists** to the clipboard for WhatsApp or printing.
- **Floating Smart Adder (`Ctrl+Shift+S`):** Pin-able overlay calculator with keyboard entry, undo/clear, and persistent SQLite calculation history.

### OS Image & Bootable USB Toolkit
- Recursive `.iso` and `.img` scanner ignoring system recycle folders, plus **Open in Rufus** auto-resolution (`PATH`, WinGet packages, custom path).
- **On-Demand SHA-256 Verifier:** Streaming cancellable SHA-256 computation with paste-to-compare checksum matching.
- **Ventoy Multi-Boot Support:** Automatically detects connected **Ventoy** USB drives (`ventoy/` / `ventoy.json` / volume label) for 1-click queueing.

### Transfer History, Analytics & Diagnostics
- **3-Tier Transfer History (`Ctrl+H`):** Macro KPI summary cards, collapsible daily/weekly volume analytics dashboard, searchable/sortable SQLite WAL ledger, sub-file detail drawer, and CSV (formula-injection safe), Excel (`.xlsx`), and PDF exports.
- **Diagnostics & Updates (`Ctrl+,`):** Velopack background updates (automatically guarded while transfers are active), system tray minimize-to-background, `Logs & Troubleshooting` live tail viewer, runtime Debug logging switch, orphaned metadata/thumbnail GC, and 1-click Diagnostic `.zip` export.

---

## Screenshots

### Games Library, Cover Cards & Action Center
Browse cached metadata covers, filter by genre or recently added date, manage customer order bundles, and queue items onto removable drives in the Action Center.

![Easy Copier v2 Games Library and Action Center](docs/images/library-games.png)

### Floating Smart Adder Calculator
Quickly tally custom customer amounts or bundle totals without leaving the library (`Ctrl+Shift+S` to toggle or pin).

![Easy Copier v2 Floating Smart Adder Overlay](docs/images/smart-adder.png)

### OS Images Library & Rufus / Ventoy Integration
Manage bootable `.iso` and `.img` images, verify SHA-256 digests, launch Rufus directly, or queue onto detected Ventoy multi-boot USB drives (`Ctrl+4`).

![Easy Copier v2 OS Images Tab](docs/images/os-images.png)

### 3-Tier Transfer History & Revenue Analytics
Track total volume transferred, generated shop revenue, transfer success rate, date presets, status filters, and multi-format reports (`Ctrl+H`).

![Easy Copier v2 Transfer History Window](docs/images/transfer-history.png)

### Settings, Verification & Diagnostics
Configure startup, tray behavior, Velopack updates, duplicate scanning, pricing tiers, metadata providers, and live diagnostic logs (`Ctrl+,`).

![Easy Copier v2 Settings Window](docs/images/settings.png)

---

## Keyboard Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl + F` | Focus search box on active library tab |
| `Ctrl + R` or `F5` | Rescan library folders and OS images |
| `Ctrl + Enter` | Add selected items to Action Center copy queue |
| `Ctrl + Shift + A` | Deselect all selected items across tabs |
| `Ctrl + 1` – `Ctrl + 4` | Switch between **Games**, **Apps**, **Films & TV**, and **OS Images** |
| `Ctrl + Shift + S` | Toggle floating **Smart Adder** calculator |
| `Ctrl + H` | Open **Transfer History** window |
| `Ctrl + ,` | Open **Settings** window |
| `Esc` | Close active detail drawer or secondary window |

---

## Installation & Quick Start

### Option 1: Windows Installer (Recommended)
1. Download the latest `EasyCopier-<version>-Setup.exe` from the [GitHub Releases](https://github.com/asithniwantha/Easy-Copier-v2/releases) page.
2. Optionally verify the download against the published `SHA256SUMS.txt` file:
   ```powershell
   Get-FileHash .\EasyCopier-*-Setup.exe -Algorithm SHA256
   ```
3. Run the installer. Future releases can be checked and applied automatically in-app via **Velopack**.

### Option 2: Build from Source
**Prerequisites:**
- **Windows 10 (build 22621+) or Windows 11** (`x64`)
- **.NET 11 SDK** (`net11.0-windows10.0.26100.0`)

```powershell
git clone https://github.com/asithniwantha/Easy-Copier-v2.git
cd Easy-Copier-v2
dotnet build Easy-Copier-v2.slnx -c Release -p:Platform=x64
```

Run the built unpackaged app:

```powershell
.\Easy-Copier-v2\bin\x64\Release\net11.0-windows10.0.26100.0\Easy-Copier-v2.exe
```

---

## Architecture Overview

`Easy-Copier-v2` follows **Single-Project Vertical Slice Architecture (VSA)** with plain constructor DI (`CompositionRoot`) and zero cross-slice ViewModel or internal service coupling:

```mermaid
flowchart TB
    Root["CompositionRoot & App Lifecycle"] --> Shell["Features/Shell (MainPage, ShellViewModel)"]
    Root --> Contracts["Features/Shell/Contracts (GameEntry, SelectionCoordinator, Flyouts)"]
    Root --> Shared["Shared/ (Configuration, Persistence, Platform, Messages, UI)"]

    Shell --> Lib["Features/Library (Scanning, Metadata, Details, Duplicates)"]
    Shell --> TQ["Features/TransferQueue (ManagedCopyEngine, Shell Copy, XXHash64 Cache)"]
    Shell --> OS["Features/OsImageLauncher (ISO Scan, Rufus, Ventoy, SHA-256)"]
    Shell --> Hist["Features/History (SQLite Ledger, Analytics, CSV/XLSX/PDF Export)"]
    Shell --> Add["Features/SmartAdder (Overlay Calculator & History)"]
    Shell --> Set["Features/Settings (Config UI, Velopack Updates, Diagnostics, About)"]

    Lib -.->|"IMessenger (WeakReferenceMessenger)"| TQ
    OS -.->|"EnqueueTransferRequestMessage"| TQ
    TQ -.->|"TransferBatchCompletedMessage"| Hist
    Set -.->|"SettingsChangedMessage"| Lib
    Set -.->|"SettingsChangedMessage"| TQ
    Set -.->|"SettingsChangedMessage"| Hist

    Lib --> Contracts
    OS --> Contracts
    Lib --> Shared
    TQ --> Shared
    OS --> Shared
    Hist --> Shared
    Add --> Shared
    Set --> Shared
```

### Project Layout

```text
Easy-Copier-v2/
├── Program.cs                           # Custom unpackaged Velopack + single-instance entry point
├── App.xaml / App.xaml.cs               # Startup, tray lifecycle, notifications, unhandled error capture
├── CompositionRoot.cs                   # Central DI container registration across Shared + Features
├── Strings/en-US/Resources.resw         # Localized x:Uid string resources (verified by parity tests)
├── Assets/                              # AppIcon.ico, AppIcon.png, notification WAVs
├── Shared/                              # Cross-cutting abstractions & Rule-of-Three shared primitives
│   ├── Configuration/                   # AppSettings, OrderPreset, atomic SettingsService (.bak)
│   ├── Interop/                         # IFileOperation COM interfaces & NativeWindowHelper
│   ├── Messages/                        # Immutable sealed record WeakReferenceMessenger payloads
│   ├── Models/                          # SourceFolder, ValidationResult, ValidationSeverity
│   ├── Persistence/                     # SQLite connection factory (%AppData%\EasyCopier\history.db)
│   ├── Platform/                        # Dialog, Picker, Clipboard, Localization, Diagnostics, Tray, Dispatcher
│   └── UI/                              # Styles.xaml, FormattingHelpers, CustomerReceiptFormatter, Converters
└── Features/
    ├── Shell/                           # MainWindow, MainPage, ShellViewModel, Action Center, Contracts/
    ├── Library/                         # Games/Apps/Films & TV catalog, cache, scraper, metadata editor, Duplicates
    ├── OsImageLauncher/                 # ISO/IMG discovery, Rufus resolution, SHA-256 verifier, Ventoy detector
    ├── TransferQueue/                   # Drive discovery/profiles, preflight, ManagedCopyEngine, XXHash64 cache
    ├── History/                         # 3-tier reporting UI, SQLite WAL ledger, CSV/XLSX/PDF reports
    ├── SmartAdder/                      # Floating calculator overlay, behaviors, calculation history window
    └── Settings/                        # Multi-page Settings window, Velopack updater, Log viewer, About

EasyCopier.Tests/                        # Headless .NET 11 xUnit test suite mirroring Shared/ and Features/
```

### Automated Architecture & Quality Guardrails
- **Slice Boundary Enforcement:** `ArchitectureGuardrailTests` scans every `.cs` file to reject forbidden cross-slice imports and `Shared/`-to-`Features/` dependencies.
- **DI Graph Verification:** `CompositionRoot.CreateServiceCollection()` is verified with `ValidateOnBuild = true` and `ValidateScopes = true`.
- **XAML & Localization Parity:** Automated tests verify every `{StaticResource Key}` exists and every XAML `x:Uid` matches `Strings/en-US/Resources.resw` without duplicates or orphans.
- **Zero-Warning Release Gate:** `TreatWarningsAsErrors` is enabled in Release builds across all .NET analyzers (`AnalysisLevel = latest`, `AnalysisMode = All`).

---

## Building & Running Tests

```powershell
# Clean and build the full solution in Release (warnings treated as errors)
dotnet clean Easy-Copier-v2.slnx -c Release -p:Platform=x64
dotnet build Easy-Copier-v2.slnx -c Release -p:Platform=x64

# Run all 294 headless unit & slice integration tests
dotnet test Easy-Copier-v2.slnx -c Release --no-build -p:Platform=x64
```

Both [ci.yml](.github/workflows/ci.yml) (Release x64 build + log inspection + test gate) and [release.yml](.github/workflows/release.yml) (Velopack packaging, `SHA256SUMS.txt`, and GitHub Release publishing on `v*` tags) run on `windows-latest`.