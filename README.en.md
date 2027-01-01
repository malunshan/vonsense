# VonSense

[简体中文](README.md) | **English**

> **A native desktop app for Git code review on Windows, macOS, and Linux**

VonSense uses **.NET 10** and **Avalonia UI 12.2.2** to deliver a lightweight, responsive desktop experience without an embedded browser.

---

## Key features

### 1. Git review workflow

- **Review local changes as you work.** See staged files separately from unstaged and untracked files. Stage, unstage, or discard changes by file or hunk. Use the commit panel to create or amend a commit. The file watcher waits 300 ms after the last change before refreshing.
- **Review a commit or a range.** Search the log by commit message and click a commit to inspect it. Use `Ctrl` or `Shift` to select consecutive commits and see a combined diff for the entire range.
- **Switch and compare branches.** Switch local branches from the top bar using `git switch`. In the sidebar, compare local or remote branches from their merge base (`...`) or compare their tips directly (`..`).
- **Manage stashes.** Stash local changes and optionally include untracked files with `-u`. Preview the diff, including files added in the stash’s third parent (`^3`), then apply, pop, or drop the stash.
- **Inspect submodules.** See changes to the recorded commit and check for a `-dirty` working tree. A banner above the diff summarizes commits in the submodule. Open the submodule in a new tab for a closer look.
- **Work across repositories.** Open multiple repositories in one window, each with its own sidebar mode, file tabs, and navigation history. You can also pass several repository paths on the command line.

### 2. Source, diff, and blame views

- **Keep your place.** Switch between source, diff (split or unified), and blame views while staying on the same line.
- **Trace a line through history.** Use the blame heatmap to spot changes and click an inline blame entry to open its commit diff. Right-click and choose **Blame Previous Revision** to step back through parent commits, even across file renames. Use the breadcrumbs to go back one step or reset the view.

### 3. Text selection and diff colors

- **Select and copy code.** Drag within a line or across lines. The view scrolls when you drag to the edge. Use `Shift+Click` to extend a selection, double-click to select a word, or triple-click to select a line. In split view, the selection stays in the column where it started. Copy from the context menu or press `Ctrl+C` (`Cmd+C` on macOS).
- **Adjust diff colors.** Choose **Soft** (default), **Color-blind friendly** (blue and orange), or **High Contrast**. Preview custom hex colors for line backgrounds and word-level changes separately in light and dark themes. WCAG 2.1 contrast checks and a translucent selection overlay help keep highlighted text readable.

### 4. Code navigation and repository search

- **Built-in symbol navigation.** VonSense uses `VonSense.TreeSitter` to parse C, C++, C#, Python, TypeScript, and JavaScript across platforms. C++20 module support includes `.cppm`, `.ixx`, `.ccm`, `.cxxm`, and `.mpp` files.
- **Symbol indexing.** By default, the first symbol search or Tree-sitter definition lookup builds the index. Enable background indexing in **Code intelligence (LSP)** to start on repository open. The least recently used indexes are evicted to keep up to four historical revisions and an estimated 64 MiB cache budget across repositories.
- **Optional local language servers.** Under **Code intelligence (LSP)** in Settings, configure a server such as `clangd`, `csharp-ls`, `pyright-langserver`, or `typescript-language-server`. In the working tree, `F12` or `Ctrl+Click` tries the language server first. VonSense falls back to Tree-sitter if the server is unavailable or takes longer than 2.5 seconds. History and comparison views use Tree-sitter directly.
- **Quick search.** Press `Ctrl+P` to search by filename, enter `@symbol` to jump to a definition, or enter `#text` to search for literal text across the repository. Search covers untracked files in the working tree and supports historical snapshots. You can also right-click selected text in any of the three views to search for it. Use `Alt+←` and `Alt+→` to navigate back and forward.

### 5. Local review comments and exports

- VonSense stores recent repositories, theme and font preferences, diff colors, and LSP settings locally in **SQLite (WAL mode)**. It also tracks reviewed files and comments on individual lines or ranges for each review target.
- Select text in a diff, then right-click, press `Primary+Shift+C`, or choose **Add Comment** in the comments panel. A two-finger tap also works if your system maps it to right-click. The dialog previews the selected code. If you select no text or edit the start or end line manually, the comment applies to whole lines.
- Click a comment inline or in the panel to jump to the original selection and highlight it. If the text no longer matches, VonSense jumps to the original line without highlighting. Both the **Markdown review report** and the **AI prompt for suggested fixes** preserve the text you selected when you added the comment.

