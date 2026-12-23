# Built-in Files Browser (`dev-files`)

`dev-files` (`vbnet/Olympium/FilesApp.vb` + `FilesBrowserCore.vb`, with C fallback parity in `desktop/files.c`) is Olympium's native GTK3/Cairo file browser.

## Navigation & Path Bar

- **Back / Forward / Up**: Toolbar `<`, `>`, and `^` buttons (automatically disabled when unavailable).
- **Editable path**: Click the current folder title in the toolbar or press `Ctrl+L` to edit the path directly. Supports absolute paths, `~` / `~/...`, relative paths (`.`, `..`), spaces, Unicode, symbolic links, and `file://` URIs.
  - Press `Enter` to open the entered folder.
  - Press `Esc` to cancel editing and restore the current path.
- **Error recovery**: Invalid paths, missing/removed folders, non-directories, or unreadable folders display a dismissible banner while keeping the last successfully opened folder on screen without polluting Back/Forward history.
- **Symlinks**: Opening a symlink to a folder keeps its logical path (and shows the target in the status bar), so **Up** returns to the folder containing the symlink. Broken symlinks are labeled `Broken Link` and show a clear notice if clicked.

## Filtering & Views

- **In-folder name filter**: Type in the toolbar **Filter** box (`Ctrl+F`) to filter items in the current folder immediately (case-insensitive, Unicode NFC/NFD-normalized, non-recursive).
- **Clear filter**: Clear the box, press `Esc` while focused in the filter box, or click **Clear Filter** on the no-match placeholder.
- **Hidden files**: Dotfiles remain hidden by default unless `OLYMPIUM_SHOW_HIDDEN` is set; press `Ctrl+H` or `Ctrl+.` to toggle hidden files for the current session. The status bar notes how many hidden items exist in the current folder.
- **Sorting & views**: Entries sort folders-first with natural numeric ordering (`file2` before `file10`); in List view, click `Name`, `Kind`, or `Size` column headers to sort ascending/descending. Directory reads run off the GTK main thread and discard stale results when switching folders rapidly; only the active view (Icons or List) is populated incrementally in batches, and switching views fills the other view on demand. Icon view caps rendered tiles at 400 and notes when List view should be used to see every item.
- **Opening files**: Double-clicking/activating preserves existing behavior (automatic Wine execution for `.exe`/`.msi`/PE, native/cross-arch ELF & Darling Mach-O launch, and `dev-install open` for packages and `.app` bundles).

## Keyboard Shortcuts

| Shortcut | Action |
| --- | --- |
| `Ctrl+L` | Edit current folder path (`Tab` auto-completes folder names) |
| `Ctrl+F` | Focus current-folder name filter |
| `Ctrl+1` / `Ctrl+2` | Switch to Icons / List view |
| `Ctrl+H` / `Ctrl+.` | Toggle hidden files for the current session |
| `Alt+Left` / `Alt+Right` | Back / Forward |
| `Alt+Up` | Go to enclosing folder |
| `Alt+Home` | Go to Home folder |
| `Ctrl+R` / `F5` | Reload current folder |
| `Esc` | Cancel path edit, dismiss error banner, or clear active filter |

## Tests

Run the automated VB.NET regression tests:

```bash
make -C vbnet build
make -C vbnet test
```
