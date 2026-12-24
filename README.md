# TBD Movies

A modern, fast, local-first desktop media library for Windows, built with **.NET 10** and **WinUI 3 (Windows App SDK)**.

> **TBD** stands for **To Be Determined Movies** — your personal movie and TV show catalog with complete local privacy, Trakt.tv synchronization, safety-first file operations, and native English & Arabic (RTL) support.

---

## Highlights (`v1.1.0`)

### Personal Library & Discovery
- **Movies & TV Shows Catalog**: Responsive edge-to-edge poster grids and compact horizontal views, single-season TV mode, collections strip, and instant filtering by status, genre, decade, or rating.
- **Tonight's Pick**: Interactive random unwatched picker with re-roll and instant playback from your library or custom lists.
- **Quick Search (`Ctrl + K`)**: Fast title search across movies and TV shows with poster thumbnails, Continue Watching results, and direct play.
- **5-Star Personal Ratings**: Smooth `0.5–5.0` rating slider (stored with full `1–10` Trakt parity) alongside TMDB `/10` community scores.

### Playback, TV Tracking & Statistics
- **External Media Players & Auto-Detect**: Automatic detection for **VLC**, **MPC-HC**, and **mpv**, live playback progress tracking, and custom player command templates with `{path}`, `{seconds}`, and `{subtitle}` tokens.
- **Up Next & Auto-Play**: Contextual next-episode strip with optional auto-play countdown and direct hero relink for missing files.
- **TV Season Filter & Catch-Up**: Filter episodes by *All / Unwatched / Missing* and mark episodes watched up to any point in one click.
- **Watch Diary & Rewatches**: Full chronological viewing diary with rewatch logging, custom backdating, and entry management.
- **Time-Scoped Statistics (Year in Review)**: Interactive KPIs, watch streaks, monthly activity, top genres, decade & rating distributions, collections progress, and storage breakdown — every tile drills directly into the filtered library.

### Safety-First File Management & Backups
- **Read-Only by Default**: Physical media files are never renamed, moved, or deleted without explicit preview and confirmation.
- **Companion Sidecar Subtitles & Atomic Undo**: Moving or renaming a video automatically brings along matching sidecar subtitles (`.srt`, `.ass`, `.vtt`, etc.) with full atomic Undo from the Operations Log.
- **Offline Drive Root Remap**: Relocate an entire offline external drive or moved media folder to its new path in one guided step from Check Library.
- **Verified Deduplication & Weekly Auto-Backups**: Full `SHA-256` verification before duplicate deletion, automatic weekly SQLite safety backups (manual backups are never auto-pruned), and library export.

### Integrations & Design
- **TMDB, Trakt.tv & SubDL**: Smart TMDB metadata matching, full two-way Trakt.tv OAuth Device Code sync (watched history, ratings, favorites, watchlist, custom lists, scrobbling), and SubDL subtitle downloads.
- **Native English & Arabic (Full RTL/LTR)**: Seamless bidirectional mirroring with culture-invariant machine timestamps and RTL-safe file path alignment.
- **Dark-Only + HighContrast Fluent UI**: Clean borderless pixel-spacing layout, subtle GPU Composition motion, floating Back-to-Top navigation, and an optional RTL-aware **Kyoto Rain** GPU ambient backdrop.

---

## Keyboard Shortcuts

| Shortcut | Action |
|---|---|
| `Ctrl + K` | Open Quick Search |
| `Ctrl + F` | Focus in-page search |
| `Ctrl + 1` – `Ctrl + 7` | Switch main navigation pages |
| `Ctrl + ,` | Open Settings |
| `Ctrl + P` | Play current movie or next episode |
| `Ctrl + A` | Select all visible items in Library |
| `F2` | Rename / organize selected item |
| `←` / `→` | Switch TV seasons |
| `Esc` / `Backspace` | Go back |
| `Ctrl + /` or `?` | Show Keyboard Shortcuts |

---

## Tech Stack

- **Framework**: .NET 10 (C# 14) + WinUI 3 / Windows App SDK (unpackaged self-contained `win-x64`)
- **Database**: SQLite (`Microsoft.Data.Sqlite`) in WAL mode with serialized write gate (`Schema v33`)
- **Integrations**: TMDB API, Trakt.tv REST API, SubDL Subtitles API
- **Security**: Windows Credential Manager (`CredWriteW` / `CredReadW`) for API & OAuth tokens
- **Packaging**: Inno Setup 6 (`TBDMoviesSetup.exe`) — per-user install, never touches `%LOCALAPPDATA%\TBD Movies`

---

## Download & Installation

Download the latest release from **[GitHub Releases](https://github.com/Mohaythem/TBD-Movies/releases)**:

1. Download **`TBDMoviesSetup.exe`** from the latest release.
2. Run the installer — installs per-user without requiring administrator privileges and leaves your personal library data (`%LOCALAPPDATA%\TBD Movies`) untouched across upgrades.

---

## Building & Testing from Source

### Prerequisites
- Windows 10/11 (`x64`) with **.NET 10 SDK** (for full WinUI 3 build)
- Optional: **Inno Setup 6** (`ISCC.exe`) for building the Windows installer

### Commands

```powershell
# Run the headless test suite
dotnet test TBDMovies_WinUI3/tests/TBDMovies.Tests/TBDMovies.Tests.csproj

# Build the WinUI 3 desktop app (Release win-x64)
dotnet build TBDMovies_WinUI3/src/TBDMovies.UI/TBDMovies.UI.csproj -c Release -p:Platform=x64

# Build the Windows installer (requires Inno Setup 6)
ISCC.exe TBDMovies_WinUI3/packaging/TBD-Movies.iss
```

---

## License

This project is licensed under the **GNU General Public License v3.0 (GPL-3.0)**. Any derivative work or modifications must also remain open-source under the same terms.