### 6. Project Map and review signals

- **Explore dependencies across languages.** Browse by node type (project/module, directory, or file), inspect dependency cycles, and trace downstream dependencies from an entry point. Project Map resolves C++20 module partition imports. Open multiple files in tabs from the map and return to the same zoom level and position.
- **Review signals at a glance.** VonSense analyzes C, C++, C#, Python, JavaScript, TypeScript, and TSX for structural hubs, entry points and key paths, decision complexity, and risk. Compact badges show signals on the map, in the change list, and on code tabs. You can check Git conflict warnings and locate files with incomplete parses. VonSense saves business entries and key nodes you mark in a local SQLite database.
- **Inspect the right-hand drawer.** Switch between **Tree**, **Relations**, and **Evidence**. Drag the left edge to resize the drawer. VonSense saves the width in SQLite. In **Evidence**, use the compact drop-down to filter by concurrency, resource, or transaction risk. Each clue shows its signal category. Click a declaration to jump to its source.

---

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/) (`net10.0`)
- Git 2.23 or later is recommended for `git switch`.
- Native builds require PowerShell 7.2+, Visual Studio 2022 C++ tools and a Windows SDK on Windows, Clang and binutils on Linux, or Xcode Command Line Tools on macOS. Build on the target architecture. These tools are only needed to build from source.

---

## Getting started

### Build the solution

```powershell
git submodule update --init --recursive
dotnet build VonSense.sln --disable-build-servers -m:1
```

The build combines Tree-sitter and 16 grammars into `libtree-sitter-bundle` and reuses unchanged native outputs. Symbol navigation and signals cover C, C++, C#, Python, JavaScript, TypeScript and TSX. The parser API also supports Go, Rust, Java, JSON, YAML, HTML, CSS, Bash and Kotlin. See [versions and licenses](native/tree-sitter/THIRD_PARTY_NOTICES.md).

After the initial restore, add `--no-restore` to speed up incremental builds. On Windows, close any running instance of `VonSense.exe` before rebuilding so the build can replace the executable.

### Run the app

```powershell
# Choose a repository on the welcome screen or open a recent one.
dotnet run --project src/VonSense.App

# Open one or more local Git repositories in separate tabs.
dotnet run --project src/VonSense.App -- "path/to/repo1" "path/to/repo2"
```

### Publish a Native AOT build

Install the .NET 10 SDK and build tools on the target operating system. Build on the target CPU architecture when possible. To build for a different architecture on the same OS, see the [Native AOT cross-compilation guide](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/cross-compile).

- **Windows** requires Visual Studio 2022 or later with the **Desktop development with C++** workload, MSVC tools for the target architecture, and the Windows SDK.
- **Linux** builds target glibc. On Ubuntu, run `sudo apt-get install clang binutils zlib1g-dev libfontconfig1`. The desktop UI requires X11 or XWayland.
- **macOS** requires the Xcode Command Line Tools. Install them with `xcode-select --install`. Publishing creates an app bundle with a local ad hoc signature. The bundle has no Developer ID signature or notarization.

Run the following command from the repository root for Linux x64. For other targets, replace the `PublishProfile` value with the corresponding entry in the table.

```sh
dotnet publish src/VonSense.App -c Release -p:PublishProfile=LinuxX64 --disable-build-servers -m:1
```

| Target | PublishProfile | Publish directory or app bundle | Archive root |
| --- | --- | --- | --- |
| Windows x64 | `WinX64` | `bin/publish/win-x64/` | `VonSense/` |
| Windows ARM64 | `WinArm64` | `bin/publish/win-arm64/` | `VonSense/` |
| Linux x64 | `LinuxX64` | `bin/publish/linux-x64/` | `VonSense/` |
| Linux ARM64 | `LinuxArm64` | `bin/publish/linux-arm64/` | `VonSense/` |
| macOS Intel | `OsxX64` | `bin/publish/osx-x64/VonSense.app` | `VonSense.app` |
| macOS Apple Silicon | `OsxArm64` | `bin/publish/osx-arm64/VonSense.app` | `VonSense.app` |

The target computer needs Git to review repositories and can run the published app without installing .NET. On Windows and Linux, distribute the entire publish directory. After extracting the archive, launch the executable in `VonSense/` and keep all native libraries beside it. On macOS, distribute the complete `VonSense.app` bundle. The executable and its native libraries share `Contents/MacOS/`. Omit `-o` when publishing for macOS to preserve this layout.

