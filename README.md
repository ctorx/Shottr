<p align="center"><img src="docs/icon.png" width="96" alt="Shottr icon"></p>

# Shottr

A fast, minimal screenshot tool for Windows, inspired by Greenshot. Capture a region, a
window, the whole screen or a scrolling page, mark it up, then copy or save it.

## Using it

Shottr lives in the notification area. Captures open straight into the editor. Shottr also
puts every new capture on the clipboard, so you can paste it right away. Markup you add
afterwards goes to the clipboard when you press Copy. You can turn the automatic copy off in
Settings.

| Shortcut | Action |
| --- | --- |
| Print Screen | Capture a region. Drag to select, or click a window to capture it. Esc cancels. |
| Alt + Print Screen | Capture the active window |
| Ctrl + Print Screen | Capture the full screen (the monitor under the mouse, or all monitors) |
| Shift + Print Screen | Scrolling capture of an area or a window. Press it again, or Enter, to finish. Esc cancels. |

You can change these shortcuts in Settings. If Windows opens Snipping Tool when you press
Print Screen, the Settings window has a button that hands the key to Shottr.

### Scrolling capture

A scrolling capture joins many screenshots of a scrolling area into one tall image.

1. Press Shift + Print Screen, or choose "Scrolling capture" from the tray menu.
2. Drag over the part of the window that scrolls, or click a window to use all of it. Picking
   only the scrolling part gives the cleanest result.
3. A purple border marks the area, and a toolbar appears next to it. Then either scroll down
   yourself or press Auto-scroll.
   - **Scrolling yourself:** Shottr grabs the area as it changes. If you scroll too fast, the
     toolbar asks you to scroll back up a little.
   - **Auto-scroll:** Shottr moves the mouse over the area and turns the wheel until the content
     stops moving. Then it finishes on its own. Moving the mouse stops auto-scroll.
4. Press Done or Enter to finish. The image opens in the editor and goes to the clipboard.

Shottr keeps a header or footer that stays put while the content scrolls, and shows it once.
The border and toolbar never appear in the capture. Images stop growing at 15,000 pixels tall.
Content that animates or changes while it scrolls can break the stitching. The scrollbar at
the right edge of the area repeats down the image, so leave it out of the selection if you
want a clean edge.

### Editor

| Key | Tool or command |
| --- | --- |
| V | Select and move |
| R | Rectangle (Shift for a square) |
| E | Ellipse (Shift for a circle) |
| A | Arrow (Shift snaps to 15°) |
| T | Text: plain, label or speech bubble. Click to place it, then type or paste. |
| N | Numbered counter bubble with adjustable size |
| O | Obfuscate: pixelate or blur, with an amount slider |
| Ctrl+C / Ctrl+S / Ctrl+Shift+S | Copy / save to the captures folder / save as |
| Ctrl+Z / Ctrl+Y | Undo / redo |
| Delete, arrow keys | Delete or nudge the selected markup (Shift+arrow moves 10 px) |
| Ctrl+wheel, Ctrl+0, Ctrl+1 | Zoom, fit, actual size |
| Esc | Deselect, or close the editor when nothing is selected |

The options bar under the header shows only the settings for the active tool. Shottr
remembers the last options you used for each tool.

## Building

Requires the .NET 10 SDK on Windows.

```
dotnet build Shottr.sln
dotnet run --project src/Shottr
```

To install a portable copy, run `.\publish.ps1`. It builds a single `Shottr.exe` and copies it
to `%LOCALAPPDATA%\Programs\Shottr`. Then tick "Start Shottr when I sign in to Windows" in
Settings. The script also accepts `-Destination <folder>`, `-StartMenuShortcut`, `-Launch`,
`-FrameworkDependent` (a small exe that needs the .NET 10 Desktop Runtime) and `-NoInstall`
(build only). Rerunning it updates the installed copy and keeps the startup entry pointed at it.

Command-line switches: `--region`, `--fullscreen`, `--scrolling`, `--settings` and `--open <image>`.
Setting the environment variable `SHOTTR_SOFTWARE=1` turns off GPU rendering, which helps
on machines or remote sessions where WPF windows show up blank.

Run the unit tests with `dotnet test Shottr.sln`.

## Updates

Shottr checks GitHub Releases for a newer version once a day, about 20 seconds after it
starts. When one exists, a notification appears, and clicking it offers to install the
update. You can also choose "Check for Updates…" from the tray menu or from Settings. The
automatic check can be turned off in Settings.

Shottr never installs anything without asking. Before it restarts, it asks whether to save
each screenshot that has unsaved changes. Saved screenshots reopen in the new version. The
updater replaces the exe in place, so Shottr must be in a folder you can write to, such as
the default `%LOCALAPPDATA%\Programs\Shottr`. It never asks for administrator rights.

## Releasing

Releases need the [GitHub CLI](https://cli.github.com/) signed in with `gh auth login`.

1. Bump `<Version>` in `src/Shottr/Shottr.csproj`, following MAJOR.MINOR.PATCH. This is the
   only place the version is stored.
2. Commit the change.
3. Push the branch to origin.
4. Run `.\scripts\release.ps1`.

The script reads the version, checks that the working tree is clean, that every commit is on
origin and that tag `v<version>` does not exist yet. It then builds, runs the tests,
publishes `Shottr.exe`, writes a `SHA256SUMS` file and creates the GitHub release and its tag
in one `gh release create` command. The updater refuses any download whose checksum does not
match `SHA256SUMS`, so always release with this script.

- `.\scripts\release.ps1 -DryRun` runs every check and build step but publishes nothing.
- `.\scripts\release.ps1 -Notes "What changed"` sets the release notes. Without `-Notes`,
  GitHub generates them from the commits since the last release.

The app icon is generated by `tools/IconGen`:

```
dotnet run --project tools/IconGen -- src/Shottr/Assets
```

## Notes

If Windows Security's *Controlled folder access* is on, Windows blocks Shottr from saving
into Pictures until you allow it under Windows Security > Ransomware protection > Allow an
app through Controlled folder access. You can also pick another captures folder in Settings.