VonSense no longer extracts native libraries to the user’s local data directory. After closing all older versions, you can manually delete their `VonSense/native` cache from that directory. Regular `dotnet build` and `dotnet run` commands still produce standard development builds.

To check dependencies on the target machine, run the published executable with `--verify-native` as its only argument. For example, on Apple Silicon, run `./bin/publish/osx-arm64/VonSense.app/Contents/MacOS/VonSense --verify-native`. This checks an in-memory SQLite database, a Skia bitmap, a HarfBuzz text buffer, syntax highlighting, and 16 Tree-sitter grammars without opening a window. Exit code 0 indicates success.

#### Publish a release with GitHub Actions

1. Push the version tag to GitHub. Under **Actions → Native AOT → Run workflow**, select the [workflow](.github/workflows/native-aot.yml) from `main`.
2. Enter an existing tag such as `v0.0.1` in the `tag` field and click **Run workflow**. The workflow checks the tag format. After removing the optional `v` prefix, the version must exactly match `<Version>` in `Directory.Build.props` at the tagged commit.
3. Once all six builds pass the native dependency checks and packaging succeeds, the workflow generates release notes, creates a GitHub Release for the tag, and uploads six archives. Windows and macOS builds use ZIP archives, and Linux builds use tar.gz archives. The workflow automatically marks versions with an `alpha`, `beta`, or `rc` suffix (such as `v1.0.0-rc.1`) as pre-releases.

The workflow stops before publishing if the tag moves or disappears during the build, any target fails, or an artifact is missing. Rerunning the workflow leaves an existing published release for the same tag intact. If an upload stops partway through, check **Releases** for an unfinished draft before retrying.

#### Build checks with GitHub Actions

On pushes to `main`, [Build Check](.github/workflows/build-check.yml) builds the Release solution and the Native AOT app and verifies native dependencies on x64 and ARM64 for Windows, Linux, and macOS. Pushes that change only Markdown files or the root `LICENSE` file skip this check. You can also run it manually from the Actions tab.

Build Check and Native AOT share the [six-platform matrix](.github/workflows/native-aot-matrix.yml). Build Check skips packaging, artifact uploads, and release creation.

### Run the automated tests

```powershell
dotnet test VonSense.sln --no-build --disable-build-servers -m:1 --verbosity normal
```

### Memory benchmarks

Run these commands from the repository root. The probe uses a temporary repository and isolated settings and cleans them up on exit.

```powershell
dotnet run --project tools/VonSense.MemoryProbe -c Release
dotnet run --project tools/VonSense.MemoryProbe -c Release -- --desktop
```

After warm-up, the first command measures cumulative managed allocations over three runs of a 4 MiB text diff, a 32 MiB untracked binary preview and a search returning 100 of 10,000 matches. It also compares the initial preview of the same one-line change in a 4 MiB file with both snapshots loaded (`Snapshots`) and with hidden lines loaded on demand (`Deferred`). These figures exclude Git subprocesses and do not measure peak or resident memory.

The second command requires a graphical desktop. It opens a transparent Avalonia window and runs five cycles of opening a repository, switching rapidly between 12 files, viewing each diff, opening source and blame views, and closing the repository. It checks that editors load on demand and that closing the repository releases the syntax highlighters and workspace. It samples the managed heap, private memory and working set at startup and after each stage, waiting 800 ms before each sample without forcing extra collections. Compare runs on the same system, rendering backend and build configuration.

---

## Settings and saving changes

Open Settings from the upper-right corner or press `Primary+,`. Each main window remembers the last section you visited.

- **General** lets you change the interface language, theme, and default diff layout. You can also browse for Git or check its path. Switching themes preserves the current file’s split or unified layout.
- **Windows rendering** defaults to **System default**. Choose a preference in **General**, save and restart. CPU software rendering is available on all Windows builds. Native Windows x64 also offers high-performance (typically discrete) and power-saving (typically integrated) GPU preferences. VonSense follows the Windows ranking and can select an integrated GPU if no discrete GPU is detected. Hardware initialization failures may fall back directly to CPU rendering.
  - Set `VONSENSE_RENDERING_MODE` to override the saved preference. Use `software` / `sw` / `cpu` for software, `hardware` / `hw` / `gpu` / `angle` for the default hardware path, or `auto` to choose software based on the primary adapter type. Use `high-performance` / `high_performance` or `power-saving` / `power_saving` for GPU preferences. Both use the system default outside native Windows x64.
- **Editor & Diff** lets you preview the code font, font size, and light and dark color schemes. VonSense bundles **JetBrains Mono** as the default font (SIL OFL 1.1, see `src/VonSense.App/Assets/Fonts/OFL.txt`). Other presets detect installed monospace fonts. If a font you select or enter manually is unavailable, VonSense falls back to the bundled font. If you try to save an invalid color, the editor focuses the field and keeps your input.
- **Shortcuts** lets you search by command name, category, command ID, or key combination such as `Ctrl+P`. Filter the list to show only modified shortcuts. If you reset all shortcuts, you can undo the reset until your next edit.
- **LSP** lets you configure the language server command and arguments for each language. Path checks locate executables without starting Git or a language server.

VonSense saves language and shortcut changes immediately. For other settings, click **Save all changes** at the bottom of the window. If you close the window with unsaved edits, choose **Save and close**, **Discard**, or **Keep editing**.

## Default keyboard shortcuts

Open **⚙ Settings / Shortcuts** in the upper-right corner to search for a command and record a new key combination. Changes take effect immediately. `Primary` means `Ctrl` on Windows and Linux and `Cmd` on macOS.

| Shortcut | Action | Category |
| :--- | :--- | :--- |
| `Primary+1` / `2` / `3` | Switch to source, diff, or blame view | View Switch |
| `Primary+Shift+D` | Switch between split and unified diffs | Diff |
| `Primary+Shift+W` | Toggle ignoring whitespace (`-w`) | Diff |
| `Alt+↑` / `Alt+↓` | Jump to the previous or next hunk | Diff |
| `Primary+G` | Jump from the current diff line to the corresponding line in the full source | Diff |
| `Alt+←` / `Alt+→` | Go back or forward in navigation history | Navigation |
| `Primary+P` | Open quick search (files, `@symbol`, or `#text`) | Navigation |
| `Primary+F` | Find text in the source view | Code View |
| `F12` or `Primary+Click` | Go to definition | Code View |
| `Primary+Shift+C` | Add a review comment to the current line or selection | Code View |
| `Primary+B` | Collapse or expand the sidebar | Window & Git |
| `F5` | Refresh the current repository | Window & Git |
| `Primary+,` | Open Settings and Shortcuts | Window & Git |
| `Primary+W` | Close the current code tab | Window & Git |
| `Primary+Alt+W` | Close other code tabs | Window & Git |
| `Primary+Alt+Shift+W` | Close all code tabs | Window & Git |
| `Ctrl+Tab` | Switch tabs by recent use | Navigation |
| `Ctrl+Shift+Tab` | Switch tabs by recent use in reverse | Navigation |
| `Primary+PageUp` | Previous tab | Navigation |
| `Primary+PageDown` | Next tab | Navigation |
| `Primary+Shift+Enter` | Keep preview tab open | Navigation |
| `Alt+N` | Next unreviewed file | Navigation |
| `Primary+M` | Open or return from Project Map | Navigation |
| `Primary+Shift+E` | Locate current file in project tree | Navigation |
| `Primary+Shift+R` | Toggle one-hop relations drawer | Navigation |

---

## Project structure

| Project | Path | Purpose |
| :--- | :--- | :--- |
| **VonSense.Core** | `src/VonSense.Core/` | Domain models such as `ReviewTarget` and `DiffModels`, service interfaces, and UI-independent helpers |
| **VonSense.Git** | `src/VonSense.Git/` | Git CLI process management, streaming parsers for `-z` output, and a debounced working tree watcher |
| **VonSense.Storage** | `src/VonSense.Storage/` | SQLite storage in WAL mode, shortcut settings, and exporters for Markdown reports and AI prompts |
| **VonSense.TreeSitter** | `src/VonSense.TreeSitter/` | Native C runtime and 16 grammars in one shared library, with a read-only .NET API for UTF-16 and UTF-8. |
| **VonSense.Intelligence** | `src/VonSense.Intelligence/` | Tree-sitter symbol indexing across languages, an LSP JSON-RPC client over stdio, and a hybrid symbol service |
| **VonSense.App** | `src/VonSense.App/` | Native Avalonia 12.2.2 desktop UI, custom source, diff, and blame controls, and theme styles |
| **VonSense.Tests** | `tests/VonSense.Tests/` | xUnit tests and integration tests with Git, SQLite, and LSP communication over pipes |
| **VonSense.MemoryProbe** | `tools/VonSense.MemoryProbe/` | Measures allocations during Git operations and memory use when switching repositories in the desktop app |

> For architecture constraints, build notes, and development conventions for contributors and AI agents, see [AGENTS.md](AGENTS.md) (in Chinese).
